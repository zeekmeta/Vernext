using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Vernext.Server;

/// <summary>
/// 维护单个数据目录中的应用、草稿、归档引用和发布记录。
/// </summary>
/// <remarks>
/// SQLite 保存发布事实，检查时按一致快照生成签名清单；归档和应用私钥保存为文件。
/// 数据目录由实例锁独占，写操作统一通过 WriteAsync 提交；读取按需打开连接。
/// 发布规则集中在这里，Web 与 Publisher 只表达操作意图，不各自判断版本能否发布。
/// </remarks>
internal sealed partial class CatalogStore : IDisposable
{
    /// <summary>
    /// 串行化本服务的数据库写事务，避免跨操作交错检查与提交。
    /// </summary>
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    /// <summary>
    /// 数据目录的进程级独占文件句柄，随存储释放而解除独占。
    /// </summary>
    private readonly FileStream _instanceLock;
    /// <summary>
    /// 固定指向本数据目录的 SQLite 连接参数，每次操作按需打开连接。
    /// </summary>
    private readonly string _connectionString;
    /// <summary>
    /// 仅为已提交应用的清单签名按需保留独占密钥实例。
    /// </summary>
    private readonly SigningKeyPool _signingKeys;
    /// <summary>
    /// 当前进程生成的首次初始化令牌，未初始化时通过启动输出提供给维护者。
    /// </summary>
    private readonly string _setupToken = Secret();

    /// <summary>
    /// 按平台选择系统 SQLite 提供器，供 Native AOT 直接访问平台原生库。
    /// </summary>
    static CatalogStore()
    {
        // 使用系统 SQLite，Native AOT 交付不携带额外原生库，也不自行解压加载 DLL。
        SQLitePCL.raw.SetProvider(OperatingSystem.IsWindows()
            ? new SQLitePCL.SQLite3Provider_winsqlite3()
            : new SQLitePCL.SQLite3Provider_sqlite3());
    }

