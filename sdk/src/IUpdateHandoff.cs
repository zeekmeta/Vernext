namespace Vernext;

/// <summary>
/// 持有执行器已准备的更新及其资源，等待应用显式提交或放弃。
/// </summary>
/// <remarks>
/// 调用方独立拥有并负责异步释放，可在最终提交前将所有权转交给退出协调方。
/// 返回后的提交与释放不依赖管理器、容器、执行器或原下载文件继续存活。
/// 关闭否决或撤销安装安排本身不释放准备结果；提交点、重复调用与提交后的取消行为由具体执行器定义，
/// 释放未提交对象应放弃准备；已交接的事务不得因释放而丢失执行或恢复所需的资源。
/// </remarks>
public interface IUpdateHandoff : IAsyncDisposable
{
    /// <summary>
    /// 这份准备结果是否接受安装成功后重启的请求。值在准备成功时确定，实际启动结果由执行器记录。
    /// </summary>
    bool CanRestart { get; }

    /// <summary>
    /// 在应用选定的时机提交更新，并选择安装成功后是否重启应用。
    /// </summary>
    /// <param name="restart">是否在安装成功后重启；入口与参数由执行器在准备阶段确定。</param>
    /// <param name="cancellationToken">取消令牌；越过提交点后的取消边界由执行器说明。</param>
    /// <remarks>
    /// 请求重启却未准备有效入口时应在接管前拒绝，保留准备结果；提交不负责退出当前应用。
    /// 需要退出的执行方式由调用方先完成可否决的确认与必要业务收尾，再在进程仍存活的可等待位置提交；
    /// 不要求固定的 UI 或 Host 关闭顺序。
    /// </remarks>
    /// <returns>当前可确认的交接或执行结果；外部执行器已启动不代表安装完成。</returns>
    Task<UpdateResult> CommitAsync(bool restart, CancellationToken cancellationToken = default);

    /// <summary>
    /// 放弃尚可取消的更新，并释放对应的准备资源。
    /// </summary>
    /// <param name="cancellationToken">用于取消本次放弃操作的令牌。</param>
    /// <returns>取消结果；已经交接或提交的更新能否取消由执行器决定。</returns>
    Task<UpdateResult> CancelAsync(CancellationToken cancellationToken = default);
}
