namespace Vernext;

/// <summary>
/// 描述签名清单中的不可变归档，不规定消费应用的安装布局。
/// </summary>
public sealed record ManifestArtifact
{
    /// <summary>
    /// 获取完整 HTTP/HTTPS 下载地址，或相对于清单地址的 URL。
    /// </summary>
    public required string Url { get; init; }

    /// <summary>
    /// 获取实际归档字节数。
    /// </summary>
    public long Size { get; init; }

    /// <summary>
    /// 获取归档的十六进制 SHA-256。
    /// </summary>
    public required string Sha256 { get; init; }
}
