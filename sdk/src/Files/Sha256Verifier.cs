using System.Security.Cryptography;

namespace Vernext;

/// <summary>
/// 根据候选归档的 SHA-256 和可选长度验证本地更新文件。
/// </summary>
public sealed class Sha256Verifier : IUpdateFileVerifier
{
    /// <summary>
    /// 读取更新文件并核对长度和 SHA-256，返回实际计算的验证结果。
    /// </summary>
    /// <param name="candidate">必须包含预期 SHA-256 的更新候选。</param>
    /// <param name="file">借用的更新文件；验证期间不得修改或释放。</param>
    /// <param name="progress">可选的字节进度接收器；线程调度由接收器负责。</param>
    /// <param name="cancellationToken">用于取消文件读取的令牌。</param>
    /// <returns>关联原文件的验证结果，不改变文件所有权。</returns>
    /// <exception cref="UpdateFileIntegrityException">长度或 SHA-256 不匹配，或读取期间长度发生变化。</exception>
    public async Task<VerifiedUpdateFile> VerifyAsync(
        UpdateCandidate candidate,
        UpdateFile file,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(file);

        var artifact = candidate.Artifact
            ?? throw new InvalidOperationException("The candidate has no artifact metadata.");
        var expectedHash = artifact.Sha256
            ?? throw new InvalidOperationException("The candidate has no SHA-256 value.");

        if (artifact.Length is not null && artifact.Length.Value != file.Length)
        {
            throw new UpdateFileIntegrityException(
                $"The update file length ({file.Length}) does not match the candidate length ({artifact.Length.Value}).");
        }

        await using var stream = new FileStream(
            file.FilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long completed = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            completed += read;
            progress?.Report(new UpdateProgress(UpdateProgressStage.Verifying, completed, file.Length));
        }

        var actualHash = Convert.ToHexString(hash.GetHashAndReset());
        if (completed != file.Length)
        {
            throw new UpdateFileIntegrityException("The update file length changed while it was being verified.");
        }

        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateFileIntegrityException("The update file SHA-256 does not match the candidate.");
        }

        return new VerifiedUpdateFile(candidate, file, actualHash);
    }
}
