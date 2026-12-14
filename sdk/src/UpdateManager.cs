using System.Reflection;
using Vernext.Directory;

namespace Vernext;

/// <summary>
/// 组合检查、获取、验证和执行；手动创建与容器接入使用同一流程。
/// </summary>
/// <remarks>
/// 构造函数借用所有协作者，Create 仅拥有其补齐的默认组件。
/// 不接管业务生命周期；释放前等待操作结束，交接对象由应用独立提交或释放。
/// </remarks>
public sealed class UpdateManager : IUpdateManager
{
    /// <summary>
    /// 选择最终候选的检查器；由构造调用方或便捷入口决定其生命周期。
    /// </summary>
    private readonly IUpdateChecker _checker;
    /// <summary>
    /// 取得可重复读取归档的协作者；获取成功后由管理器负责释放返回文件。
    /// </summary>
    private readonly IUpdateFileProvider _fileProvider;
    /// <summary>
    /// 验证归档的协作者；验证结果仍借用原始更新文件。
    /// </summary>
    private readonly IUpdateFileVerifier _fileVerifier;
    /// <summary>
    /// 将已验证文件准备为独立交接对象的执行器。
    /// </summary>
    private readonly IUpdateExecutor _executor;
    /// <summary>
    /// 创建时固定的配置快照，防止调用方随后修改集合影响运行流程。
    /// </summary>
    private readonly UpdateOptions _options;
    /// <summary>
    /// 仅包含 Create 补齐且需要释放的组件；构造注入和容器组件不在此列表中。
    /// </summary>
    private IDisposable[] _ownedResources = [];
    /// <summary>
    /// 标记管理器已释放；调用方应先结束操作，再释放管理器。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 使用明确的协作者创建管理器；不联网、不解析安装目录、不启动 helper。
    /// </summary>
    /// <param name="checker">必需的检查器，返回最终候选。</param>
    /// <param name="fileProvider">必需的文件获取器。</param>
    /// <param name="fileVerifier">必需的文件验证器。</param>
    /// <param name="executor">必需的执行器。</param>
    /// <param name="options">可选应用配置；当前版本为空时，在访问 CurrentVersion 或检查时读取入口程序集版本。</param>
    public UpdateManager(IUpdateChecker checker, IUpdateFileProvider fileProvider,
        IUpdateFileVerifier fileVerifier, IUpdateExecutor executor, UpdateOptions? options = null)
    {
        _checker = checker ?? throw new ArgumentNullException(nameof(checker));
        _fileProvider = fileProvider ?? throw new ArgumentNullException(nameof(fileProvider));
        _fileVerifier = fileVerifier ?? throw new ArgumentNullException(nameof(fileVerifier));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _options = (options ?? new UpdateOptions()).Snapshot();
    }

    /// <summary>
    /// 从 JSON 更新地址创建默认管理器；静态文件与返回相同格式的 API 使用相同协议。
    /// </summary>
    /// <param name="updateUrl">完整更新信息地址。</param>
    /// <param name="options">可选配置；公钥存在时要求签名清单，不允许同时指定服务基地址。</param>
    /// <param name="fileProvider">可选借用的文件获取器。</param>
    /// <param name="fileVerifier">可选借用的文件验证器。</param>
    /// <param name="executor">可选借用的执行器。</param>
    /// <returns>应用负责释放的管理器，拥有内部补齐的组件。</returns>
    public static UpdateManager Create(Uri updateUrl, UpdateOptions? options = null,
        IUpdateFileProvider? fileProvider = null, IUpdateFileVerifier? fileVerifier = null, IUpdateExecutor? executor = null)
    {
        ArgumentNullException.ThrowIfNull(updateUrl);
        var settings = (options ?? new UpdateOptions()).Snapshot();
        return CreateCore(JsonUpdateChecker.FromOptions(settings, updateUrl), true, settings, fileProvider, fileVerifier, executor);
    }

    /// <summary>
    /// 从 Vernext Server 配置创建管理器，自动组合应用、渠道和当前 RID 的签名更新地址。
    /// </summary>
    /// <param name="options">必须包含服务地址、应用标识和发布公钥。</param>
    /// <param name="fileProvider">可选借用的文件获取器。</param>
    /// <param name="fileVerifier">可选借用的文件验证器。</param>
    /// <param name="executor">可选借用的执行器。</param>
    /// <returns>应用负责释放的管理器。</returns>
    public static UpdateManager Create(UpdateOptions options, IUpdateFileProvider? fileProvider = null,
        IUpdateFileVerifier? fileVerifier = null, IUpdateExecutor? executor = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Snapshot();
        return CreateCore(JsonUpdateChecker.FromOptions(settings), true, settings, fileProvider, fileVerifier, executor);
    }

    /// <summary>
    /// 使用自定义检查器创建管理器，补齐未提供的默认组件，不改变传入组件的所有权。
    /// </summary>
    /// <param name="checker">必需的借用检查器。</param>
    /// <param name="options">可选应用配置。</param>
    /// <param name="fileProvider">可选借用的文件获取器。</param>
    /// <param name="fileVerifier">可选借用的文件验证器。</param>
    /// <param name="executor">可选借用的执行器。</param>
    /// <returns>应用负责释放的管理器。</returns>
    public static UpdateManager Create(IUpdateChecker checker, UpdateOptions? options = null,
        IUpdateFileProvider? fileProvider = null, IUpdateFileVerifier? fileVerifier = null, IUpdateExecutor? executor = null)
    {
        ArgumentNullException.ThrowIfNull(checker);
        return CreateCore(checker, false, (options ?? new UpdateOptions()).Snapshot(), fileProvider, fileVerifier, executor);
    }