    /// <summary>
    /// 独占数据目录、初始化数据库并核验应用签名身份，失败时释放实例锁。
    /// </summary>
    /// <param name="root">服务元数据、归档及私钥共同归属的数据根目录。</param>
    internal CatalogStore(string root)
    {
        Root = Path.GetFullPath(root);
        System.IO.Directory.CreateDirectory(Root);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _instanceLock = new FileStream(Path.Combine(Root, "instance.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            var databasePath = Path.Combine(Root, "vernext.db");
            // 在 SQLite 有机会新建数据库或修改 WAL 附属文件之前记录目录状态。
            var database = new FileInfo(databasePath);
            var hasDatabase = database.Exists && database.Length > 0;
            var hasWal = File.Exists(databasePath + "-wal");
            var hasData = hasWal || File.Exists(databasePath + "-shm") || HasBusinessFiles();
            if (!hasDatabase && hasData)
                throw new InvalidDataException("vernext.db is missing or empty in an existing data directory. Restore the complete backup before starting.");

            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, DefaultTimeout = 5, Pooling = false
            }.ToString();
            if (hasDatabase) ValidateExistingDatabase(hasWal, hasData);
            using var connection = OpenConnection(hasDatabase ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate);
            InitializeDatabase(connection, hasData);
            Restrict(databasePath);
            System.IO.Directory.CreateDirectory(Path.Combine(Root, "security"));
            System.IO.Directory.CreateDirectory(Path.Combine(Root, "apps"));
            System.IO.Directory.CreateDirectory(Path.Combine(Root, "staging"));
            VerifyStorage(connection);
            CleanupOrphans(connection);
            _signingKeys = new SigningKeyPool(ReadKey);
        }
        catch
        {
            _instanceLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 本服务固定的数据根目录绝对路径。
    /// </summary>
    internal string Root { get; }
    /// <summary>
    /// 首次管理员设置所需的本进程令牌，重启后重新生成。
    /// </summary>
    internal string SetupToken => _setupToken;
    /// <summary>
    /// 是否已经保存管理员记录；不以归档或应用是否存在判断初始化状态。
    /// </summary>
    internal bool Initialized => AdminStamp is not null;

    /// <summary>
    /// 在尚未初始化且令牌匹配时创建唯一管理员，检查与写入在同一事务内完成。
    /// </summary>
    internal Task SetupAsync(SetupRequest request, CancellationToken token) => WriteAsync(connection =>
    {
        if (ReadAdminStamp(connection) is not null) throw Error(409, "already_initialized", "服务已经初始化。");
        if (!Fixed(request.Token, _setupToken))
            throw Error(403, "setup_token_invalid", "初始化入口已失效，请使用控制台显示的地址。");
        SaveAdministrator(connection, CreateAdministrator(request.Username, request.Password));
        return true;
    }, token);

    /// <summary>
    /// 保存管理员新凭据及新的安全戳，使此前签发的会话在后续请求中失效。
    /// </summary>
    internal Task UpdateAdministratorAsync(AdminRequest request, CancellationToken token) => WriteAsync(connection =>
    {
        SaveAdministrator(connection, CreateAdministrator(request.Username, request.Password));
        return true;
    }, token);

    /// <summary>
    /// 验证应用身份和渠道，持久化签名私钥并创建应用元数据。
    /// </summary>
    internal Task<AppView> CreateAsync(CreateAppRequest request, CancellationToken token)
    {
        ValidateAppId(request.AppId);
        ValidateName(request.Name);
        var channels = ValidateChannels(request.Channels);
        return WriteAsync(connection =>
        {
            if (AppExists(connection, request.AppId)) throw Error(409, "app_exists", "应用标识已经存在。");
            var publicKey = PrepareApplication(request.AppId);
            using var insert = Command(connection, "INSERT INTO apps (app_id, name, public_key_pem) VALUES ($id, $name, $key);",
                ("$id", request.AppId), ("$name", request.Name.Trim()), ("$key", publicKey));
            insert.ExecuteNonQuery();
            SaveChannels(connection, request.AppId, channels);
            return ReadAppView(connection, request.AppId);
        }, token);
    }

    /// <summary>
    /// 修改应用名称与渠道列表，保留已有发布记录引用的渠道。
    /// </summary>
    internal Task<AppView> EditAsync(string appId, EditAppRequest request, CancellationToken token)
    {
        ValidateName(request.Name);
        var channels = ValidateChannels(request.Channels);
        if (string.IsNullOrWhiteSpace(request.ConcurrencyStamp))
            throw Error(400, "concurrency_stamp_required", "请提供读取应用时的并发令牌。");
        return WriteAsync(connection =>
        {
            var catalog = ReadApp(connection, appId);
            if (request.ConcurrencyStamp != ConcurrencyStamp(catalog))
                throw Error(409, "app_changed", "应用信息已经改变，请刷新后重新编辑。");
            if (PublishedChannels(connection, appId).Except(channels, StringComparer.Ordinal).Any())
                throw Error(409, "channel_in_use", "已有发布记录的渠道需要保留。");
            using var update = Command(connection, "UPDATE apps SET name = $name WHERE app_id = $id;",
                ("$id", appId), ("$name", request.Name.Trim()));
            update.ExecuteNonQuery();
            SaveChannels(connection, appId, channels);
            return ReadAppView(connection, appId);
        }, token);
    }

    /// <summary>
    /// 按固定顺序写入带 UTF-8 字节长度前缀的字符串，仅绑定应用身份和可编辑内容。
    /// </summary>
    private static string ConcurrencyStamp(AppCatalog app)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(app.AppId);
            writer.Write(app.PublicKeyPem);
            writer.Write(app.Name);
            foreach (var channel in app.Channels) writer.Write(channel);
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    /// <summary>
    /// 校验版本、说明和目标平台后创建未封存草稿，初始修订号为 1。
    /// </summary>
    internal Task<ReleaseView> CreateDraftAsync(string appId, DraftRequest request, CancellationToken token)
    {
        var (version, key, rids) = ValidateDraft(request.Version, request.Notes, request.Rids);
        return WriteAsync(connection =>
        {
            RequireApp(connection, appId);
            EnsureUnique(connection, appId, key, null);
            var release = new ReleaseRecord(Guid.NewGuid().ToString("N"), version, request.Notes, rids,
                1, false, DateTimeOffset.UtcNow, [], []);
            // 长文本参数可能在内嵌 NUL 处截断。创建和编辑都按 UTF-8 字节绑定，在库内转回 TEXT。
            using var insert = Command(connection, """
                INSERT INTO releases (release_id, app_id, version, notes, revision, sealed, created_at)
                VALUES ($id, $app, $version, CAST($notes AS TEXT), 1, 0, $created);
                """, ("$id", release.Id), ("$app", appId), ("$version", release.Version), ("$notes", Encoding.UTF8.GetBytes(release.Notes)),
                ("$created", DbTime(release.CreatedAt)));
            insert.ExecuteNonQuery();
            using var index = Command(connection, "INSERT INTO release_keys (release_id, app_id, version_key) VALUES ($id, $app, $key);",
                ("$id", release.Id), ("$app", appId), ("$key", key));
            index.ExecuteNonQuery();
            SaveRids(connection, release.Id, rids);
            return View(release);
        }, token);
    }

    /// <summary>
    /// 匹配修订号后编辑草稿，保留仍在平台计划中的归档并递增修订号。
    /// </summary>
    internal async Task<ReleaseView> EditDraftAsync(string appId, string releaseId, EditDraftRequest request, CancellationToken token)
    {
        var (version, key, rids) = ValidateDraft(request.Version, request.Notes, request.Rids);
        var changed = await WriteAsync(connection =>
        {
            var release = ReadRelease(connection, appId, releaseId);
            RequireEditable(release.Sealed, release.Revision, request.Revision);
            EnsureUnique(connection, appId, key, releaseId);
            // 先清除本草稿的旧平台/归档引用，再保存仍有效的归档；已发布版本不能走此路径。
            SaveRids(connection, releaseId, rids);
            foreach (var artifact in release.Artifacts.Where(a => rids.Contains(a.Rid, StringComparer.Ordinal)))
                SaveArtifact(connection, releaseId, artifact);
            using var update = Command(connection, """
                UPDATE releases SET version = $version, notes = CAST($notes AS TEXT), revision = revision + 1 WHERE release_id = $id;
                """, ("$id", releaseId), ("$version", version), ("$notes", Encoding.UTF8.GetBytes(request.Notes)));
            update.ExecuteNonQuery();
            using var index = Command(connection, "UPDATE release_keys SET version_key = $key WHERE release_id = $id;",
                ("$id", releaseId), ("$key", key));
            if (index.ExecuteNonQuery() != 1) throw new InvalidDataException("Missing draft version key.");
            return (View: View(release with { Version = version, Notes = request.Notes, Rids = rids,
                Revision = release.Revision + 1, Artifacts = release.Artifacts.Where(a => rids.Contains(a.Rid)).ToArray() }),
                Removed: release.Artifacts.Where(a => !rids.Contains(a.Rid, StringComparer.Ordinal)).ToArray());
        }, token);
        CleanupArtifacts(appId, changed.Removed);
        return changed.View;
    }

    /// <summary>
    /// 仅删除修订号匹配且尚未封存的草稿元数据；级联移除其关联引用。
    /// </summary>
    internal async Task DeleteDraftAsync(string appId, string releaseId, long revision, CancellationToken token)
    {
        var removed = await WriteAsync(connection =>
        {
            var release = ReadRelease(connection, appId, releaseId);
            RequireEditable(release.Sealed, release.Revision, revision);
            using var delete = Command(connection, """
                DELETE FROM live_publications WHERE release_id = $id;
                DELETE FROM release_keys WHERE release_id = $id;
                DELETE FROM releases WHERE release_id = $id;
                """, ("$id", releaseId));
            delete.ExecuteNonQuery();
            return release.Artifacts;
        }, token);
        CleanupArtifacts(appId, removed);
    }

    /// <summary>
    /// 接收一个 RID 的完整归档，完成文件落盘后替换草稿中的归档引用。
    /// </summary>
    /// <remarks>
    /// 网络读取不占用数据库写锁。读取完成后再次核对 revision，避免长时间上传覆盖新草稿。
    /// 文件先落盘、数据库后提交；正常异常路径清理未提交文件，但两者不是跨介质原子事务。
    /// 进程中断可能留下未引用文件，读取与发布始终以已提交的数据库引用为准。
    /// </remarks>
    internal async Task<ReleaseView> UploadAsync(string appId, string releaseId, string rid, long revision,
        string fileName, string format, Stream input, long maxBytes, CancellationToken token)
    {
        ValidateId(rid);
        if (format is not ("zip" or "tar.gz")) throw Error(400, "archive_format", "只接受 ZIP 或 tar.gz 完整归档。");
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 260) throw Error(400, "file_name", "请输入归档文件名。");
        using (var connection = OpenConnection())
        using (var snapshot = connection.BeginTransaction(deferred: true))
            CheckUpload(connection, appId, releaseId, revision, rid);
        var artifactId = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(Root, "staging", artifactId + ".upload");
        string? movedPath = null;
        var committed = false;
        try
        {
            var artifact = await StageArtifactAsync(staging, artifactId, rid, fileName, format, input, maxBytes, token);
            // 上传不占写锁；最终文件移动与引用提交在同一写入边界中协调。
            var result = await WriteAsync(connection =>
            {
                var release = ReadRelease(connection, appId, releaseId);
                RequireEditable(release.Sealed, release.Revision, revision);
                if (!release.Rids.Contains(rid, StringComparer.Ordinal)) throw Error(409, "draft_changed", "草稿的目标平台已经改变，请重新读取。");
                movedPath = MoveArtifact(staging, appId, artifact);
                SaveArtifact(connection, releaseId, artifact);
                IncrementRevision(connection, releaseId);
                return (View: View(release with { Revision = release.Revision + 1,
                    Artifacts = [.. release.Artifacts.Where(a => a.Rid != rid), artifact] }),
                    Removed: release.Artifacts.Where(a => a.Rid == rid).ToArray());
            }, token);
            committed = true;
            CleanupArtifacts(appId, result.Removed);
            return result.View;
        }
        finally
        {
            TryDelete(staging);
            if (!committed && movedPath is not null) TryDelete(movedPath);
        }
    }

    /// <summary>
    /// 首次封存前在写事务外复核归档内容，再原子发布该渠道的所有目标平台。
    /// </summary>
    /// <remarks>封存后不能编辑版本；撤回只影响更新发现，不把已发布版本改回草稿。</remarks>
    internal async Task<ReleaseView> PublishAsync(string appId, string releaseId, string channel, PublishReleaseRequest request,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var expected = ValidateExpectedArtifacts(request.ExpectedArtifacts);
        ReleaseRecord snapshot;
        using (var connection = OpenConnection())
        using (var read = connection.BeginTransaction(deferred: true))
            snapshot = ReadPublishTarget(connection, appId, releaseId, channel, request.Revision, expected);

        if (!snapshot.Sealed)
        {
            foreach (var artifact in snapshot.Artifacts)
                if (!await MatchesStoredArtifactAsync(appId, artifact, token))
                    throw Error(409, "artifact_changed", "归档文件已改变，请重新上传后确认发布。");
        }

        return await WriteAsync(connection =>
        {
            // 上传会创建新的不可变文件。写入前重新读取修订和归档身份，避免封存校验期间换入的文件。
            var release = ReadPublishTarget(connection, appId, releaseId, channel, request.Revision, expected);
            if (release.Sealed != snapshot.Sealed || !snapshot.Artifacts.ToHashSet().SetEquals(release.Artifacts))
                throw Error(409, "artifact_changed", "归档已改变，请重新核对后发布。");
            return PublishToChannel(connection, release, channel, request.IsForced);
        }, token);
    }

    /// <summary>
    /// 在同一数据库快照中核对渠道、修订、平台全集、确认摘要和文件长度。
    /// </summary>
    private ReleaseRecord ReadPublishTarget(SqliteConnection connection, string appId, string releaseId, string channel,
        long revision, IReadOnlyDictionary<string, string> expected)
    {
        RequireChannel(connection, appId, channel);
        var release = ReadRelease(connection, appId, releaseId);
        if (release.Revision != revision)
            throw Error(409, "draft_changed", "版本已经改变，请重新读取后确认发布。");
        if (release.Rids.Length == 0 || release.Artifacts.Length != release.Rids.Length ||
            !release.Rids.ToHashSet(StringComparer.Ordinal).SetEquals(release.Artifacts.Select(a => a.Rid)))
            throw Error(409, "artifacts_incomplete", "请完成所有目标平台的归档上传。");
        if (expected.Count != release.Rids.Length || release.Artifacts.Any(a =>
            !expected.TryGetValue(a.Rid, out var hash) || !string.Equals(hash, a.Sha256, StringComparison.OrdinalIgnoreCase) ||
            !HasExpectedSize(ArtifactPath(appId, a.Id, a.Format), a.Size)))
            throw Error(409, "artifact_changed", "归档与确认内容不一致，请重新核对平台和归档。");
        return release;
    }

    /// <summary>
    /// 在写事务内保存已核验版本的渠道发布，并在状态变化时递增修订号。
    /// </summary>
    private static ReleaseView PublishToChannel(SqliteConnection connection, ReleaseRecord release, string channel, bool isForced)
    {
        // 即使已在该渠道发布，也只能确认当前修订和归档完全一致的请求。
        var previous = release.Publications.FirstOrDefault(p => p.Channel == channel);
        if (previous is { Active: true })
        {
            if (previous.IsForced != isForced) throw Error(409, "publication_changed", "发布选择已经改变，请刷新后确认。");
            return View(release);
        }
        var now = previous?.PublishedAt ?? DateTimeOffset.UtcNow;
        using (var publication = Command(connection, """
            INSERT OR REPLACE INTO publications (release_id, channel, active, is_forced, published_at) VALUES ($id, $channel, 1, $forced, $at);
            """, ("$id", release.Id), ("$channel", channel), ("$forced", isForced), ("$at", DbTime(now))))
            publication.ExecuteNonQuery();
        using (var update = Command(connection, "UPDATE releases SET sealed = 1, revision = revision + 1 WHERE release_id = $id;", ("$id", release.Id)))
            update.ExecuteNonQuery();
        using var targets = Command(connection, """
            INSERT OR REPLACE INTO live_publications (release_id, app_id, channel, rid, version_key, is_forced)
            SELECT k.release_id, k.app_id, $channel, a.rid, k.version_key, $forced
            FROM release_keys k JOIN artifacts a ON a.release_id = k.release_id
            WHERE k.release_id = $id;
            """, ("$id", release.Id), ("$channel", channel), ("$forced", isForced));
        if (targets.ExecuteNonQuery() != release.Artifacts.Length) throw new InvalidDataException("Incomplete publication index.");
        return View(release with { Sealed = true, Revision = release.Revision + 1,
            Publications = [.. release.Publications.Where(p => p.Channel != channel), new PublicationView(channel, true, isForced, now)] });
    }

    /// <summary>
    /// 校验发布者提交的完整归档集合，按区分大小写的 RID 建立唯一映射。
    /// </summary>
    private static Dictionary<string, string> ValidateExpectedArtifacts(IReadOnlyList<ExpectedArtifactRequest> artifacts)
    {
        if (artifacts is null || artifacts.Count == 0)
            throw Error(400, "expected_artifacts_required", "请确认要发布的归档。");
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in artifacts)
        {
            if (item is null || item.Sha256 is not { Length: 64 } || !item.Sha256.All(char.IsAsciiHexDigit))
                throw Error(400, "artifact_invalid", "归档需要提供 64 位十六进制 SHA-256 摘要。");
            ValidateId(item.Rid);
            if (!expected.TryAdd(item.Rid, item.Sha256))
                throw Error(400, "rid_duplicate", "确认的归档平台不能重复。");
        }
        return expected;
    }

