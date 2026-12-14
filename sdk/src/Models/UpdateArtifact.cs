using Vernext.Internal;

namespace Vernext;

/// <summary>
/// 描述候选更新的一个完整归档，不规定下载地址方案或安装目录布局。
/// </summary>
public sealed class UpdateArtifact
{
    /// <summary>
    /// 创建完整归档的可选下载和校验信息。
    /// </summary>
    /// <param name="downloadUri">可选的绝对来源地址；由所选更新文件获取方式解释。</param>
    /// <param name="length">预期字节数；未知时为空，指定值不能为负。</param>
    /// <param name="sha256">预期的 64 位十六进制 SHA-256；所选验证器不需要时可为空。</param>
    public UpdateArtifact(Uri? downloadUri = null, long? length = null, string? sha256 = null)
    {
        if (downloadUri is not null && !downloadUri.IsAbsoluteUri)
        {
            throw new ArgumentException("The download URI must be absolute.", nameof(downloadUri));
        }

        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The artifact length cannot be negative.");
        }

        DownloadUri = downloadUri;
        Length = length;
        Sha256 = sha256 is null ? null : Sha256Value.Normalize(sha256);
    }

    /// <summary>
    /// 获取可选的绝对来源地址。
    /// </summary>
    public Uri? DownloadUri { get; }

    /// <summary>
    /// 获取预期归档字节数；未知时为空。
    /// </summary>
    public long? Length { get; }

    /// <summary>
    /// 获取规范化为大写十六进制的预期 SHA-256；未提供时为空。
    /// </summary>
    public string? Sha256 { get; }
}
