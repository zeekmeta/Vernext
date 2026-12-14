namespace Vernext;

/// <summary>
/// 按发布者约定验证更新文件，成功后提供执行器需要的验证证据。
/// </summary>
public interface IUpdateFileVerifier
{
    /// <summary>
    /// 验证借用文件，不改变其所有权；验证不通过时抛出异常。
    /// </summary>
    /// <param name="candidate">检查器选中的候选及其验证信息。</param>
    /// <param name="file">借用文件，操作期间不得修改或释放。</param>
    /// <param name="progress">可选进度接收器，线程调度由接收器负责。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>关联输入文件的验证证据；创建证据前必须完成所声明的验证。</returns>
    /// <exception cref="UpdateFileIntegrityException">内容与预期长度或摘要不符；管理器据此丢弃坏缓存，复用的旧缓存最多重取一次。</exception>
    Task<VerifiedUpdateFile> VerifyAsync(UpdateCandidate candidate, UpdateFile file,
        IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default);
}