    /// <summary>
    /// 显式修改有效渠道发布的强制标记，修订检查阻止旧界面覆盖新的决定。
    /// </summary>
    internal Task<ReleaseView> SetForcedAsync(string appId, string releaseId, string channel, long revision, bool isForced, CancellationToken token) => WriteAsync(connection =>
    {
        var release = ReadRelease(connection, appId, releaseId);
        var publication = release.Publications.FirstOrDefault(p => p.Channel == channel && p.Active)
            ?? throw Error(404, "publication_missing", "此版本尚未发布到该渠道。");
        if (release.Revision != revision) throw Error(409, "draft_changed", "版本已经改变，请刷新后确认。");
        if (publication.IsForced == isForced) return View(release);
        using (var update = Command(connection, """
            UPDATE publications SET is_forced = $forced WHERE release_id = $id AND channel = $channel;
            UPDATE live_publications SET is_forced = $forced WHERE release_id = $id AND channel = $channel;
            """, ("$forced", isForced), ("$id", releaseId), ("$channel", channel)))
            update.ExecuteNonQuery();
        IncrementRevision(connection, releaseId);
        return View(release with { Revision = release.Revision + 1,
            Publications = release.Publications.Select(p => p.Channel == channel ? p with { IsForced = isForced } : p).ToArray() });
    }, token);

