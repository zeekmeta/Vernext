using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vernext.Server;

/// <summary>
/// 按操作读取 SQLite，组合查询共用调用方的读取快照或写事务。
/// </summary>
internal sealed partial class CatalogStore
{
    /// <summary>
    /// 读取 SQLite 持久化的结构版本，建表前须先核对目录状态。
    /// </summary>
    private static int ReadSchemaVersion(SqliteConnection connection)
    {
        using var version = Command(connection, "PRAGMA user_version;");
        return Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 检查主库中的用户表、索引、视图和触发器，忽略 SQLite 自己维护的对象。
    /// </summary>
    private static bool HasUserObjects(SqliteConnection connection)
    {
        using var query = Command(connection, "SELECT 1 FROM main.sqlite_master WHERE name NOT GLOB 'sqlite_*' LIMIT 1;");
        return query.ExecuteScalar() is not null;
    }

    /// <summary>
    /// 枚举已登记应用及其签名公钥。
    /// </summary>
    private static IEnumerable<(string AppId, string PublicKey)> ReadIdentities(SqliteConnection connection)
    {
        using var command = Command(connection, "SELECT app_id, public_key_pem FROM apps;");
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return (reader.GetString(0), reader.GetString(1));
    }

    /// <summary>
    /// 从封存版本出发保留缺失的平台和归档行，供启动核验定位损坏的记录。
    /// </summary>
    private static IEnumerable<(string AppId, string ReleaseId, string? Rid, string? ArtifactId, string? Format, long Size)>
        ReadSealedArtifacts(SqliteConnection connection)
    {
        using var command = Command(connection, """
            SELECT r.app_id, r.release_id, rr.rid, a.artifact_id, a.format, a.size
            FROM releases r
            LEFT JOIN release_rids rr ON rr.release_id = r.release_id
            LEFT JOIN artifacts a ON a.release_id = rr.release_id AND a.rid = rr.rid
            WHERE r.sealed = 1;
            """);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetString(0), reader.GetString(1), reader[2] as string, reader[3] as string,
                reader[4] as string, reader.IsDBNull(5) ? 0 : reader.GetInt64(5));
    }

