namespace Vernext;

/// <summary>
/// 按具体更新方式将已验证的更新文件准备为可提交的交接对象。
/// </summary>
/// <remarks>
/// 实现须在准备返回前完成所需文件的读取或复制，返回的交接对象不得依赖原始文件继续存活。
/// 执行器及其所属容器可在准备成功后释放；后续提交与清理所需资源由交接对象独立拥有。
/// 执行条件、提交点及恢复语义由实现说明；应用决定提交时机和退出协调。
/// </remarks>
public interface IUpdateExecutor
{
    /// <summary>
    /// 根据已验证的更新文件准备交接对象，不隐式提交更新。
    /// </summary>
    /// <param name="verifiedFile">验证结果及其借用文件；实现不得释放调用方的文件。</param>
    /// <param name="progress">可选的进度接收器；实现不应假定存在 UI 线程上下文。</param>
    /// <param name="cancellationToken">用于取消准备的令牌；返回前须完成取消所需的收尾。</param>
    /// <returns>由调用方提交或释放的交接对象，独立持有后续执行所需的资源。</returns>
    Task<IUpdateHandoff> PrepareAsync(
        VerifiedUpdateFile verifiedFile,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
