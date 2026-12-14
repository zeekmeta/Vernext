namespace Vernext;

/// <summary>
/// 一次缓存清理的实际结果，保留占用和逐文件失败，避免把部分完成报告为全部成功。
/// </summary>
/// <param name="DeletedBytes">已经删除的归档字节数。</param>
/// <param name="SkippedFiles">因正在使用而跳过的归档数量。</param>
/// <param name="Errors">无法删除的缓存项及错误；键是缓存标识，不含下载地址。</param>
public sealed record DownloadCacheClearResult(long DeletedBytes, int SkippedFiles, IReadOnlyDictionary<string, string> Errors);
