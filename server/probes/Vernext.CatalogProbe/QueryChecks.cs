using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Vernext.Server;

/// <summary>
/// 在未执行 ANALYZE 的系统 SQLite 上验证万行分布。生产语句的查询计划和 VM 步数是门禁，
/// 完整存储方法的预热后中位耗时只用于比较，不作为机器相关的通过条件。
/// </summary>
internal static class QueryChecks
{
    /// <summary>
    /// 验证版本说明预览、四类万行分布，以及同名发布目标的应用边界。
    /// </summary>
    internal static async Task RunAsync(string root)
    {
        await CheckNotesPreviewsAsync(Path.Combine(root, "notes-previews"));

        string publicKey;
        using (var store = new CatalogStore(root))
            publicKey = (await store.CreateAsync(new("probe", "Probe", ["stable", "preview", "empty"]), default)).PublicKeyPem;

        var archive = new byte[] { 0x50, 0x4b, 0x03, 0x04 };
        var directory = Path.Combine(root, "apps", "app-probe", "artifacts");
        for (var i = 1; i <= 10000; i++)
            File.WriteAllBytes(Path.Combine(directory, Id(i) + ".zip"), archive);

        var database = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "vernext.db"), Pooling = false, ForeignKeys = true };
        using var connection = new SqliteConnection(database.ToString());
        foreach (var scenario in new[] { "drafts", "optional", "forced", "sparse" })
        {
            connection.Open();
            Seed(connection, scenario, Convert.ToHexString(SHA256.HashData(archive)));
            connection.Close();
            using var store = new CatalogStore(root);
            connection.Open();
            Console.WriteLine($"SQLite {connection.ServerVersion}, 10000 releases, {scenario}");
            CheckPlans(connection, scenario);
            connection.Close();
            CheckResults(store, publicKey, scenario);
            Measure(store);
        }
        await CheckAppIsolationAsync(Path.Combine(root, "isolation"));
    }

    /// <summary>
    /// 通过真实草稿写入和列表读取验证空说明、首行、Unicode 截断及内嵌 NUL。
    /// </summary>
    private static async Task CheckNotesPreviewsAsync(string root)
    {
        using var store = new CatalogStore(root);
        const string appId = "notes-probe";
        await store.CreateAsync(new(appId, "Notes Probe", ["stable"]), default);

        var prefix = string.Concat(Enumerable.Repeat("🙂", 160));
        (string Version, string Notes, string Expected)[] cases =
        [
            ("1.0", "", ""),
            ("2.0", "单行说明", "单行说明"),
            ("3.0", "第一行\r\n第二行", "第一行"),
            ("4.0", prefix + "🙂🙂", prefix + "…"),
            ("5.0", "abc\0def\n第二行", "abc\0def")
        ];
        foreach (var (version, notes, expected) in cases)
        {
            var draft = await store.CreateDraftAsync(appId, new(version, notes, ["win-x64"]), default);
            var summary = store.ListReleases(appId, 0, 50).Items.Single(item => item.Id == draft.Id);
            if (summary.NotesPreview != expected)
                throw new InvalidDataException($"Unexpected notes preview for version {version}.");
        }
        Console.WriteLine($"Verified {cases.Length} release notes previews.");
    }

    /// <summary>
    /// 两个应用共用渠道和部分 RID，分别保留独有的平台和渠道发布。核对递归查询的完整结果与签名清单。
    /// </summary>
    private static async Task CheckAppIsolationAsync(string root)
    {
        using var store = new CatalogStore(root);
        string[] channels = ["stable", "stable-a", "stable_a"];
        string[] platforms = ["win", "win-x64", "win_x64", "win_x64-arm"];
        var samples = new[]
        {
            await PublishAsync("demo", "2.0", "stable-a", true, platforms[..3]),
            await PublishAsync("demo-pro", "9.0", "stable_a", false, platforms[1..])
        };
        var all = store.ListApps(null);
        if (all.Length != samples.Length) throw new InvalidDataException("Unexpected application count.");
        foreach (var (app, release, extraChannel, forced) in samples)
        {
            var views = new[] { all.Single(item => item.AppId == app.AppId), store.ListApps(app.AppId).Single() };
            foreach (var view in views)
                if (view.AppId != app.AppId || !view.Channels.Select(c => c.Name).SequenceEqual(channels))
                    throw new InvalidDataException($"Unexpected application or channels for {app.AppId}.");

            foreach (var channel in channels)
            {
                var active = channel == "stable" || channel == extraChannel;
                ChannelTarget[] targets = active ? release.Rids.Select(rid => new ChannelTarget(rid, release.Version, release.Id)).ToArray() : [];
                foreach (var view in views)
                    if (!view.Channels.Single(c => c.Name == channel).Targets.SequenceEqual(targets))
                        throw new InvalidDataException($"Unexpected publication targets for {app.AppId}/{channel}.");

                foreach (var rid in platforms)
                {
                    var artifact = active ? release.Artifacts.SingleOrDefault(a => a.Rid == rid) : null;
                    var bytes = store.ReadUpdate(app.AppId, channel, rid, id => id);
                    var manifest = UpdateManifestCodec.Verify(bytes, app.PublicKeyPem);
                    if (manifest.AppId != app.AppId || manifest.Channel != channel || manifest.Rid != rid ||
                        manifest.Latest?.Version != (artifact is null ? null : release.Version) ||
                        manifest.Latest?.Artifact.Url != artifact?.Id ||
                        manifest.MinimumSupportedVersion != (artifact is not null && forced ? release.Version : null))
                        throw new InvalidDataException($"Unexpected signed publication for {app.AppId}/{channel}/{rid}.");
                }
            }
        }
        Console.WriteLine("Verified global and scoped targets and 24 signed manifests across two applications.");

        async Task<(AppView, ReleaseView, string, bool)> PublishAsync(string appId, string version, string extraChannel,
            bool forced, string[] rids)
        {
            var app = await store.CreateAsync(new(appId, appId, channels), default);
            var release = await store.CreateDraftAsync(appId, new(version, appId, rids), default);
            foreach (var rid in rids)
            {
                using var archive = new MemoryStream([0x50, 0x4b, 0x03, 0x04]);
                release = await store.UploadAsync(appId, release.Id, rid, release.Revision, "test.zip", "zip", archive, 1024, default);
            }
            var expected = release.Artifacts.Select(a => new ExpectedArtifactRequest(a.Rid, a.Sha256)).ToArray();
            foreach (var channel in new[] { "stable", extraChannel })
                release = await store.PublishAsync(appId, release.Id, channel, new(release.Revision, forced, expected), default);
            return (app, release, extraChannel, forced);
        }
    }

    /// <summary>
    /// 产生与 SQLite printf 相同的固定宽度标识。
    /// </summary>
    private static string Id(int n) => n.ToString("x32", CultureInfo.InvariantCulture);

    /// <summary>
    /// 只写业务表。草稿也已上传归档，稀疏分布中有一个仅出现一次的平台和一个空渠道。
    /// </summary>
    private static void Seed(SqliteConnection connection, string scenario, string hash)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$scenario", scenario);
        command.Parameters.AddWithValue("$hash", hash);
        command.CommandText = """
            DELETE FROM releases;
            CREATE TEMP TABLE seed AS
                WITH RECURSIVE nums(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM nums WHERE n < 10000)
                SELECT n, printf('%032x', n) AS id,
                    CASE WHEN $scenario = 'sparse' AND n = 10000 THEN 'linux-arm64' ELSE 'win-x64' END AS rid,
                    CASE WHEN $scenario = 'sparse' AND n % 10 = 0 AND n < 10000 THEN 'preview' ELSE 'stable' END AS channel,
                    ($scenario <> 'drafts' OR n = 1) AS published,
                    ($scenario = 'forced' OR ($scenario = 'sparse' AND n % 3 = 0)) AS forced
                FROM nums;
            INSERT INTO releases SELECT id, 'probe', '1.' || n, 'notes', 1, published, '2026-01-01T00:00:00Z' FROM seed;
            INSERT INTO release_rids SELECT id, rid, 0 FROM seed;
            INSERT INTO artifacts SELECT id, id, rid, 'test.zip', 'zip', 4, $hash FROM seed;
            INSERT INTO publications SELECT id, channel, 1, '2026-01-01T00:00:00Z', forced FROM seed WHERE published;
            DROP TABLE seed;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>
    /// 针对实际产品 SQL 绑定相同参数，要求索引检索、无排序，限制总步数以捕获索引内线性过滤。
    /// </summary>
    private static void CheckPlans(SqliteConnection connection, string scenario)
    {
        using var stats = connection.CreateCommand();
        stats.CommandText = "SELECT COUNT(*) FROM live_publications;";
        if ((long)stats.ExecuteScalar()! != (scenario == "drafts" ? 1 : 10000))
            throw new InvalidDataException("Unexpected publication distribution.");
        var key = VersionOrderKey.Encode("1.10000");
        Check("latest", CatalogStore.LatestSql, "live_latest");
        Check("minimum", CatalogStore.ForcedSql, "live_forced", 1);
        Check("impact", CatalogStore.ForcedSql, "live_forced", 2);
        Check("history", CatalogStore.HistorySql, "live_latest");
        Check("apps", CatalogStore.TargetsSql(false), "live_latest");
        Check("app", CatalogStore.TargetsSql(true), "live_latest");
        Check("unique", CatalogStore.UniqueSql, "sqlite_autoindex_release_keys");
        Check("find", CatalogStore.FindVersionSql, "sqlite_autoindex_release_keys");

        void Check(string name, string sql, string index, int limit = 0)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            command.Parameters.AddWithValue("$app", "probe");
            command.Parameters.AddWithValue("$channel", "stable");
            command.Parameters.AddWithValue("$rid", "win-x64");
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$except", DBNull.Value);
            command.Parameters.AddWithValue("$offset", 0);
            command.Parameters.AddWithValue("$limit", limit);
            var plan = new List<string>();
            using (var explain = command.ExecuteReader())
                while (explain.Read()) plan.Add(explain.GetString(3));

            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var statement = reader.Handle!;
            while (reader.Read()) { }
            var steps = raw.sqlite3_stmt_status(statement, raw.SQLITE_STMTSTATUS_VM_STEP, 0);
            var searches = plan.Count(line => line.Contains("SEARCH ", StringComparison.Ordinal) &&
                line.Contains(index, StringComparison.Ordinal));
            Console.WriteLine($"  {name}: {steps} VM steps, {string.Join(" | ", plan)}");
            if (searches < (name is "apps" or "app" ? 3 : 1) || steps <= 0 || steps > 2000 ||
                raw.sqlite3_stmt_status(statement, raw.SQLITE_STMTSTATUS_SORT, 0) != 0)
                throw new InvalidDataException($"Unexpected query plan or cost: {name}.");
        }
    }

    /// <summary>
    /// 对照已知分布检查最高强制、自身排除、跨渠道和平台隔离、历史分页与等价版本查找。
    /// </summary>
    private static void CheckResults(CatalogStore store, string publicKey, string scenario)
    {
        var latest = scenario switch { "drafts" => 1, "sparse" => 9999, _ => 10000 };
        var minimum = scenario switch { "forced" => "1.10000", "sparse" => "1.9999", _ => null };
        var optional = scenario switch { "forced" => "1.9999", "sparse" => "1.9996", _ => null };
        var target = store.ListApps(null).Single();
        var channels = target.Channels;
        var manifest = UpdateManifestCodec.Verify(store.ReadUpdate("probe", "stable", "win-x64", id => id), publicKey);
        var impact = store.ReadPublicationImpact("probe", Id(latest)).Single(item => item.Channel == "stable");
        var history = JsonSerializer.Deserialize(store.ReadHistory("probe", "stable", "win-x64", 0),
            ServerJsonContext.Default.UpdateHistoryResponse)!;
        if (target.ReleaseCount != 10000 || channels[2].Targets.Length != 0 ||
            channels[0].Targets.Single(t => t.Rid == "win-x64").ReleaseId != Id(latest) ||
            manifest.Latest?.Artifact.Url != Id(latest) || manifest.MinimumSupportedVersion != minimum ||
            impact.CurrentMinimumVersion != minimum || impact.OptionalMinimumVersion != optional ||
            impact.ForcedMinimumVersion != $"1.{latest}" || history.Items[0].Version != $"1.{latest}" ||
            history.NextOffset != (scenario == "drafts" ? null : 10) ||
            store.FindReleaseByVersion("probe", "1.10000.0+other").Id != Id(10000))
            throw new InvalidDataException($"Unexpected catalog result: {scenario}.");
        if (scenario == "sparse" && (channels[0].Targets.First() != new ChannelTarget("linux-arm64", "1.10000", Id(10000)) ||
            channels[1].Targets.Single() != new ChannelTarget("win-x64", "1.9990", Id(9990))))
            throw new InvalidDataException("Sparse targets are incorrect.");
        if (scenario == "forced" && store.ReadPublicationImpact("probe", Id(9999)).Single(item => item.Channel == "stable") !=
            new PublicationImpactView("stable", "win-x64", "1.10000", "1.10000", "1.10000"))
            throw new InvalidDataException("Changing the second-highest forced release changed the minimum.");
    }

    /// <summary>
    /// 端到端计入连接、精确版本计数、查询映射及更新签名。查重通过真实创建入口触发 409，保持样本不变。
    /// </summary>
    private static void Measure(CatalogStore store)
    {
        Median("ReadUpdate", () => store.ReadUpdate("probe", "stable", "win-x64", id => id));
        Median("ReadAppViews", () => store.ListApps(null));
        Median("ReadPublicationImpact", () => store.ReadPublicationImpact("probe", Id(9999)));
        Median("FindReleaseByVersion", () => store.FindReleaseByVersion("probe", "1.10000"));
        Median("EnsureUnique", () =>
        {
            try { store.CreateDraftAsync("probe", new("1.10000+other", "", []), default).GetAwaiter().GetResult(); }
            catch (ApiException error) when (error is { Status: 409, Code: "version_exists" }) { return; }
            throw new InvalidDataException("Duplicate version was accepted.");
        });

        static void Median(string name, Action action)
        {
            for (var i = 0; i < 3; i++) action();
            var samples = new double[15];
            for (var i = 0; i < samples.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                action();
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(samples);
            Console.WriteLine($"  {name} median: {samples[samples.Length / 2]:F3} ms");
        }
    }
}
