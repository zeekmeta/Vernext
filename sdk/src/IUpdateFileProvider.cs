namespace Vernext;

/// <summary>
/// 获取一个完整更新归档，成功后将返回文件的释放责任交给调用方。
/// </summary>
public interface IUpdateFileProvider
{
    /// <summary>
    /// 获取可重复读取的更新文件；失败或取消时收尾本次资源，支持缓存的实现可保留可续传内容。
    /// </summary>
    /// <param name="candidate">检查器选中的更新候选。</param>
    /// <param name="progress">可选进度接收器，线程调度由接收器负责。</param>
    /// <param name="cancellationToken">请求和文件写入的取消令牌。</param>
    /// <returns>由调用方释放的完整更新文件；不表示已通过内容验证。</returns>
    Task<UpdateFile> GetFileAsync(UpdateCandidate candidate, IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 只读查询下载缓存占用，可与获取文件并发；无缓存的实现返回空引用。
    /// </summary>
    Task<DownloadCacheInfo?> GetDownloadCacheInfoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<DownloadCacheInfo?>(null);
    }

    /// <summary>
    /// 删除闲置下载缓存，可与获取文件并发；必须保护正在使用的文件，不处理安装材料。
    /// </summary>
    /// <returns>空引用表示不支持；清理失败应在结果或异常中报告。</returns>
    Task<DownloadCacheClearResult?> ClearDownloadCacheAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<DownloadCacheClearResult?>(null);
    }
}
