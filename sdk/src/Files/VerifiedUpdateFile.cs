using Vernext.Internal;

namespace Vernext;

/// <summary>
/// 关联候选版本、本地更新文件及验证器提供的完整性验证结果。
/// </summary>
/// <remarks>
/// 创建本对象不会执行验证；调用方或验证器负责保证文件已通过所选校验。
/// 文件所有权仍属于原调用方，后续执行器可以按自身要求再次核对文件。
/// </remarks>
public sealed class VerifiedUpdateFile
{
    /// <summary>
    /// 保存已完成的验证结果，不读取文件或重新计算摘要。
    /// </summary>
    /// <param name="candidate">验证结果对应的更新候选。</param>
    /// <param name="file">已通过所选验证的借用更新文件。</param>
    /// <param name="sha256">验证器计算的可选 SHA-256；使用其他校验方式时可以为空。</param>
    public VerifiedUpdateFile(UpdateCandidate candidate, UpdateFile file, string? sha256 = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(file);

        Candidate = candidate;
        File = file;
        Sha256 = sha256 is null ? null : Sha256Value.Normalize(sha256);
    }

    /// <summary>
    /// 获取验证结果对应的更新候选。
    /// </summary>
    public UpdateCandidate Candidate { get; }

    /// <summary>
    /// 获取由调用方管理生命周期的本地更新文件。
    /// </summary>
    public UpdateFile File { get; }

    /// <summary>
    /// 获取验证器计算并规范化为大写十六进制的 SHA-256；未提供时为空。
    /// </summary>
    public string? Sha256 { get; }

    /// <summary>
    /// 获取更新文件对象创建时记录的字节数。
    /// </summary>
    public long Length => File.Length;
}
