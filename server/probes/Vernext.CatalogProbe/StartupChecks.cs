using System.Buffers.Binary;
using Microsoft.Data.Sqlite;

namespace Vernext.Server;

/// <summary>
/// 在隔离目录中验证正常闭库和缺少共享内存文件的 WAL 快照，拒启后直接比对磁盘内容。
/// </summary>
internal static class StartupChecks
{
    /// <summary>
    /// 用真实管理员记录区分恢复已有数据库与误建空库。Windows 文件名不允许问号。
    /// </summary>
    internal static async Task RunAsync(string root)
    {
        var directoryName = OperatingSystem.IsWindows() ? "数据 # %23 %" : "数据 ? # %23 %";
        var directory = Path.Combine(root, directoryName);
        var database = Path.Combine(directory, "vernext.db");
        string stamp;
        using (var store = new CatalogStore(directory))
        {
            await store.SetupAsync(new(store.SetupToken, "admin", "startup-probe"), default);
            stamp = store.AdminStamp ?? throw new InvalidOperationException("Missing administrator after setup.");
        }
        EnsureCheckpointed(database, 4);
        CheckRestart(directory, stamp);
        EnsureCheckpointed(database, 4);

        foreach (var (name, emptyWal) in new[] { ("main-only", false), ("empty-wal", true) })
        {
            var copy = System.IO.Directory.CreateDirectory(Path.Combine(root, name, directoryName)).FullName;
            var path = Path.Combine(copy, "vernext.db");
            File.Copy(database, path);
            CheckMainFile(path, 4, hasWal: false);
            if (emptyWal) File.WriteAllBytes(path + "-wal", []);
            CheckRestart(copy, stamp);
        }

        foreach (var version in new[] { 0, 2 })
        {
            var closed = System.IO.Directory.CreateDirectory(Path.Combine(directory, $"closed-{version}")).FullName;
            var path = Path.Combine(closed, "vernext.db");
            File.Copy(database, path);
            var pending = Path.Combine(directory, $"pending-{version}");
            using (var writer = Connect(path))
            {
                writer.Open();
                using var command = writer.CreateCommand();
                command.CommandText = $"PRAGMA wal_autocheckpoint = 0; PRAGMA user_version = {version};";
                command.ExecuteNonQuery();
                CopyPending(path, pending, 4);
            }
            EnsureCheckpointed(path, version);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
            CheckMainFile(path, version, hasWal: false);
            CheckRejected(closed, version);
            CheckRejected(pending, version);
            // 已有的共享内存文件也不能因预检而被删除或覆盖。
            File.WriteAllBytes(Path.Combine(pending, "vernext.db-shm"), [1, 2, 3]);
            CheckRejected(pending, version);
        }

        // 将完整 schema 4 和管理员一起提交到新库的 WAL，主库仍是空的 schema 0。
        var empty = Path.Combine(directory, "empty.db");
        var initialized = Path.Combine(directory, "pending-4");
        using (var writer = Connect(empty))
        using (var source = Connect(database))
        {
            writer.Open();
            using var command = writer.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;";
            command.ExecuteNonQuery();
            source.Open();
            source.BackupDatabase(writer);
            CopyPending(empty, initialized, 0);
        }
        // 即使主库没有用户表，单独留下的空 WAL 或 SHM 仍是目录已使用的证据。
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var partial = System.IO.Directory.CreateDirectory(Path.Combine(directory, "only" + suffix)).FullName;
            var path = Path.Combine(partial, "vernext.db");
            File.Copy(Path.Combine(initialized, "vernext.db"), path);
            File.WriteAllBytes(path + suffix, []);
            CheckRejected(partial, 0);
        }
        CheckRestart(initialized, stamp);
        Console.WriteLine("Catalog startup passed: closed database restarts, empty WAL, pending versions 0/2/4 and sidecar preservation.");
    }

    /// <summary>
    /// 关闭连接池，使最后一条写连接的释放真正触发正常闭库。
    /// </summary>
    private static SqliteConnection Connect(string path) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

    /// <summary>
    /// 在写连接关闭后检查主库版本。若 WAL 仍有内容，先执行检查点，再确认主库可以单独复制。
    /// </summary>
    private static void EnsureCheckpointed(string database, int version)
    {
        if (new FileInfo(database + "-wal") is { Exists: true, Length: > 0 })
        {
            using var connection = Connect(database);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            var busy = command.ExecuteScalar();
            if (busy is not 0L)
                throw new InvalidOperationException($"WAL checkpoint did not complete: {database}. busy={busy}.");
        }
        CheckMainFile(database, version, hasWal: null);
    }

    /// <summary>
    /// 在写入已提交且连接尚未关闭时复制主库和 WAL，不带可重建的 SHM。
    /// </summary>
    private static void CopyPending(string source, string directory, int mainVersion)
    {
        System.IO.Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "vernext.db");
        File.Copy(source, database);
        File.Copy(source + "-wal", database + "-wal");
        CheckMainFile(database, mainVersion, hasWal: true);
    }

    /// <summary>
    /// 直接检查主库文件头。hasWal 为 true 时要求带帧的 WAL，为 false 时要求无附属文件，
    /// 为 null 时允许已刷盘的闭库残留空 WAL 或 SHM。
    /// </summary>
    private static void CheckMainFile(string database, int version, bool? hasWal)
    {
        var bytes = File.ReadAllBytes(database);
        var mainVersion = bytes.Length >= 64 ? BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(60)) : (int?)null;
        var wal = new FileInfo(database + "-wal");
        var walExists = wal.Exists;
        var walLength = walExists ? wal.Length : (long?)null;
        var shmExists = File.Exists(database + "-shm");
        var validSidecars = hasWal switch
        {
            true => walLength > 32 && !shmExists,
            false => !walExists && !shmExists,
            null => walLength is null or 0
        };
        if (bytes.Length < 20 || bytes[18] != 2 || bytes[19] != 2 || mainVersion != version || !validSidecars)
        {
            var format = bytes.Length >= 20 ? $"{bytes[18]}/{bytes[19]}" : "missing";
            throw new InvalidOperationException(
                $"Unexpected WAL fixture: {database}. format={format}, version={mainVersion?.ToString() ?? "missing"}, " +
                $"walExists={walExists}, walLength={walLength?.ToString() ?? "missing"}, shmExists={shmExists}.");
        }
    }

    /// <summary>
    /// 确认启动后读到原有管理员，未丢弃尚未写入主库的提交。
    /// </summary>
    private static void CheckRestart(string directory, string stamp)
    {
        using var store = new CatalogStore(directory);
        if (store.AdminStamp != stamp) throw new InvalidOperationException($"Lost administrator in {directory}.");
    }

    /// <summary>
    /// 拒启必须报告实际版本，并保持主库和附属文件的存在状态与内容。
    /// </summary>
    private static void CheckRejected(string directory, int version)
    {
        var database = Path.Combine(directory, "vernext.db");
        var files = new[] { database, database + "-wal", database + "-shm" };
        var before = files.ToDictionary(path => path, path => File.Exists(path) ? File.ReadAllBytes(path) : null);
        var expected = version == 0 ? "vernext.db has user_version 0" : $"Unsupported Vernext database schema version: {version}.";
        try
        {
            using var store = new CatalogStore(directory);
            throw new InvalidOperationException($"Startup accepted schema {version} in {directory}.");
        }
        catch (InvalidDataException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { }
        foreach (var (path, bytes) in before)
            if (bytes is null ? File.Exists(path) : !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                throw new InvalidOperationException($"Rejected startup changed {path}.");
    }
}
