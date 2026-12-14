using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vernext.Directory.Internal;
using IO = System.IO.Directory;

namespace Vernext.Files.Internal;

/// <summary>
/// 管理 HTTP 归档缓存。各归档独占使用，锁文件的生命周期独立于缓存内容。
/// </summary>
internal sealed class DownloadCache
{
    /// <summary>
    /// 在写入条目内容前创建的空文件，用于识别下载器拥有的目录。
    /// </summary>
    private const string OwnerMarker = ".vernext-owner";

    /// <summary>
    /// 缓存目录；不包含安装事务材料。
    /// </summary>
    private readonly string _root;
    /// <summary>
    /// 闲置归档预算，不计正在使用的文件。
    /// </summary>
    private readonly long _maxBytes;
    /// <summary>
    /// 未使用条目的保留时间。
    /// </summary>
    private readonly TimeSpan _retention;
    /// <summary>
    /// 保存稳定的每归档锁文件，供同一摘要的后续下载和清理复用。
    /// </summary>
    private string LocksDirectory => Path.Combine(_root, "locks");
    /// <summary>
    /// 保存可回收的归档内容及续传记录，维护操作只枚举这里。
    /// </summary>
    private string EntriesDirectory => Path.Combine(_root, "entries");

    /// <summary>
    /// 只保存配置；首次下载时才创建目录。
    /// </summary>
    internal DownloadCache(string? directory, long maxBytes, TimeSpan retention)
    {
        if (directory is not null) ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (retention < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retention));
        _root = Path.GetFullPath(directory ?? DefaultDirectory());
        _maxBytes = maxBytes;
        _retention = retention;
    }

    /// <summary>
    /// 按应用路径隔离当前用户的缓存，不依赖更新服务身份或可写安装目录。
    /// </summary>
    private static string DefaultDirectory()
    {
        var application = DirectoryFiles.Canonical(AppContext.BaseDirectory);
        if (OperatingSystem.IsWindows()) application = application.ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(application))).ToLowerInvariant();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Caches")
            : Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { } xdg && Path.IsPathFullyQualified(xdg)
                ? xdg : Path.Combine(home, ".cache");
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
        return Path.Combine(root, "Vernext", key, "downloads");
    }

    /// <summary>
    /// 取得指定摘要的独占使用权；同一归档的并发获取可取消等待，清理不会删除使用中的条目。
    /// </summary>
    internal async Task<Entry> AcquireAsync(string hash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DirectoryFiles.CreatePrivateDirectory(_root);
        var path = Path.Combine(EntriesDirectory, hash.ToLowerInvariant());
        FileStream owner;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                owner = LockEntry(path);
                break;
            }
            catch (DirectoryLockBusyException) { await Task.Delay(25, token).ConfigureAwait(false); }
        }
        try
        {
            token.ThrowIfCancellationRequested();
            DirectoryFiles.CreatePrivateDirectory(EntriesDirectory);
            DirectoryFiles.CreatePrivateDirectory(path);
            if (!HasOwner(path))
            {
                if (IO.EnumerateFileSystemEntries(path).Any())
                    throw new IOException($"The download cache entry is not owned by Vernext: {path}");

                // 创建空文件即完成认领，进程中断无需补写内容。
                using var marker = new FileStream(Path.Combine(path, OwnerMarker), FileMode.CreateNew, FileAccess.Write,
                    FileShare.Read, 1, FileOptions.WriteThrough);
                marker.Flush(flushToDisk: true);
            }
            return new Entry(this, path, owner);
        }
        catch { owner.Dispose(); throw; }
    }

    /// <summary>
    /// 尝试取得归档锁。只有取得文件或清理已认领的条目时才创建锁文件。
    /// </summary>
    private FileStream LockEntry(string path, bool existingOnly = false)
    {
        var locks = LocksDirectory;
        if (existingOnly) _ = PathExists(locks, directory: true);
        else DirectoryFiles.CreatePrivateDirectory(locks);
        var file = Path.Combine(locks, Path.GetFileName(path) + ".lock");
        return DirectoryNative.Lock(file, exclusive: true,
            busyMessage: "The download cache entry is in use.", existingOnly: existingOnly);
    }

    /// <summary>
    /// 扫描当前存在的条目目录。目录缺失时视为空缓存，访问错误交给调用方。
    /// </summary>
    private string[] Entries()
    {
        if (!PathExists(_root, directory: true) || !PathExists(EntriesDirectory, directory: true)) return [];
        try
        {
            return IO.EnumerateDirectories(EntriesDirectory).Where(static path =>
            {
                var id = Path.GetFileName(path.AsSpan());
                return id.Length == 64 && !id.ContainsAnyExcept("0123456789abcdef");
            }).ToArray();
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    /// <summary>
    /// 核对缓存路径类型并拒绝链接。只有路径确实缺失时返回 false。
    /// </summary>
    private static bool PathExists(string path, bool directory = false)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        CheckType(path, attributes, directory);
        return true;
    }

    /// <summary>
    /// 检查同一次元数据查询返回的路径类型，拒绝设备和所有重解析点。
    /// </summary>
    private static void CheckType(string path, FileAttributes attributes, bool directory)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
            throw new InvalidDataException($"Unexpected download cache path type: {path}");
    }

    /// <summary>
    /// 在同一份文件快照上核对类型并读取长度或时间。路径缺失时 Attributes 返回 -1。
    /// </summary>
    private static FileInfo? ReadFile(string path)
    {
        var file = new FileInfo(path);
        var attributes = file.Attributes;
        if (attributes == (FileAttributes)(-1)) return null;
        CheckType(path, attributes, directory: false);
        return file;
    }

    /// <summary>
    /// 读出文件的当前长度，允许快照期间文件已经消失。
    /// </summary>
    private static long? ReadLength(string path) => ReadFile(path)?.Length;

    /// <summary>
    /// 只将含有有效标记的目录认作缓存条目，独立的锁文件不授予目录所有权。
    /// </summary>
    private static bool HasOwner(string path)
        => PathExists(path, directory: true) && ReadLength(Path.Combine(path, OwnerMarker)) == 0;

    /// <summary>
    /// 读取上次使用时刻，只有归属标记的中断条目可立即回收。
    /// </summary>
    private static DateTime LastUsed(string path)
        => ReadFile(Path.Combine(path, "record.json"))?.LastWriteTimeUtc ?? DateTime.MinValue;

    /// <summary>
    /// 返回一次占用快照，统计不创建文件，也不等待其他操作释放归档。
    /// </summary>
    internal DownloadCacheInfo GetInfo(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long total = 0, active = 0;
        foreach (var path in Entries())
        {
            token.ThrowIfCancellationRequested();
            if (!HasOwner(path)) continue;
            var occupied = false;
            FileStream? owner = null;
            try { owner = LockEntry(path, existingOnly: true); }
            catch (DirectoryLockBusyException) { occupied = true; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            using (owner)
            {
                if (!HasOwner(path)) continue;
                var bytes = ReadLength(Path.Combine(path, "payload")) ?? 0;
                total += bytes;
                if (occupied) active += bytes;
            }
        }
        return new(total, active);
    }

    /// <summary>
    /// 显式清理所有闲置条目，逐项返回清理失败。
    /// </summary>
    internal DownloadCacheClearResult Clear(CancellationToken token) => Clean(all: true, token);

    /// <summary>
    /// 在下载前及归还使用权后按闲置容量和保留期回收，失败保留诊断。
    /// </summary>
    internal void Trim(CancellationToken token = default)
    {
        try
        {
            var result = Clean(all: _maxBytes == 0, token);
            foreach (var error in result.Errors) Trace.TraceWarning("Download cache cleanup failed for {0}: {1}", error.Key, error.Value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { Trace.TraceWarning("Download cache cleanup failed: {0}", error.Message); }
    }

    /// <summary>
    /// 无锁估算包含在用归档的总量。预算内只返回过期候选，超预算时返回 null，改在锁内核算闲置量。
    /// </summary>
    private List<string>? Scan(IReadOnlyList<string> paths, DateTime now, Dictionary<string, string> errors, CancellationToken token)
    {
        var expired = new List<string>();
        long total = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!HasOwner(path)) continue;
                var bytes = ReadLength(Path.Combine(path, "payload")) ?? 0;
                if (bytes > _maxBytes - total) return null;
                total += bytes;
                if (Expired(LastUsed(path), now)) expired.Add(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { errors[Path.GetFileName(path)] = error.Message; }
        }
        return expired;
    }

    /// <summary>
    /// 认领后尚未写入记录的中断条目可立即回收，包括没有正文的空目录。
    /// </summary>
    private bool Expired(DateTime used, DateTime now) => used == DateTime.MinValue || now - used >= _retention;

    /// <summary>
    /// 显式清理和零预算直接尝试加锁。正预算下先只读筛选，只有可能超预算时才收集闲置快照。
    /// </summary>
    private DownloadCacheClearResult Clean(bool all, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var errors = new Dictionary<string, string>();
        IReadOnlyList<string> paths = Entries();
        var now = DateTime.UtcNow;
        var checkBudget = !all;
        if (!all && Scan(paths, now, errors, token) is { } expired)
        {
            if (expired.Count == 0) return new(0, 0, errors);
            paths = expired;
            checkBudget = false;
        }

        var idle = new List<(string Path, long? Bytes, DateTime Used)>();
        var skipped = 0;
        long deleted = 0, retained = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // 只为已认领的目录创建锁，初扫并不保证锁文件已存在。
                if (!HasOwner(path)) continue;
                using var owner = LockEntry(path);
                if (!HasOwner(path)) continue;
                var bytes = ReadLength(Path.Combine(path, "payload"));
                if (checkBudget) retained += bytes ?? 0;
                var used = all ? DateTime.MinValue : LastUsed(path);
                if (all || Expired(used, now)) DeleteEntry(path, bytes, ref deleted);
                else if (checkBudget) idle.Add((path, bytes, used));
            }
            catch (DirectoryLockBusyException) { skipped++; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { errors[Path.GetFileName(path)] = error.Message; }
        }

        // 过期清理可能在删除正文之前或之后失败，只扣除已删除的正文字节。
        if (checkBudget) retained -= deleted;
        if (retained <= _maxBytes) return new(deleted, skipped, errors);
        idle.Sort(static (left, right) =>
        {
            var byTime = left.Used.CompareTo(right.Used);
            return byTime != 0 ? byTime : string.CompareOrdinal(left.Path, right.Path);
        });
        foreach (var item in idle)
        {
            token.ThrowIfCancellationRequested();
            if (retained <= _maxBytes) break;
            // 先移除旧快照，只把锁内确认仍然闲置的字节计回预算。
            retained -= item.Bytes ?? 0;
            var before = deleted;
            try
            {
                using var owner = LockEntry(item.Path, existingOnly: true);
                if (!HasOwner(item.Path)) continue;
                var bytes = ReadLength(Path.Combine(item.Path, "payload"));
                retained += bytes ?? 0;
                if (LastUsed(item.Path) != item.Used || bytes != item.Bytes) continue;
                DeleteEntry(item.Path, bytes, ref deleted);
            }
            catch (DirectoryLockBusyException) { skipped++; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { errors[Path.GetFileName(item.Path)] = error.Message; }
            finally { retained -= deleted - before; }
        }
        return new(deleted, skipped, errors);
    }

    /// <summary>
    /// 在归档锁内删除已认领条目的已知文件。正文删除后立即累计实际字节，后续失败保留归属标记。
    /// </summary>
    private static void DeleteEntry(string path, long? bytes, ref long deleted)
    {
        if (bytes is { } length)
        {
            File.Delete(Path.Combine(path, "payload"));
            deleted += length;
        }
        foreach (var name in new[] { "record.json", "record.tmp" })
        {
            var file = Path.Combine(path, name);
            if (PathExists(file)) File.Delete(file);
        }
        var marker = Path.Combine(path, OwnerMarker);
        if (PathExists(marker)) File.Delete(marker);
        if (!IO.EnumerateFileSystemEntries(path).Any()) IO.Delete(path);
    }

    /// <summary>
    /// 缓存条目的使用权；交给 UpdateFile 后一直持有到校验和准备结束。
    /// </summary>
    internal sealed class Entry : IDisposable
    {
        /// <summary>
        /// 用于释放后触发淘汰的所属缓存。
        /// </summary>
        private readonly DownloadCache _cache;
        /// <summary>
        /// 单条归档目录。
        /// </summary>
        private readonly string _path;
        /// <summary>
        /// 当前操作的跨进程独占锁。
        /// </summary>
        private FileStream? _owner;
        /// <summary>
        /// 固定的归档文件路径。
        /// </summary>
        internal string Payload => Path.Combine(_path, "payload");
        /// <summary>
        /// 续传元数据；坏记录只使缓存失效，不成为更新失败的原因。
        /// </summary>
        internal CacheRecord Record { get; private set; }

        /// <summary>
        /// 在条目锁下读取元数据，并拒绝链接。
        /// </summary>
        internal Entry(DownloadCache cache, string path, FileStream owner)
        {
            _cache = cache;
            _path = path;
            _owner = owner;
            _ = PathExists(Payload);
            var record = Path.Combine(path, "record.json");
            var hasRecord = PathExists(record);
            try { Record = hasRecord ? DirectoryFiles.ReadJson(record, CacheJsonContext.Default.CacheRecord) : new(); }
            catch (Exception error) when (error is JsonException or InvalidDataException) { Record = new(); }
            if (Record.Schema != 1 || Record.Length is < 0) Record = new();
        }

        /// <summary>
        /// 原子保存续传事实；进程退出后按实际正文长度续传。
        /// </summary>
        internal void Save(CacheRecord record)
        {
            var temporary = Path.Combine(_path, "record.tmp");
            var destination = Path.Combine(_path, "record.json");
            _ = PathExists(temporary);
            _ = PathExists(destination);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, record, CacheJsonContext.Default.CacheRecord);
                stream.Flush(true);
            }
            File.Move(temporary, destination, overwrite: true);
            Record = record;
        }

        /// <summary>
        /// 持锁更新使用时刻或即时回收零预算条目，再归还使用权。
        /// </summary>
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            try
            {
                if (PathExists(_cache._root, directory: true) &&
                    PathExists(_cache.EntriesDirectory, directory: true) && HasOwner(_path))
                {
                    if (_cache._maxBytes == 0)
                    {
                        long deleted = 0;
                        DeleteEntry(_path, ReadLength(Payload), ref deleted);
                    }
                    else
                    {
                        var record = Path.Combine(_path, "record.json");
                        if (PathExists(record)) File.SetLastWriteTimeUtc(record, DateTime.UtcNow);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { Trace.TraceWarning("Download cache release failed: {0}", error.Message); }
            finally { owner.Dispose(); }
            _cache.Trim();
        }
    }
}

/// <summary>
/// 单个缓存的私有续传记录；地址只保留指纹，不落盘令牌或完整下载 URL。
/// </summary>
internal sealed record CacheRecord
{
    /// <summary>
    /// 当前缓存格式；没有历史迁移路径。
    /// </summary>
    public int Schema { get; init; } = 1;
    /// <summary>
    /// 发起请求地址的 SHA-256，用于限定 ETag 的适用资源。
    /// </summary>
    public string? Source { get; init; }
    /// <summary>
    /// 服务端的强 ETag，供 If-Range 使用。
    /// </summary>
    public string? EntityTag { get; init; }
    /// <summary>
    /// 已知的完整归档长度。
    /// </summary>
    public long? Length { get; init; }
    /// <summary>
    /// 是否已收到完整响应；使用前仍须完整验证。
    /// </summary>
    public bool Complete { get; init; }
}

/// <summary>
/// 缓存记录的静态序列化元数据。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CacheRecord))]
internal partial class CacheJsonContext : JsonSerializerContext;
