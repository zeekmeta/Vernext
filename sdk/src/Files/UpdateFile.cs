using System.Diagnostics;
using Vernext.Directory.Internal;

namespace Vernext;

/// <summary>
/// 表示可重复读取的本地更新文件及其释放责任。
/// </summary>
/// <remarks>
/// 本类型记录文件路径和创建时的长度。直接使用借用文件时，调用方须保持文件可读且不变，
/// 并在校验或准备结束后释放。临时文件释放时删除，缓存文件释放时交还使用权。
/// </remarks>
public sealed class UpdateFile : IDisposable
{
    /// <summary>
    /// 是否在释放时承担临时归档的删除责任。
    /// </summary>
    private readonly bool _deleteOnDispose;
    /// <summary>
    /// 通过原子交换保证重复释放不会再次删除同一路径。
    /// </summary>
    private int _disposed;
    /// <summary>
    /// SDK 私有快照的所有权租约，从第一次写入持有到文件释放。
    /// </summary>
    private readonly FileStream? _owner;
    /// <summary>
    /// 缓存提供者转交的使用权；释放文件对象不删除正常缓存。
    /// </summary>
    private IDisposable? _cacheOwner;
    /// <summary>
    /// 本次是否复用了既有缓存；仅此情形的内容损坏允许编排重新获取一次。
    /// </summary>
    public bool WasCached { get; private init; }
    /// <summary>
    /// 当前文件是否已有稳定内容的租约，可直接用于校验和解压。
    /// </summary>
    internal bool IsPrivate => _owner is not null || _cacheOwner is not null;

    /// <summary>
    /// 保存规范化路径并读取当前长度，不长期持有文件句柄。
    /// </summary>
    /// <param name="filePath">经入口验证的现有文件绝对路径。</param>
    /// <param name="deleteOnDispose">是否在释放对象时删除该文件。</param>
    /// <param name="owner">私有快照对应的活动租约。</param>
    private UpdateFile(string filePath, bool deleteOnDispose, FileStream? owner = null)
    {
        FilePath = filePath;
        Length = new FileInfo(filePath).Length;
        _deleteOnDispose = deleteOnDispose;
        _owner = owner;
    }

    /// <summary>
    /// 获取更新文件的规范化绝对路径。
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// 获取创建本对象时记录的字节数，不随文件变化自动刷新。
    /// </summary>
    public long Length { get; }

    /// <summary>
    /// 引用已有本地更新文件，并记录其当前长度。
    /// </summary>
    /// <param name="filePath">现有本地更新文件的路径。</param>
    /// <param name="deleteOnDispose">是否接管文件并在释放时删除；默认为借用。</param>
    /// <returns>由调用方释放的更新文件对象。</returns>
    public static UpdateFile FromFile(string filePath, bool deleteOnDispose = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The update file was not found.", fullPath);
        }

