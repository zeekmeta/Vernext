namespace Vernext;

/// <summary>
/// 应用的更新入口，组合检查、获取、验证和准备；应用决定交互及退出时机。
/// </summary>
/// <remarks>
/// 直接创建与 DI 解析使用同一契约；检查、历史查询及下载准备按序执行。
/// 缓存统计与清理可并发执行并与下载准备并行；释放管理器前须等待全部操作结束。
/// 准备结果的所有权在成功返回时交给调用方；管理器释放不提交、取消或释放已交出的对象。
/// 本接口不接管宿主退出、运行租约或退出时安装安排。
/// </remarks>
public interface IUpdateManager : IDisposable
{
    /// <summary>
    /// 获取本管理器检查更新时使用的当前应用版本。
    /// </summary>
    /// <remarks>
    /// 优先使用 UpdateOptions.CurrentVersion，否则在访问时读取入口程序集的发布版本，缺失时使用程序集版本。
    /// 保留原始版本字符串，供界面显示和检查共用；不读取 Vernext 组件版本。
    /// </remarks>
    /// <exception cref="InvalidOperationException">未配置版本且无法从入口程序集确定版本。</exception>
    string CurrentVersion { get; }

    /// <summary>
    /// 检查更新；不初始化安装目录、不启动 helper。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>检查器给出的完整结果；失败时抛出异常。</returns>
    Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取当前来源的发布历史；空引用表示不支持，空列表表示暂无发布，请求失败抛出异常。
    /// </summary>
    /// <param name="offset">从零开始的记录偏移。</param>
    /// <param name="cancellationToken">取消本次查询。</param>
    /// <returns>来源提供的展示记录，或表示不支持的空引用。</returns>
    Task<UpdateHistory?> GetHistoryAsync(int offset = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// 只读查询下载缓存占用；空引用表示所选文件获取组件不提供缓存管理。
    /// </summary>
    /// <param name="cancellationToken">取消本次统计及等待。</param>
    /// <returns>当前占用快照，或表示不支持的空引用。</returns>
    Task<DownloadCacheInfo?> GetDownloadCacheInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 清理闲置下载缓存并返回实际结果；跳过正在使用的文件，不取消下载或影响已准备的更新。
    /// </summary>
    /// <param name="cancellationToken">取消后续清理，已经删除的内容不恢复。</param>
    /// <returns>实际删除量、跳过数与逐项错误，或表示不支持的空引用。</returns>
    Task<DownloadCacheClearResult?> ClearDownloadCacheAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取、验证并准备更新，释放下载文件后交出独立的交接对象；不隐式提交。
    /// </summary>
    /// <param name="candidate">选中的更新候选。</param>
    /// <param name="progress">可选进度接收器，线程调度由接收器负责。</param>
    /// <param name="cancellationToken">取消令牌；取消完成前收尾已开始的工作。</param>
    /// <returns>由应用提交或释放的交接对象。</returns>
    Task<IUpdateHandoff> DownloadAndPrepareAsync(UpdateCandidate candidate,
        IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default);
}