    /// <summary>
    /// 停用指定渠道的发布并递增修订号，保留版本封存状态和归档下载能力。
    /// </summary>
    internal Task<ReleaseView> WithdrawAsync(string appId, string releaseId, string channel, long revision, CancellationToken token) => WriteAsync(connection =>
    {
        var release = ReadRelease(connection, appId, releaseId);
        var publication = release.Publications.FirstOrDefault(p => p.Channel == channel)
            ?? throw Error(404, "publication_missing", "此版本尚未发布到该渠道。");
        if (!publication.Active) return View(release);
        if (release.Revision != revision) throw Error(409, "draft_changed", "版本已经改变，请刷新后确认。");
        using (var update = Command(connection, """
            UPDATE publications SET active = 0 WHERE release_id = $id AND channel = $channel;
            DELETE FROM live_publications WHERE release_id = $id AND channel = $channel;
            """, ("$id", releaseId), ("$channel", channel)))
            update.ExecuteNonQuery();
        IncrementRevision(connection, releaseId);
        return View(release with { Revision = release.Revision + 1,
            Publications = release.Publications.Select(p => p.Channel == channel ? p with { Active = false } : p).ToArray() });
    }, token);

    /// <summary>
    /// 生成应用级发布令牌，只保存摘要；原始令牌仅通过创建结果返回一次。
    /// </summary>
    internal Task<CreatedToken> CreateTokenAsync(string appId, TokenRequest request, CancellationToken token)
    {
        ValidateName(request.Name);
        return WriteAsync(connection =>
        {
            RequireApp(connection, appId);
            var raw = Secret();
            var id = Guid.NewGuid().ToString("N");
            // 原始令牌只在创建响应中返回一次；数据库只保留摘要用于后续验证。
            using var insert = Command(connection, """
                INSERT INTO tokens (token_id, app_id, name, digest, revoked, created_at) VALUES ($id, $app, $name, $digest, 0, $at);
                """, ("$id", id), ("$app", appId), ("$name", request.Name.Trim()), ("$digest", Digest(raw)), ("$at", DbTime(DateTimeOffset.UtcNow)));
            insert.ExecuteNonQuery();
            return new CreatedToken(id, request.Name.Trim(), raw);
        }, token);
    }

