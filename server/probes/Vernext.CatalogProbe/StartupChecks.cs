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
        var directory = Path.Combine(root, OperatingSystem.IsWindows() ? "数据 # %23 %" : "数据 ? # %23 %");
        var database = Path.Combine(directory, "vernext.db");
        string stamp;
        using (var store = new CatalogStore(directory))
        {
            await store.SetupAsync(new(store.SetupToken, "admin", "startup-probe"), default);
            stamp = store.AdminStamp ?? throw new InvalidOperationException("Missing administrator after setup.");
        }
        CheckMainFile(database, 4, hasWal: false);
        CheckRestart(directory, stamp);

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
        Console.WriteLine("Catalog startup passed: clean WAL shutdown, pending versions 0/2/4 and sidecar preservation.");
    }

    /// <summary>
    /// 关闭连接池，使最后一条写连接的释放真正触发正常闭库。
    /// </summary>
    private static SqliteConnection Connect(string path) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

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
    /// 不打开 SQLite，直接确认文件头仍为 WAL 模式、主库版本符合预期且快照没有 SHM。
    /// </summary>
    private static void CheckMainFile(string database, int version, bool hasWal)
    {
        var bytes = File.ReadAllBytes(database);
        var wal = new FileInfo(database + "-wal");
        if (bytes[18] != 2 || bytes[19] != 2 || BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(60)) != version ||
            wal.Exists != hasWal || hasWal && wal.Length <= 32 || File.Exists(database + "-shm"))
            throw new InvalidOperationException($"Unexpected WAL fixture: {database}.");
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
