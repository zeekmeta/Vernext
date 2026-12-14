using Microsoft.Data.Sqlite;

namespace Vernext.Server;

/// <summary>
/// 在独立数据目录中核对版本序、写事务维护和启动重建，不访问部署中的服务。
/// </summary>
internal static class IndexChecks
{
    /// <summary>
    /// 从真实草稿生成多平台、多渠道发布，再模拟旧库、错误派生数据和版本冲突。
    /// </summary>
    internal static async Task RunAsync(string root)
    {
        CheckEncoding();
        ReleaseView release;
        ReleaseView other;
        using (var store = new CatalogStore(root))
        {
            await store.CreateAsync(new("app", "App", ["stable", "beta"]), default);
            await store.CreateAsync(new("other", "Other", ["stable"]), default);
            release = await store.CreateDraftAsync("app", new("1.0", "", ["win-x64", "linux-x64"]), default);
            other = await store.CreateDraftAsync("other", new("1.0.0+build", "", []), default);
            CheckRows(root, release, other);
            release = await store.EditDraftAsync("app", release.Id, new(release.Revision, "2.0-rc.1", "", release.Rids), default);
            var draft = await store.CreateDraftAsync("app", new("1.0.0.0", "", []), default);
            if (store.FindReleaseByVersion("app", "2.0.0-rc.1+test").Id != release.Id)
                throw new InvalidOperationException("Version lookup missed the edited draft.");
            try
            {
                await store.EditDraftAsync("app", draft.Id, new(draft.Revision, "2.0-rc.1+build", "", []), default);
                throw new InvalidOperationException("Editing to an equivalent version succeeded.");
            }
            catch (ApiException error) when (error is { Status: 409, Code: "version_exists" }) { }
            CheckRows(root, release, other, draft);
            await store.DeleteDraftAsync("app", draft.Id, draft.Revision, default);
            CheckRows(root, release, other);

            foreach (var rid in release.Rids)
            {
                using var archive = new MemoryStream([0x50, 0x4b, 0x03, 0x04]);
                release = await store.UploadAsync("app", release.Id, rid, release.Revision, "app.zip", "zip", archive, 1024, default);
            }
            CheckRows(root, release, other);
            release = await PublishAsync(store, release, "stable", false);
            CheckRows(root, release, other);
            release = await PublishAsync(store, release, "beta", false);
            release = await store.SetForcedAsync("app", release.Id, "stable", release.Revision, true, default);
            CheckRows(root, release, other);
            release = await store.WithdrawAsync("app", release.Id, "stable", release.Revision, default);
            CheckRows(root, release, other);
        }

        // 旧库没有派生表。重建时须排除已撤回的 stable 和只有草稿的 other。
        Execute(root, "DROP TABLE live_publications; DROP TABLE release_keys;");
        using (var store = new CatalogStore(root))
        {
            CheckRows(root, release, other);
            release = await PublishAsync(store, release, "stable", true);
            CheckRows(root, release, other);
        }
        Execute(root, """
            DELETE FROM release_keys WHERE app_id = 'other';
            UPDATE release_keys SET version_key = 'stale';
            DELETE FROM live_publications WHERE channel = 'stable';
            UPDATE live_publications SET is_forced = 1;
            """);
        using (var store = new CatalogStore(root))
            CheckRows(root, release, other);

        // 保留一个可辨认的旧值，证明冲突时清空和重填也一起回滚。
        Execute(root, """
            UPDATE release_keys SET version_key = 'stale' WHERE app_id = 'other';
            INSERT INTO releases (release_id, app_id, version, notes, revision, sealed, created_at)
            SELECT 'collision', app_id, version || '+dup', '', 1, 0, created_at FROM releases WHERE app_id = 'app';
            """);
        try
        {
            using var invalid = new CatalogStore(root);
            throw new InvalidOperationException("Startup accepted equivalent versions.");
        }
        catch (InvalidDataException error) when (error.InnerException is SqliteException
            { SqliteExtendedErrorCode: SQLitePCL.raw.SQLITE_CONSTRAINT_UNIQUE }) { }
        using var db = Open(root);
        using var check = db.CreateCommand();
        check.CommandText = """
            SELECT (SELECT COUNT(*) FROM releases) = 3
                AND (SELECT COUNT(*) FROM live_publications) = 4
                AND (SELECT version_key FROM release_keys WHERE app_id = 'other') = 'stale';
            """;
        if (check.ExecuteScalar() is not 1L) throw new InvalidOperationException("Startup did not roll back both derived tables.");
    }