        return new UpdateFile(fullPath, deleteOnDispose);
    }

    /// <summary>
    /// 接管一个缓存文件的使用权。提供者须保证持有期间内容稳定，并与缓存写入、清理互斥。
    /// </summary>
    /// <param name="filePath">完整归档的路径。</param>
    /// <param name="owner">释放后允许缓存再次写入或删除的使用权；创建失败时仍由提供者释放。</param>
    /// <param name="reused">是否使用了先前完整或部分缓存；刚从头下载的文件应为 false。</param>
    /// <returns>释放时交还使用权的文件对象；明确的完整性失败可删除该归档，提供者须容忍文件已被删除。</returns>
    public static UpdateFile FromCache(string filePath, IDisposable owner, bool reused)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return new UpdateFile(Path.GetFullPath(filePath), false) { _cacheOwner = owner, WasCached = reused };
    }

    /// <summary>
    /// 在持有缓存使用权时删除已证实损坏的内容；无法删除时保留原始校验失败，不进入重取循环。
    /// </summary>
    internal bool DiscardInvalidCache()
    {
        if (_cacheOwner is null) return false;
        try
        {
            DirectoryFiles.RejectLink(FilePath);
            File.Delete(FilePath);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ReportCleanupFailure(FilePath, error);
            return false;
        }
    }

    /// <summary>
    /// 在验证前固定外部文件的内容。默认下载已持有私有快照，可直接复用。
    /// </summary>
    internal Task<UpdateFile> StableAsync(CancellationToken token)
        => IsPrivate ? Task.FromResult(this) : CreatePrivateAsync(null, async output =>
        {
            await using var input = File.OpenRead(FilePath);
            if (input.Length != Length) throw new InvalidDataException("The update file length changed.");
            var remaining = Length;
            var buffer = new byte[64 * 1024];
            while (remaining > 0)
            {
                var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token).ConfigureAwait(false);
                if (count == 0) throw new InvalidDataException("The update file was truncated.");
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                remaining -= count;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("The update file grew while being copied.");
        });

    /// <summary>
    /// 在下载或复制前建立私有租约，收回同一位置中已经中断的写入。
    /// </summary>
    internal static async Task<UpdateFile> CreatePrivateAsync(string? directory, Func<Stream, Task> write)
    {
        var root = directory ?? Path.Combine(Path.GetTempPath(), "Vernext", "downloads");
        DirectoryFiles.CreatePrivateDirectory(root);
        foreach (var pending in System.IO.Directory.EnumerateDirectories(root, "*.vernext-download"))
        {
            var id = Path.GetFileNameWithoutExtension(pending);
            if (!Guid.TryParseExact(id, "N", out _) || id != id.ToLowerInvariant()) continue;
            try
            {
                using var abandoned = DirectoryFiles.Reclaim(pending);
                RemovePrivate(pending);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        var work = Path.Combine(root, $"{Guid.NewGuid():N}.vernext-download");
        DirectoryFiles.CreatePrivateDirectory(work);
        var owner = DirectoryFiles.Own(work);
        var path = Path.Combine(work, "payload");
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await write(output).ConfigureAwait(false);
            return new UpdateFile(path, true, owner);
        }
        catch
        {
            try { RemovePrivate(work); }
            catch (Exception cleanup) { ReportCleanupFailure(work, cleanup); }
            try { owner.Dispose(); }
            catch (Exception cleanup) { ReportCleanupFailure(work, cleanup); }
            throw;
        }
    }

    /// <summary>
    /// 持有租约时仅回收本组件创建的文件。删除失败保留标记，供下次访问时重试。
    /// </summary>
    private static void RemovePrivate(string work)
    {
        File.Delete(Path.Combine(work, "payload"));
        File.Delete(Path.Combine(work, "owner.lock"));
        System.IO.Directory.Delete(work);
    }

    /// <summary>
    /// 管理器与执行器独立释放各自持有的文件，隔离自定义缓存租约的释放异常。
    /// </summary>
    internal void ReleaseAfterPreparation()
    {
        try { Dispose(); }
        catch (Exception error) { ReportCleanupFailure(FilePath, error); }
    }

    /// <summary>
    /// 尽力记录准备阶段的清理失败，防止应用的诊断监听器中断其他资源释放或覆盖原始结果。
    /// </summary>
    internal static void ReportCleanupFailure(string resource, Exception error)
    {
        try { Trace.TraceWarning("Update cleanup failed for {0}: {1}", resource, error.Message); }
        catch (Exception) { }
    }

    /// <summary>
    /// 释放本对象；临时文件删除，缓存交还使用权，借用文件保持不变。
    /// </summary>
    /// <remarks>重复调用不重复删除；除文件已不存在外，删除错误向调用方传播。</remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_cacheOwner is { } cache)
        {
            _cacheOwner = null;
            cache.Dispose();
            return;
        }
        if (!_deleteOnDispose) return;

        try
        {
            if (_owner is null) File.Delete(FilePath);
            else RemovePrivate(Path.GetDirectoryName(FilePath)!);
        }
        catch (FileNotFoundException) { }
        finally { _owner?.Dispose(); }
    }
}