    /// <summary>
    /// 组合已有协作者与缺省组件，并为便捷入口建立明确的资源归属。
    /// </summary>
    /// <param name="checker">已经选定的检查器。</param>
    /// <param name="ownsChecker">检查器是否由便捷入口创建；为 true 时随管理器释放。</param>
    /// <param name="options">应用更新参数，内部复制后使用。</param>
    /// <param name="fileProvider">调用方提供的文件获取器；为空时创建默认下载器。</param>
    /// <param name="fileVerifier">调用方提供的验证器；为空时使用 SHA-256 验证。</param>
    /// <param name="executor">调用方提供的执行器；为空时创建默认目录执行器。</param>
    /// <returns>已组合但尚未检查、下载或准备更新的管理器。</returns>
    private static UpdateManager CreateCore(IUpdateChecker checker, bool ownsChecker, UpdateOptions options,
        IUpdateFileProvider? fileProvider, IUpdateFileVerifier? fileVerifier, IUpdateExecutor? executor)
    {
        // 便捷入口只登记自己创建的资源。调用方传入的组件可能被其他管理器共用，
        // 不能在构造失败或 Dispose 时一起释放；DI 则由容器管理各组件的生命周期。
        var owned = new List<IDisposable>();
        if (ownsChecker) owned.Add((IDisposable)checker);
        try
        {
            if (fileProvider is null)
            {
                var downloader = new UpdateFileDownloader(directory: options.DownloadDirectory, maxBytes: options.MaxDownloadBytes,
                    maxCacheBytes: options.MaxCacheBytes, cacheRetention: options.CacheRetention);
                owned.Add(downloader);
                fileProvider = downloader;
            }
            return new UpdateManager(checker, fileProvider, fileVerifier ?? new Sha256Verifier(),
                executor ?? new DirectoryUpdateExecutor(options), options) { _ownedResources = owned.ToArray() };
        }
        catch
        {
            foreach (var resource in owned) resource.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public string CurrentVersion => _options.CurrentVersion ?? ReadApplicationVersion();

    /// <inheritdoc />
    public Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        // 候选选择完全交给检查器，管理器不再比较版本，
        // 以免覆盖自定义检查器的渠道、灰度或降级策略。
        return _checker.CheckAsync(CurrentVersion, cancellationToken);
    }

    /// <inheritdoc />
    public Task<UpdateHistory?> GetHistoryAsync(int offset = 0, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();
        return _checker.GetHistoryAsync(offset, cancellationToken);
    }

    /// <inheritdoc />
    public Task<DownloadCacheInfo?> GetDownloadCacheInfoAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return _fileProvider.GetDownloadCacheInfoAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<DownloadCacheClearResult?> ClearDownloadCacheAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return _fileProvider.ClearDownloadCacheAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IUpdateHandoff> DownloadAndPrepareAsync(UpdateCandidate candidate,
        IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ObjectDisposedException.ThrowIf(_disposed, this);
        IUpdateHandoff? handoff = null;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = await _fileProvider.GetFileAsync(candidate, progress, cancellationToken).ConfigureAwait(false);
                UpdateFile? stable = null;
                try
                {
                    stable = await file.StableAsync(cancellationToken).ConfigureAwait(false);
                    VerifiedUpdateFile verified;
                    try { verified = await _fileVerifier.VerifyAsync(candidate, stable, progress, cancellationToken).ConfigureAwait(false); }
                    catch (UpdateFileIntegrityException)
                    {
                        // 只重取已损坏的旧缓存；新下载损坏、取消和准备失败不进入此分支。
                        var discarded = file.DiscardInvalidCache();
                        if (attempt != 0 || !file.WasCached || !discarded) throw;
                        continue;
                    }
                    if (!ReferenceEquals(verified.File, stable))
                        throw new InvalidDataException("The verifier must return the file it verified.");
                    handoff = await _executor.PrepareAsync(verified, progress, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (!ReferenceEquals(stable, file)) stable?.ReleaseAfterPreparation();
                    file.ReleaseAfterPreparation();
                }
                cancellationToken.ThrowIfCancellationRequested();
                return handoff;
            }
        }
        catch when (handoff is not null)
        {
            // 归档收尾期间仍可取消。成功返回前，交接对象由管理器负责放弃。
            try { await handoff.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { UpdateFile.ReportCleanupFailure("unreturned handoff", error); }
            throw;
        }
    }

    /// <summary>
    /// 释放 Create 内部创建的组件；不释放借用组件、容器服务或交接对象。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var resource in _ownedResources) resource.Dispose();
    }

    /// <summary>
    /// 优先读取入口程序集的发布版本，缺失时使用程序集版本；无法确定时要求显式配置。
    /// </summary>
    /// <returns>消费应用的版本字符串，不是 Vernext 组件版本。</returns>
    private static string ReadApplicationVersion()
    {
        var assembly = Assembly.GetEntryAssembly();
        var version = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly?.GetName().Version?.ToString();
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException("Specify CurrentVersion when the application has no release version.");
        return version;
    }
}