    /// <summary>
    /// 撤销指定应用的发布令牌，后续请求不能再使用该凭据授权。
    /// </summary>
    internal Task RevokeTokenAsync(string appId, string tokenId, CancellationToken token) => WriteAsync(connection =>
    {
        RequireApp(connection, appId);
        using var update = Command(connection, "UPDATE tokens SET revoked = 1 WHERE app_id = $app AND token_id = $id;", ("$app", appId), ("$id", tokenId));
        if (update.ExecuteNonQuery() == 0) throw Error(404, "token_missing", "令牌不存在。");
        return true;
    }, token);

    /// <summary>
    /// 在写入门闩内打开连接与事务，执行操作并在最后一次取消检查后提交。
    /// </summary>
    /// <typeparam name="T">提交成功后返回的业务结果类型。</typeparam>
    /// <param name="action">同步数据库操作，使用当前连接的事务，不在其中等待网络 I/O。</param>
    /// <param name="token">用于等待门闩及提交前取消；提交后不再将结果报告为取消。</param>
    /// <returns>已提交操作的返回值；失败时未提交的数据库变更回滚。</returns>
    private async Task<T> WriteAsync<T>(Func<SqliteConnection, T> action, CancellationToken token)
    {
        // ponytail: 单实例 SQLite 只有一个写入者；有实际写入吞吐瓶颈时再调整服务部署边界。
        await _writeGate.WaitAsync(token);
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            var result = action(connection);
            // 在提交前响应取消，由事务释放回滚；提交后直接返回结果，避免把已提交报告成取消。
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return result;
        }
        finally { _writeGate.Release(); }
    }

    /// <summary>
    /// 打开一条独立 SQLite 连接；打开失败即释放，成功后由调用方负责释放。
    /// </summary>
    private SqliteConnection OpenConnection(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(mode == SqliteOpenMode.ReadWrite ? _connectionString :
            new SqliteConnectionStringBuilder(_connectionString) { Mode = mode }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>
    /// 在给定连接上创建参数化命令，继承其当前事务；命令由调用方释放。
    /// </summary>
    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        // CreateCommand 自动关联本连接的当前事务。
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    /// <summary>
    /// 保存唯一管理员记录的凭据摘要与安全戳，使用调用方已有事务。
    /// </summary>
    private static void SaveAdministrator(SqliteConnection connection, Administrator admin)
    {
        using var command = Command(connection, """
            INSERT OR REPLACE INTO administrator (id, username, salt, password_hash, stamp) VALUES (1, $name, $salt, $hash, $stamp);
            """, ("$name", admin.Username), ("$salt", admin.Salt), ("$hash", admin.PasswordHash), ("$stamp", admin.Stamp));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 按输入顺序替换应用渠道列表，调用方先保证已有发布渠道不会丢失。
    /// </summary>
    private static void SaveChannels(SqliteConnection connection, string appId, string[] channels)
    {
        using (var delete = Command(connection, "DELETE FROM channels WHERE app_id = $id;", ("$id", appId))) delete.ExecuteNonQuery();
        for (var index = 0; index < channels.Length; index++)
        {
            using var insert = Command(connection, "INSERT INTO channels (app_id, name, ordinal) VALUES ($id, $name, $ordinal);",
                ("$id", appId), ("$name", channels[index]), ("$ordinal", index));
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 替换草稿的目标平台并记录顺序；删除旧平台会级联删除其归档引用。
    /// </summary>
    /// <remarks>编辑草稿时须在同一事务重存仍有效的归档引用。</remarks>
    private static void SaveRids(SqliteConnection connection, string releaseId, string[] rids)
    {
        // 外键会同时删除旧 RID 的归档引用。编辑草稿的调用方须在同一事务中
        // 重存仍选中的归档，因此不能把此方法当作无副作用的 RID 列表更新。
        using (var delete = Command(connection, "DELETE FROM release_rids WHERE release_id = $id;", ("$id", releaseId))) delete.ExecuteNonQuery();
        for (var index = 0; index < rids.Length; index++)
        {
            using var insert = Command(connection, "INSERT INTO release_rids (release_id, rid, ordinal) VALUES ($id, $rid, $ordinal);",
                ("$id", releaseId), ("$rid", rids[index]), ("$ordinal", index));
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 替换草稿某一 RID 的归档引用，实际归档文件由上传步骤先落盘。
    /// </summary>
    private static void SaveArtifact(SqliteConnection connection, string releaseId, ArtifactView artifact)
    {
        using (var delete = Command(connection, "DELETE FROM artifacts WHERE release_id = $id AND rid = $rid;", ("$id", releaseId), ("$rid", artifact.Rid)))
            delete.ExecuteNonQuery();
        using var insert = Command(connection, """
            INSERT INTO artifacts (artifact_id, release_id, rid, file_name, format, size, sha256)
            VALUES ($id, $release, $rid, $name, $format, $size, $sha);
            """, ("$id", artifact.Id), ("$release", releaseId), ("$rid", artifact.Rid), ("$name", artifact.FileName),
            ("$format", artifact.Format), ("$size", artifact.Size), ("$sha", artifact.Sha256));
        insert.ExecuteNonQuery();
    }

    /// <summary>
    /// 推进版本的并发修订号，使使用旧快照的编辑或发布请求产生冲突。
    /// </summary>
    private static void IncrementRevision(SqliteConnection connection, string releaseId)
    {
        using var update = Command(connection, "UPDATE releases SET revision = revision + 1 WHERE release_id = $id;", ("$id", releaseId));
        update.ExecuteNonQuery();
    }

    /// <summary>
    /// 把存储读取模型转换为管理 API 使用的版本视图。
    /// </summary>
    private static ReleaseView View(ReleaseRecord record) => new(record.Id, record.Version, record.Notes, record.Rids,
        record.Revision, record.Sealed, record.CreatedAt, record.Artifacts, record.Publications);

    /// <summary>
    /// 要求版本仍为草稿且修订号匹配，作为修改和删除前的统一并发检查。
    /// </summary>
    private static void RequireEditable(bool sealedRelease, long currentRevision, long revision)
    {
        if (sealedRelease) throw Error(409, "release_sealed", "已发布版本不能修改，请创建新版本。");
        if (currentRevision != revision) throw Error(409, "draft_changed", "草稿已经改变，请重新读取并确认。");
    }

    /// <summary>
    /// 写事务外校验草稿，生成显示版本、唯一性查询和持久化共用的排序键以及平台数组。
    /// </summary>
    private static (string Version, string Key, string[] Rids) ValidateDraft(string version, string notes, string[] rids)
    {
        var key = ValidateVersion(version);
        if (notes is null || notes.Length > 64 * 1024) throw Error(400, "notes_limit", "更新说明最多 64 KiB。");
        return (version.Trim(), key, ValidateIds(rids, "rid", 32));
    }

    /// <summary>
    /// 按管理接口的长度和空白规则校验版本，返回排序键。
    /// </summary>
    private static string ValidateVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 128)
            throw Error(400, "version_invalid", "版本号需要 1～128 个字符。");
        try { return VersionOrderKey.Encode(version.Trim()); }
        catch (InvalidDataException)
        { throw Error(400, "version_invalid", "版本号需要 2～4 段数字，可带 SemVer 预发布标识。"); }
    }

    /// <summary>
    /// 验证渠道名称、数量和唯一性，并要求至少保留一个渠道。
    /// </summary>
    private static string[] ValidateChannels(string[] channels)
    {
        var result = ValidateIds(channels, "channel", 16);
        if (result.Length == 0) throw Error(400, "channels_required", "至少需要一个渠道。");
        return result;
    }

    /// <summary>
    /// 按指定数量上限验证标识集合，拒绝重复值并复制数组。
    /// </summary>
    private static string[] ValidateIds(string[] ids, string kind, int limit)
    {
        if (ids is null || ids.Length > limit) throw Error(400, kind + "_limit", "目标数量不符合要求。");
        foreach (var id in ids) ValidateId(id);
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) throw Error(400, kind + "_duplicate", "目标不能重复。");
        return ids.ToArray();
    }

    /// <summary>
    /// 要求名称非空且长度不超过管理界面允许的范围。
    /// </summary>
    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) throw Error(400, "name_invalid", "名称需要 1～100 个字符。");
    }

    /// <summary>
    /// 应用标识使用唯一的小写形式；与显示名称、渠道及 RID 的校验分别维护。
    /// </summary>
    private static void ValidateAppId(string id)
    {
        if (!IsAppId(id)) throw Error(400, "app_id_invalid", "应用标识需要 1～80 个小写字母、数字或横线，以字母或数字开头。");
    }

    /// <summary>
    /// 判定业务标识是否可作为规范化应用身份，不进行静默大小写转换。
    /// </summary>
    private static bool IsAppId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 80 &&
        char.IsAsciiLetterOrDigit(id[0]) && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    /// <summary>
    /// 限制标识长度及 ASCII 字符集，确保数据库身份和文件路径片段可明确解释。
    /// </summary>
    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 80 || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
            throw Error(400, "identifier_invalid", "标识需要以字母或数字开头，只能包含字母、数字、点、横线和下划线。");
    }

    /// <summary>
    /// 验证管理员输入并生成随机盐、PBKDF2 密码摘要和新的会话安全戳。
    /// </summary>
    private static Administrator CreateAdministrator(string username, string password)
    {
        ValidateName(username);
        if (password is null || password.Length is < 10 or > 1024) throw Error(400, "password_invalid", "密码需要 10～1024 个字符。");
        var salt = RandomNumberGenerator.GetBytes(32);
        return new Administrator(username.Trim(), salt, Rfc2898DeriveBytes.Pbkdf2(password, salt, 210_000, HashAlgorithmName.SHA256, 32), Secret());
    }

    /// <summary>
    /// 以不变区域的往返格式编码数据库时间，避免服务区域设置改变持久格式。
    /// </summary>
    private static string DbTime(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);
    /// <summary>
    /// 生成 32 字节加密随机值并编码为十六进制，用于令牌及会话安全戳。
    /// </summary>
    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    /// <summary>
    /// 计算 UTF-8 文本的 SHA-256 摘要，用于查找发布令牌而不保存原文。
    /// </summary>
    private static string Digest(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    /// <summary>
    /// 以固定时间字节比较核对令牌或身份文本；左侧为空时直接判定不匹配。
    /// </summary>
    private static bool Fixed(string? left, string right) => left is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
    /// <summary>
    /// 创建具有 HTTP 状态、稳定业务码及客户端说明的操作异常。
    /// </summary>
    private static ApiException Error(int status, string code, string detail) => new(status, code, detail);

    /// <summary>
    /// 在实例锁内预检已有库，拒启时保留主库和 WAL，正常初始化另开连接。
    /// </summary>
    private void ValidateExistingDatabase(bool hasWal, bool hasData)
    {
        // 预检连接在首次访问数据库前设置 WAL 策略，打开时不执行外键 PRAGMA。
        var options = new SqliteConnectionStringBuilder(_connectionString) { ForeignKeys = null };
        if (!hasWal)
        {
            // 单独的 SHM 只记录索引。没有 WAL 时直接读主库，避免只读打开也要求创建附属文件。
            options.Mode = SqliteOpenMode.ReadOnly;
            options.DataSource = new Uri(options.DataSource).AbsoluteUri + "?mode=ro&immutable=1";
        }
        using var probe = new SqliteConnection(options.ToString());
        probe.Open();
        if (hasWal)
        {
            // WAL 可能包含唯一已提交的版本。禁止最后一个连接关闭时合并或删除它。
            var result = raw.sqlite3_db_config(probe.Handle!, raw.SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE, 1, out var disabled);
            if (result != raw.SQLITE_OK || disabled != 1)
                throw new InvalidOperationException($"Cannot disable checkpoint on close for vernext.db (SQLite result {result}).");

            // 首次读取前独占连接，让 SQLite 在内存中重建 WAL 索引，不创建或修改 SHM。
            using var configure = Command(probe, "PRAGMA locking_mode = EXCLUSIVE; PRAGMA query_only = ON;");
            configure.ExecuteNonQuery();
        }
        ValidateSchemaVersion(probe, hasData);
    }

    /// <summary>
    /// 拒绝已有业务数据的未初始化库，以及不能直接打开的其他版本。
    /// </summary>
    private static int ValidateSchemaVersion(SqliteConnection connection, bool hasData)
    {
        var value = ReadSchemaVersion(connection);
        if (value == 0 && (hasData || HasUserObjects(connection)))
            throw new InvalidDataException("vernext.db has user_version 0 in an existing data directory. Restore the complete backup before starting.");
        if (value is not (0 or 4)) throw new InvalidDataException($"Unsupported Vernext database schema version: {value}. Expected 4; automatic migration is not supported.");
        return value;
    }

    /// <summary>
    /// 仅允许无业务痕迹的空库建表。新库和存量 schema 4 共用幂等索引初始化。
    /// </summary>
    private static void InitializeDatabase(SqliteConnection connection, bool hasData)
    {
        var value = ValidateSchemaVersion(connection, hasData);
        using (var journal = Command(connection, "PRAGMA journal_mode = WAL;")) journal.ExecuteScalar();
        using var transaction = connection.BeginTransaction();
        if (value == 0) CreateSchema(connection);
        using var indexes = Command(connection, """
            CREATE INDEX IF NOT EXISTS releases_app ON releases(app_id);
            CREATE INDEX IF NOT EXISTS releases_app_created ON releases(app_id, created_at DESC, release_id);
            CREATE INDEX IF NOT EXISTS tokens_app ON tokens(app_id);
            CREATE INDEX IF NOT EXISTS publications_channel_active ON publications(channel, active, release_id);
            """);
        indexes.ExecuteNonQuery();
        RebuildIndexes(connection);
        transaction.Commit();
    }

    /// <summary>
    /// 在首次启动的初始化事务中创建 schema 4 的表和约束。
    /// </summary>
    private static void CreateSchema(SqliteConnection connection)
    {
        using var schema = Command(connection, """
            CREATE TABLE administrator (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                username TEXT NOT NULL, salt BLOB NOT NULL, password_hash BLOB NOT NULL, stamp TEXT NOT NULL
            );
            CREATE TABLE apps (
                app_id TEXT PRIMARY KEY, name TEXT NOT NULL, public_key_pem TEXT NOT NULL
            );
            CREATE TABLE channels (
                app_id TEXT NOT NULL REFERENCES apps(app_id) ON DELETE CASCADE,
                name TEXT NOT NULL, ordinal INTEGER NOT NULL,
                PRIMARY KEY (app_id, name), UNIQUE (app_id, ordinal)
            );
            CREATE TABLE releases (
                release_id TEXT PRIMARY KEY, app_id TEXT NOT NULL REFERENCES apps(app_id) ON DELETE CASCADE,
                version TEXT NOT NULL, notes TEXT NOT NULL, revision INTEGER NOT NULL CHECK (revision > 0),
                sealed INTEGER NOT NULL CHECK (sealed IN (0, 1)), created_at TEXT NOT NULL
            );
            CREATE TABLE release_rids (
                release_id TEXT NOT NULL REFERENCES releases(release_id) ON DELETE CASCADE,
                rid TEXT NOT NULL, ordinal INTEGER NOT NULL,
                PRIMARY KEY (release_id, rid), UNIQUE (release_id, ordinal)
            );
            CREATE TABLE artifacts (
                artifact_id TEXT PRIMARY KEY, release_id TEXT NOT NULL, rid TEXT NOT NULL,
                file_name TEXT NOT NULL, format TEXT NOT NULL CHECK (format IN ('zip', 'tar.gz')),
                size INTEGER NOT NULL CHECK (size > 0), sha256 TEXT NOT NULL,
                UNIQUE (release_id, rid),
                FOREIGN KEY (release_id, rid) REFERENCES release_rids(release_id, rid) ON DELETE CASCADE
            );
            CREATE TABLE publications (
                release_id TEXT NOT NULL REFERENCES releases(release_id) ON DELETE CASCADE,
                channel TEXT NOT NULL, active INTEGER NOT NULL CHECK (active IN (0, 1)), published_at TEXT NOT NULL,
                is_forced INTEGER NOT NULL CHECK (is_forced IN (0, 1)),
                PRIMARY KEY (release_id, channel)
            );
            CREATE TABLE tokens (
                token_id TEXT PRIMARY KEY, app_id TEXT NOT NULL REFERENCES apps(app_id) ON DELETE CASCADE,
                name TEXT NOT NULL, digest TEXT NOT NULL UNIQUE,
                revoked INTEGER NOT NULL CHECK (revoked IN (0, 1)), created_at TEXT NOT NULL
            );
            PRAGMA user_version = 4;
            """);
        schema.ExecuteNonQuery();
    }

    /// <summary>
    /// 停止签名租借，再释放数据目录实例锁和写入门闩。
    /// </summary>
    public void Dispose()
    {
        _signingKeys.Dispose();
        _instanceLock.Dispose();
        _writeGate.Dispose();
    }
}