    /// <summary>
    /// 按已登记应用归集全部引用，包括草稿归档和没有归档的空应用。
    /// </summary>
    private static Dictionary<string, HashSet<string>> ReadRetainedFiles(SqliteConnection connection)
    {
        using var command = Command(connection, """
            SELECT app.app_id, a.artifact_id || '.' || a.format
            FROM apps app LEFT JOIN releases r ON r.app_id = app.app_id
            LEFT JOIN artifacts a ON a.release_id = r.release_id;
            """);
        using var reader = command.ExecuteReader();
        var files = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var appId = reader.GetString(0);
            if (!files.TryGetValue(appId, out var names)) files[appId] = names = new(StringComparer.Ordinal);
            if (!reader.IsDBNull(1)) names.Add(reader.GetString(1));
        }
        return files;
    }

    /// <summary>
    /// 当前管理员安全戳；不存在管理员时返回 null，更新凭据时改变此值。
    /// </summary>
    internal string? AdminStamp
    {
        get
        {
            using var connection = OpenConnection();
            return ReadAdminStamp(connection);
        }
    }

    /// <summary>
    /// 在当前连接上读取管理员安全戳，供初始化检查和会话验证共用。
    /// </summary>
    private static string? ReadAdminStamp(SqliteConnection connection)
    {
        using var command = Command(connection, "SELECT stamp FROM administrator WHERE id = 1;");
        return command.ExecuteScalar() as string;
    }

    /// <summary>
    /// 使用存储的随机盐派生密码摘要并验证管理员凭据，不保存或返回明文密码。
    /// </summary>
    internal bool Authenticate(string username, string password)
    {
        if (password is null || password.Length > 1024) return false;
        using var connection = OpenConnection();
        using var command = Command(connection, "SELECT username, salt, password_hash FROM administrator WHERE id = 1;");
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return false;
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, (byte[])reader[1], 210_000, HashAlgorithmName.SHA256, 32);
        return Fixed(username, reader.GetString(0)) && CryptographicOperations.FixedTimeEquals(hash, (byte[])reader[2]);
    }

    /// <summary>
    /// 按原始发布令牌的摘要查找未撤销的应用授权；无效令牌返回 null。
    /// </summary>
    internal string? FindTokenApp(string raw)
    {
        if (raw.Length is < 32 or > 256) return null;
        using var connection = OpenConnection();
        using var command = Command(connection, "SELECT app_id FROM tokens WHERE digest = $digest AND revoked = 0;", ("$digest", Digest(raw)));
        return command.ExecuteScalar() as string;
    }

    /// <summary>
    /// 返回应用的发布令牌元数据，包括撤销状态，不包含原始令牌或摘要。
    /// </summary>
    internal TokenView[] Tokens(string appId)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireApp(connection, appId);
        using var command = Command(connection, "SELECT token_id, name, revoked, created_at FROM tokens WHERE app_id = $app ORDER BY created_at, token_id;",
            ("$app", appId));
        using var reader = command.ExecuteReader();
        var result = new List<TokenView>();
        while (reader.Read()) result.Add(new TokenView(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), ParseTime(reader.GetString(3))));
        return result.ToArray();
    }

    /// <summary>
    /// 执行参数化查询并读取首列字符串，按查询结果顺序返回。
    /// </summary>
    private static string[] Strings(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result.ToArray();
    }

    /// <summary>
    /// 检查应用标识是否已经登记。
    /// </summary>
    private static bool AppExists(SqliteConnection connection, string appId)
    {
        using var command = Command(connection, "SELECT 1 FROM apps WHERE app_id = $id;", ("$id", appId));
        return command.ExecuteScalar() is not null;
    }

    /// <summary>
    /// 在当前事务中确认应用存在。
    /// </summary>
    private static void RequireApp(SqliteConnection connection, string appId)
    {
        if (!AppExists(connection, appId)) throw Error(404, "app_missing", "应用不存在。");
    }

    /// <summary>
    /// 检查目标渠道并区分应用不存在和渠道不存在，返回该应用登记的签名公钥。
    /// </summary>
    private static string RequireChannel(SqliteConnection connection, string appId, string channel)
    {
        using var command = Command(connection, """
            SELECT CASE WHEN c.name IS NOT NULL THEN a.public_key_pem END
            FROM apps a LEFT JOIN channels c ON c.app_id = a.app_id AND c.name = $channel
            WHERE a.app_id = $app;
            """, ("$app", appId), ("$channel", channel));
        var value = command.ExecuteScalar();
        if (value is null) throw Error(404, "app_missing", "应用不存在。");
        if (value is DBNull) throw Error(404, "channel_missing", "渠道不存在。");
        return (string)value;
    }

    /// <summary>
    /// 查询曾被发布占用的渠道，撤回记录仍占用渠道。
    /// </summary>
    private static string[] PublishedChannels(SqliteConnection connection, string appId) => Strings(connection, """
        SELECT DISTINCT p.channel FROM releases r JOIN publications p ON p.release_id = r.release_id
        WHERE r.app_id = $app;
        """, ("$app", appId));

    /// <summary>
    /// 读取接入信息所需的应用身份和有序渠道。
    /// </summary>
    internal AppCatalog GetAppInfo(string appId)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadApp(connection, appId);
    }

    /// <summary>
    /// 读取单个应用的持久化字段，不加载发布和归档。
    /// </summary>
    private static AppCatalog ReadApp(SqliteConnection connection, string appId) =>
        ReadApps(connection, appId).SingleOrDefault() ?? throw Error(404, "app_missing", "应用不存在。");

    /// <summary>
    /// 单次读取应用和有序渠道，按应用分组生成编辑快照。
    /// </summary>
    private static IEnumerable<AppCatalog> ReadApps(SqliteConnection connection, string? onlyApp)
    {
        using var command = Command(connection, """
            SELECT a.app_id, a.name, a.public_key_pem, c.name
            FROM apps a LEFT JOIN channels c ON c.app_id = a.app_id
            """ + (onlyApp is null ? "" : " WHERE a.app_id = $app") + " ORDER BY a.name, a.app_id, c.ordinal;");
        if (onlyApp is not null) command.Parameters.AddWithValue("$app", onlyApp);
        using var reader = command.ExecuteReader();
        var channels = new List<string>();
        string? id = null;
        string name = "", key = "";
        while (reader.Read())
        {
            var appId = reader.GetString(0);
            if (id != appId)
            {
                if (id is not null) yield return new AppCatalog(id, name, key, channels.ToArray());
                id = appId;
                name = reader.GetString(1);
                key = reader.GetString(2);
                channels.Clear();
            }
            if (!reader.IsDBNull(3)) channels.Add(reader.GetString(3));
        }
        if (id is not null) yield return new AppCatalog(id, name, key, channels.ToArray());
    }

    /// <summary>
    /// 按名称和标识读取应用切换选项，发布令牌只可读取所属应用。
    /// </summary>
    internal AppOptionView[] ListAppOptions(string? onlyApp)
    {
        using var connection = OpenConnection();
        using var command = Command(connection, onlyApp is null
            ? "SELECT app_id, name FROM apps ORDER BY name, app_id;"
            : "SELECT app_id, name FROM apps WHERE app_id = $app ORDER BY name, app_id;");
        if (onlyApp is not null) command.Parameters.AddWithValue("$app", onlyApp);
        using var reader = command.ExecuteReader();
        var options = new List<AppOptionView>();
        while (reader.Read()) options.Add(new AppOptionView(reader.GetString(0), reader.GetString(1)));
        return options.ToArray();
    }

    /// <summary>
    /// 在同一读取快照中列出应用及各渠道平台的当前版本。
    /// </summary>
    /// <param name="onlyApp">发布令牌限定的应用；管理员查询传 null。</param>
    internal AppView[] ListApps(string? onlyApp)
    {
        using var connection = OpenConnection();
        // 一个视图需要多次查询；读事务让应用、版本和渠道来自同一快照。
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadAppViews(connection, onlyApp);
    }

    /// <summary>
    /// 返回单个应用及其当前渠道目标。
    /// </summary>
    internal AppView GetApp(string appId)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadAppView(connection, appId);
    }

    /// <summary>
    /// 在调用方快照中读取单个应用视图。
    /// </summary>
    private static AppView ReadAppView(SqliteConnection connection, string appId) =>
        ReadAppViews(connection, appId).SingleOrDefault() ?? throw Error(404, "app_missing", "应用不存在。");

    /// <summary>
    /// 批量统计版本并按应用、渠道、平台选出最高有效版本，查询数与应用数量无关。
    /// </summary>
    private static AppView[] ReadAppViews(SqliteConnection connection, string? onlyApp)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var command = Command(connection, "SELECT app_id, COUNT(*) FROM releases" +
            (onlyApp is null ? "" : " WHERE app_id = $app") + " GROUP BY app_id;"))
        {
            if (onlyApp is not null) command.Parameters.AddWithValue("$app", onlyApp);
            using var reader = command.ExecuteReader();
            while (reader.Read()) counts.Add(reader.GetString(0), reader.GetInt32(1));
        }

        var targets = ReadTargets(connection, onlyApp).ToLookup(t => (t.AppId, t.Channel), t => t.Target);
        return ReadApps(connection, onlyApp).Select(app => new AppView(app.AppId, app.Name, app.PublicKeyPem,
            app.Channels.Select(c => new ChannelView(c, targets[(app.AppId, c)].OrderBy(t => t.Rid, StringComparer.Ordinal).ToArray())).ToArray(),
            counts.GetValueOrDefault(app.AppId), ConcurrencyStamp(app))).ToArray();
    }

    /// <summary>
    /// 每个渠道从首个 RID 开始，按索引跳到严格更大的下一个 RID，再反向定位各组的最新发布。
    /// 限定应用时只从该应用的渠道起步，空渠道由应用视图补齐。
    /// </summary>
    internal static string TargetsSql(bool scoped) => $"""
        WITH RECURSIVE targets(app_id, channel, rid) AS (
            SELECT c.app_id, c.name, (
                SELECT rid FROM live_publications
                WHERE app_id = c.app_id AND channel = c.name ORDER BY rid LIMIT 1
            ) FROM channels c {(scoped ? "WHERE c.app_id = $app" : "")}
            UNION ALL
            SELECT t.app_id, t.channel, (
                SELECT l.rid FROM live_publications l
                WHERE l.app_id = t.app_id AND l.channel = t.channel AND l.rid > t.rid ORDER BY l.rid LIMIT 1
            ) FROM targets t WHERE t.rid IS NOT NULL
        )
        SELECT t.app_id, t.channel, t.rid, r.version, r.release_id
        FROM targets t JOIN releases r ON r.release_id = (
            SELECT l.release_id FROM live_publications l
            WHERE l.app_id = t.app_id AND l.channel = t.channel AND l.rid = t.rid
            ORDER BY l.version_key DESC LIMIT 1
        )
        WHERE t.rid IS NOT NULL;
        """;

    /// <summary>
    /// 按应用、渠道读取当前目标，保留原始版本文本用于展示。
    /// </summary>
    private static IEnumerable<(string AppId, string Channel, ChannelTarget Target)> ReadTargets(
        SqliteConnection connection, string? onlyApp)
    {
        using var command = Command(connection, TargetsSql(onlyApp is not null));
        if (onlyApp is not null) command.Parameters.AddWithValue("$app", onlyApp);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetString(0), reader.GetString(1),
                new ChannelTarget(reader.GetString(2), reader.GetString(3), reader.GetString(4)));
    }

    /// <summary>
    /// 按应用和优先级查重，允许编辑版本保留自己的优先级。
    /// </summary>
    internal const string UniqueSql = """
        SELECT 1 FROM release_keys
        WHERE app_id = $app AND version_key = $key AND ($except IS NULL OR release_id <> $except) LIMIT 1;
        """;

    /// <summary>
    /// 按同一优先级查找唯一版本，保留数据库中的原始版本号。
    /// </summary>
    internal const string FindVersionSql = """
        SELECT release_id FROM release_keys WHERE app_id = $app AND version_key = $key LIMIT 1;
        """;

    /// <summary>
    /// 在写事务内将重复优先级报告为业务冲突。
    /// </summary>
    private static void EnsureUnique(SqliteConnection connection, string appId, string key, string? except)
    {
        using var command = Command(connection, UniqueSql, ("$app", appId), ("$key", key), ("$except", (object?)except ?? DBNull.Value));
        if (command.ExecuteScalar() is not null)
            throw Error(409, "version_exists", "已存在相同优先级的版本，请修改版本号。");
    }

    /// <summary>
    /// 上传前仅检查草稿状态、修订号和本次平台，接收完成后在写事务内复核。
    /// </summary>
    private static void CheckUpload(SqliteConnection connection, string appId, string releaseId, long revision, string rid)
    {
        RequireApp(connection, appId);
        using var command = Command(connection, """
            SELECT r.sealed, r.revision, rr.rid FROM releases r
            LEFT JOIN release_rids rr ON rr.release_id = r.release_id AND rr.rid = $rid
            WHERE r.app_id = $app AND r.release_id = $id;
            """, ("$app", appId), ("$id", releaseId), ("$rid", rid));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw Error(404, "release_missing", "版本不存在。");
        RequireEditable(reader.GetBoolean(0), reader.GetInt64(1), revision);
        if (reader.IsDBNull(2)) throw Error(400, "rid_not_planned", "请先将此平台加入草稿。");
    }

    /// <summary>
    /// 在同一读取快照中返回版本总数和当页摘要，平台与发布记录只读取当页。
    /// </summary>
    internal ReleasePageView ListReleases(string appId, int offset, int limit)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireApp(connection, appId);
        using var count = Command(connection, "SELECT COUNT(*) FROM releases WHERE app_id = $app;", ("$app", appId));
        var totalCount = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);

        var summaries = new List<ReleaseSummaryView>();
        // SQLite 的文本截取会在 NUL 处结束。按字节取前缀，161 个 UTF-8 码点最多占 644 字节。
        // 外层 CAST 将 substr 可能返回的空文本统一为 BLOB。
        using (var command = Command(connection, """
            SELECT release_id, version, CAST(substr(CAST(notes AS BLOB), 1, 644) AS BLOB), revision, sealed, created_at
            FROM releases WHERE app_id = $app ORDER BY created_at DESC, release_id LIMIT $limit OFFSET $offset;
            """, ("$app", appId), ("$limit", limit), ("$offset", offset)))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                summaries.Add(new ReleaseSummaryView(reader.GetString(0), reader.GetString(1),
                    reader.IsDBNull(2) ? string.Empty : NotesPreview(reader.GetFieldValue<byte[]>(2)),
                    [], reader.GetInt64(3), reader.GetBoolean(4), ParseTime(reader.GetString(5)), []));
        if (summaries.Count == 0) return new ReleasePageView([], totalCount, offset, limit, false);

        var ids = summaries.Select((release, i) => (Name: "$id" + i, Value: (object)release.Id)).ToArray();
        var placeholders = string.Join(", ", ids.Select(parameter => parameter.Name));
        var rids = new List<(string ReleaseId, string Rid)>();
        using (var command = Command(connection, $"""
            SELECT release_id, rid FROM release_rids WHERE release_id IN ({placeholders}) ORDER BY release_id, ordinal;
            """, ids))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rids.Add((reader.GetString(0), reader.GetString(1)));

        var publications = new List<(string ReleaseId, PublicationView Publication)>();
        using (var command = Command(connection, $"""
            SELECT release_id, channel, active, is_forced, published_at
            FROM publications WHERE release_id IN ({placeholders}) ORDER BY release_id, channel;
            """, ids))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) publications.Add((reader.GetString(0), ReadPublication(reader)));

        var planned = rids.ToLookup(row => row.ReleaseId, row => row.Rid, StringComparer.Ordinal);
        var published = publications.ToLookup(row => row.ReleaseId, row => row.Publication, StringComparer.Ordinal);
        var items = summaries.Select(release => release with
        {
            Rids = planned[release.Id].ToArray(),
            Publications = published[release.Id].ToArray()
        }).ToArray();
        return new ReleasePageView(items, totalCount, offset, limit, (long)offset + items.Length < totalCount);
    }

    /// <summary>
    /// 从 UTF-8 前缀提取首行，保留最多 160 个完整码点，忽略截取边界处的不完整字符。
    /// </summary>
    private static string NotesPreview(ReadOnlySpan<byte> notes)
    {
        var length = 0;
        for (var count = 0; length < notes.Length; count++)
        {
            var status = Rune.DecodeFromUtf8(notes[length..], out var rune, out var consumed);
            if (status == OperationStatus.NeedMoreData || rune.Value is '\r' or '\n') break;
            if (count == 160) return Encoding.UTF8.GetString(notes[..length]) + "…";
            length += consumed;
        }
        return Encoding.UTF8.GetString(notes[..length]);
    }

    /// <summary>
    /// 按版本优先级定位唯一记录，在同一快照中读取其完整详情。
    /// </summary>
    internal ReleaseView FindReleaseByVersion(string appId, string version)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireApp(connection, appId);
        using var command = Command(connection, FindVersionSql, ("$app", appId), ("$key", ValidateVersion(version)));
        var matchedId = command.ExecuteScalar() as string ?? throw Error(404, "release_missing", "版本不存在。");
        return View(ReadRelease(connection, appId, matchedId));
    }

    /// <summary>
    /// 在同一快照内读取单个版本及其平台、归档和发布记录。
    /// </summary>
    internal ReleaseView Release(string appId, string releaseId)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return View(ReadRelease(connection, appId, releaseId));
    }

    /// <summary>
    /// 仅加载本次操作指定的版本，拒绝跨应用查找。
    /// </summary>
    private static ReleaseRecord ReadRelease(SqliteConnection connection, string appId, string releaseId)
    {
        RequireApp(connection, appId);
        ReleaseRecord release;
        using (var command = Command(connection, """
            SELECT version, notes, revision, sealed, created_at FROM releases WHERE app_id = $app AND release_id = $id;
            """, ("$app", appId), ("$id", releaseId)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw Error(404, "release_missing", "版本不存在。");
            release = new ReleaseRecord(releaseId, reader.GetString(0), reader.GetString(1), [], reader.GetInt64(2),
                reader.GetBoolean(3), ParseTime(reader.GetString(4)), [], []);
        }

        var rids = Strings(connection, "SELECT rid FROM release_rids WHERE release_id = $id ORDER BY ordinal;", ("$id", releaseId));
        var artifacts = new List<ArtifactView>();
        using (var command = Command(connection, """
            SELECT release_id, artifact_id, rid, file_name, format, size, sha256 FROM artifacts WHERE release_id = $id ORDER BY rid;
            """, ("$id", releaseId)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) artifacts.Add(ReadArtifact(reader));

        var publications = new List<PublicationView>();
        using (var command = Command(connection, """
            SELECT release_id, channel, active, is_forced, published_at FROM publications WHERE release_id = $id ORDER BY channel;
            """, ("$id", releaseId)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) publications.Add(ReadPublication(reader));

        return release with { Rids = rids, Artifacts = artifacts.ToArray(), Publications = publications.ToArray() };
    }

    /// <summary>
    /// 从首列版本标识之后的连续列读取渠道发布状态。
    /// </summary>
    private static PublicationView ReadPublication(SqliteDataReader reader) => new(reader.GetString(1),
        reader.GetBoolean(2), reader.GetBoolean(3), ParseTime(reader.GetString(4)));

    /// <summary>
    /// 从查询首列标识之后的连续列映射归档视图。
    /// </summary>
    private static ArtifactView ReadArtifact(SqliteDataReader reader) => new(reader.GetString(1),
        reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt64(5), reader.GetString(6));

    /// <summary>
    /// 强制要求只取最高版本。预览取消自身强制时最多再取一个候选。
    /// </summary>
    internal const string ForcedSql = """
        SELECT r.version, l.release_id, l.version_key
        FROM live_publications l INDEXED BY live_forced JOIN releases r ON r.release_id = l.release_id
        WHERE l.app_id = $app AND l.channel = $channel AND l.rid = $rid AND l.is_forced = 1
        ORDER BY l.version_key DESC LIMIT $limit;
        """;

    /// <summary>
    /// 从一致快照计算发布两种选择的影响。若自身排第一，第二名就是去掉自身后的最高强制版本。
    /// </summary>
    internal PublicationImpactView[] ReadPublicationImpact(string appId, string releaseId)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var app = ReadApp(connection, appId);
        using var command = Command(connection, """
            SELECT r.version, k.version_key FROM releases r JOIN release_keys k ON k.release_id = r.release_id
            WHERE r.app_id = $app AND r.release_id = $id;
            """, ("$app", appId), ("$id", releaseId));
        string version, key;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw Error(404, "release_missing", "版本不存在。");
            version = reader.GetString(0);
            key = reader.GetString(1);
        }
        var rids = Strings(connection, "SELECT rid FROM release_rids WHERE release_id = $id ORDER BY ordinal;", ("$id", releaseId));
        using var forced = Command(connection, ForcedSql, ("$app", appId), ("$limit", 2));
        var channelParam = forced.Parameters.Add("$channel", SqliteType.Text);
        var ridParam = forced.Parameters.Add("$rid", SqliteType.Text);
        var result = new List<PublicationImpactView>(app.Channels.Length * rids.Length);
        foreach (var channel in app.Channels)
        foreach (var rid in rids)
        {
            channelParam.Value = channel;
            ridParam.Value = rid;
            using var reader = forced.ExecuteReader();
            string? current = null, optional = null;
            var required = version;
            while (reader.Read())
            {
                current ??= reader.GetString(0);
                if (reader.GetString(1) == releaseId) continue;
                optional = reader.GetString(0);
                if (string.CompareOrdinal(reader.GetString(2), key) > 0) required = optional;
                break;
            }
            result.Add(new PublicationImpactView(channel, rid, current, optional, required));
        }
        return result.ToArray();
    }

    /// <summary>
    /// 按版本倒序定位指定渠道和平台的最新发布。
    /// </summary>
    internal const string LatestSql = """
        SELECT release_id FROM live_publications
        WHERE app_id = $app AND channel = $channel AND rid = $rid ORDER BY version_key DESC LIMIT 1;
        """;

    /// <summary>
    /// 历史页多读一个标识判断是否还有下一页，下一页的说明留到下次再查。
    /// </summary>
    internal const string HistorySql = """
        SELECT release_id FROM live_publications
        WHERE app_id = $app AND channel = $channel AND rid = $rid ORDER BY version_key DESC LIMIT 11 OFFSET $offset;
        """;

    /// <summary>
    /// 在当前快照中仅加载选中发布的说明、发布时间和归档元数据。
    /// </summary>
    private static UpdatePublication ReadLatest(SqliteConnection connection, string releaseId, string channel, string rid,
        Func<string, string> downloadUrl)
    {
        using var command = Command(connection, """
            SELECT r.version, r.notes, p.published_at, a.artifact_id, a.size, a.sha256
            FROM releases r JOIN publications p ON p.release_id = r.release_id
            JOIN artifacts a ON a.release_id = r.release_id
            WHERE r.release_id = $id AND p.channel = $channel AND a.rid = $rid;
            """, ("$id", releaseId), ("$channel", channel), ("$rid", rid));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("Selected publication is missing from the current snapshot.");
        return new UpdatePublication
        {
            Version = reader.GetString(0), Notes = reader.GetString(1), PublishedAt = ParseTime(reader.GetString(2)),
            Artifact = new ManifestArtifact { Url = downloadUrl(reader.GetString(3)), Size = reader.GetInt64(4), Sha256 = reader.GetString(5) }
        };
    }

    /// <summary>
    /// 同一快照选择最新可用包与最高有效强制版本，再签名返回；修改标记及撤回立即影响后续检查。
    /// </summary>
    /// <param name="appId">应用标识。</param>
    /// <param name="channel">检查渠道。</param>
    /// <param name="rid">归档平台标识。</param>
    /// <param name="downloadUrl">由 HTTP 端点按本次请求生成归档下载地址。</param>
    internal byte[] ReadUpdate(string appId, string channel, string rid, Func<string, string> downloadUrl)
    {
        string publicKey;
        UpdateManifest manifest;
        using (var connection = OpenConnection())
        using (var transaction = connection.BeginTransaction(deferred: true))
        {
            publicKey = RequireChannel(connection, appId, channel);
            using var latest = Command(connection, LatestSql, ("$app", appId), ("$channel", channel), ("$rid", rid));
            using var forced = Command(connection, ForcedSql, ("$app", appId), ("$channel", channel), ("$rid", rid), ("$limit", 1));
            var latestId = latest.ExecuteScalar() as string;
            manifest = new UpdateManifest
            {
                AppId = appId, Channel = channel, Rid = rid,
                MinimumSupportedVersion = forced.ExecuteScalar() as string,
                Latest = latestId is null ? null : ReadLatest(connection, latestId, channel, rid, downloadUrl)
            };
        }

        // 关闭快照及连接后才等待签名实例。只有完整生成响应的实例才能归还复用。
        using var lease = _signingKeys.Rent(appId, publicKey);
        var response = UpdateManifestCodec.Sign(manifest, lease.Key);
        lease.MarkHealthy();
        return response;
    }

    /// <summary>
    /// 先按版本优先级选择一页，再批量加载说明。直接返回测量过的 JSON，保证 HTTP 字节数一致。
    /// </summary>
    internal byte[] ReadHistory(string appId, string channel, string rid, int offset)
    {
        if (offset < 0) throw Error(400, "offset_invalid", "分页偏移不能为负。");
        const int pageSize = 10;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireChannel(connection, appId, channel);
        var candidates = Strings(connection, HistorySql, ("$app", appId), ("$channel", channel), ("$rid", rid), ("$offset", offset));
        if (candidates.Length == 0) return SerializeHistory(appId, channel, rid, [], offset, false);

        var items = new Dictionary<string, UpdateHistoryItem>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        var ids = candidates.Take(pageSize).Select((id, i) => command.Parameters.AddWithValue("$id" + i, id).ParameterName).ToArray();
        command.Parameters.AddWithValue("$channel", channel);
        command.Parameters.AddWithValue("$rid", rid);
        command.CommandText = $"""
            SELECT r.release_id, r.version, p.published_at, r.notes, a.size
            FROM releases r JOIN publications p ON p.release_id = r.release_id
            JOIN artifacts a ON a.release_id = r.release_id
            WHERE r.release_id IN ({string.Join(", ", ids)}) AND p.channel = $channel AND a.rid = $rid;
            """;
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                items.Add(reader.GetString(0), new UpdateHistoryItem(reader.GetString(1), ParseTime(reader.GetString(2)),
                    reader.GetString(3), reader.GetInt64(4)));
        return SerializeHistory(appId, channel, rid, candidates.Take(pageSize).Select(id => items[id]).ToArray(),
            offset, candidates.Length > pageSize);
    }

    /// <summary>
    /// 测量含身份和下一页偏移的完整响应，以二分查找保留能装下的最长前缀。
    /// </summary>
    private static byte[] SerializeHistory(string appId, string channel, string rid, UpdateHistoryItem[] items,
        int offset, bool hasMore)
    {
        const int limit = 900 * 1024;
        byte[] Serialize(UpdateHistoryItem[] page) => JsonSerializer.SerializeToUtf8Bytes(
            new UpdateHistoryResponse(appId, channel, rid, page,
                hasMore || page.Length < items.Length ? checked(offset + page.Length) : null),
            ServerJsonContext.Default.UpdateHistoryResponse);

        var bytes = Serialize(items);
        if (bytes.Length <= limit) return bytes;
        byte[]? best = null;
        int low = 1, high = items.Length - 1;
        while (low <= high)
        {
            var count = (low + high) / 2;
            bytes = Serialize(items[..count]);
            if (bytes.Length <= limit)
            {
                best = bytes;
                low = count + 1;
            }
            else high = count - 1;
        }
        if (best is not null) return best;
        // 旧库中单条超限时仍保留版本身份并推进偏移，只有说明可以省略。
        if (items.Length > 0)
        {
            bytes = Serialize([items[0] with { Notes = null }]);
            if (bytes.Length <= limit) return bytes;
        }
        throw Error(500, "history_item_too_large", "历史记录超过响应上限，请检查服务数据。");
    }

    /// <summary>
    /// 查找已封存版本的归档及其文件路径，未发布草稿不提供公开下载。
    /// </summary>
    /// <returns>已发布归档的位置与元数据；不存在或尚未封存时返回 null。</returns>
    internal (string Path, ArtifactView Artifact)? FindPublishedArtifact(string artifactId)
    {
        // 已封存归档在撤回后仍可下载，已拿到清单的客户端才能完成下载；
        // 草稿归档没有公开下载入口，撤回是否可被新检查发现由 ReadUpdate 决定。
        using var connection = OpenConnection();
        using var command = Command(connection, """
            SELECT r.app_id, a.artifact_id, a.rid, a.file_name, a.format, a.size, a.sha256
            FROM artifacts a JOIN releases r ON r.release_id = a.release_id
            WHERE a.artifact_id = $id AND r.sealed = 1;
            """, ("$id", artifactId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var artifact = ReadArtifact(reader);
        return (ArtifactPath(reader.GetString(0), artifact.Id, artifact.Format), artifact);
    }

    /// <summary>
    /// 解析数据库保存的往返时间文本并保留时区偏移。
    /// </summary>
    private static DateTimeOffset ParseTime(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