    /// <summary>
    /// 对每一对版本比较符号，覆盖十进制四位长度边界和无符号整数上限。
    /// </summary>
    private static void CheckEncoding()
    {
        string[] versions =
        [
            "0.0", "1.2", "1.2.0", "1.2.0.0+001", "1.2.0.1", "1.2.9", "1.2.10", "1.10", "2.0",
            "18446744073709551615.18446744073709551615.18446744073709551615.18446744073709551615",
            "1.2-0", "1.2-1", "1.2-2", "1.2-10", "1.2-10.0", "1.2-10.a", "1.2-00a", "1.2-1a",
            "1.2--", "1.2-A", "1.2-Z", "1.2-a", "1.2-a.1", "1.2-a.1+build.test", "1.2-a.1.1",
            "1.2-a.10", "1.2-a.B", "1.2-a.b", "1.2-a-", "1.2-aa", "1.2-a0", "1.2-aB",
            "1.2-" + new string('9', 9999), "1.2-" + new string('1', 10000), "1.2-" + new string('2', 10000)
        ];
        var keys = versions.Select(VersionOrderKey.Encode).ToArray();
        if (keys.Any(key => key.Any(c => c is < '!' or > '~')) ||
            VersionOrderKey.Encode("1.2.10.18446744073709551615-a.12+001") !=
                "00000000000000010000000000000002000000000000000affffffffffffffff0!$a!#0000000212")
            throw new InvalidOperationException("Unexpected version key format.");
        for (var i = 0; i < versions.Length; i++)
            for (var j = 0; j < versions.Length; j++)
                if (Math.Sign(string.CompareOrdinal(keys[i], keys[j])) != Math.Sign(UpdateVersion.Compare(versions[i], versions[j])))
                    throw new InvalidOperationException($"Version key ordering mismatch at ({i}, {j}).");

        foreach (var invalid in new[] { "", "1", "01.0", "1.2.3.4.5", "18446744073709551616.0", "1.0-00", "1.0-α", "1.0-a..b", "1.2+", "1.0+abc\0" })
        {
            try { _ = VersionOrderKey.Encode(invalid); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("The version encoder accepted invalid input.");
        }
        Console.WriteLine($"Version keys: {versions.Length * versions.Length} ordered pairs.");
    }

    /// <summary>
    /// 按当前读到的修订号和所有归档摘要确认发布。
    /// </summary>
    private static Task<ReleaseView> PublishAsync(CatalogStore store, ReleaseView release, string channel, bool forced) =>
        store.PublishAsync("app", release.Id, channel, new(release.Revision, forced,
            release.Artifacts.Select(a => new ExpectedArtifactRequest(a.Rid, a.Sha256)).ToArray()), default);

    /// <summary>
    /// 独立读取提交结果，逐行比对所有版本键以及有效渠道和实有归档的完整组合。
    /// </summary>
    private static void CheckRows(string root, ReleaseView release, ReleaseView other, ReleaseView? draft = null)
    {
        var keys = new HashSet<(string, string, string)>
        {
            (release.Id, "app", VersionOrderKey.Encode(release.Version)),
            (other.Id, "other", VersionOrderKey.Encode(other.Version))
        };
        if (draft is not null) keys.Add((draft.Id, "app", VersionOrderKey.Encode(draft.Version)));
        var live = (from p in release.Publications where p.Active
                    from a in release.Artifacts
                    select (release.Id, "app", p.Channel, a.Rid, VersionOrderKey.Encode(release.Version), p.IsForced)).ToHashSet();
        using var db = Open(root);
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        if (command.ExecuteScalar() is not 4L) throw new InvalidOperationException("Schema version changed.");
        command.CommandText = "SELECT release_id, app_id, version_key FROM release_keys;";
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (!keys.Remove((reader.GetString(0), reader.GetString(1), reader.GetString(2))))
                    throw new InvalidOperationException("Unexpected release key.");
        command.CommandText = "SELECT release_id, app_id, channel, rid, version_key, is_forced FROM live_publications;";
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (!live.Remove((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetBoolean(5))))
                    throw new InvalidOperationException("Unexpected live publication.");
        if (keys.Count != 0 || live.Count != 0) throw new InvalidOperationException("Missing derived rows.");
    }

    /// <summary>
    /// 只打开本次探针创建的已有数据库，关闭池化以便原地重启和清理。
    /// </summary>
    private static SqliteConnection Open(string root)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "vernext.db"), Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        db.Open();
        return db;
    }

    /// <summary>
    /// 在存储关闭后构造下次启动要处理的隔离数据。
    /// </summary>
    private static void Execute(string root, string sql)
    {
        using var db = Open(root);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
