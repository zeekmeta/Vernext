namespace Vernext;

/// <summary>
/// 查询时下载缓存的字节占用快照；不包含安装暂存、备份或服务端归档。
/// </summary>
/// <param name="TotalBytes">识别出的缓存归档总字节数，包含部分下载。</param>
/// <param name="InUseBytes">查询时正在使用的归档字节数。</param>
public sealed record DownloadCacheInfo(long TotalBytes, long InUseBytes)
{
    /// <summary>
    /// 查询时未被使用的字节数；实际可释放量由清理结果确定。
    /// </summary>
    public long ReclaimableBytes => TotalBytes - InUseBytes;
}
