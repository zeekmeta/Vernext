namespace Vernext;

/// <summary>
/// 保存更新配置值；行为通过检查、文件获取、验证和执行接口替换。
/// </summary>
/// <remarks>构造或注册时复制集合；不保存服务、客户端、行为委托或容器。</remarks>
public sealed record UpdateOptions
{
    /// <summary>
    /// 获取官方服务基地址，支持路径前缀；自有来源不要求配置。
    /// </summary>
    public Uri? ServiceAddress { get; init; }

    /// <summary>
    /// 获取更新来源中的应用标识，用于服务地址组合和签名清单的目标身份校验。
    /// </summary>
    /// <remarks>签名来源同时配置此标识和发布公钥。渠道默认 stable，RID 默认当前进程的运行时标识。</remarks>
    public string? ApplicationId { get; init; }

    /// <summary>
    /// 获取签名来源的应用发布公钥，格式为命名 P-256 的 PUBLIC KEY PEM。
    /// </summary>
    /// <remarks>显式清单地址配置此值时只接受签名清单；自定义检查器自行负责来源认证。</remarks>
    public string? PublicKeyPem { get; init; }

    /// <summary>
    /// 获取发布渠道，默认为 stable。
    /// </summary>
    /// <remarks>用于官方来源，或显式清单地址已配置 ApplicationId 的完整签名身份校验。</remarks>
    public string Channel { get; init; } = "stable";

    /// <summary>
    /// 获取当前版本覆盖值；为空时读取入口程序集的发布版本。
    /// </summary>
    /// <remarks>管理器通过 CurrentVersion 公开实际使用的值，显示与检查无需分别推导版本。</remarks>
    public string? CurrentVersion { get; init; }

    /// <summary>
    /// 获取 RID 覆盖值；为空时使用当前进程运行时标识。
    /// </summary>
    public string? RuntimeIdentifier { get; init; }

    /// <summary>
    /// 获取默认目录执行器的安装目标；为空时使用应用基目录，macOS 使用所在的完整 .app。
    /// </summary>
    public string? TargetDirectory { get; init; }

    /// <summary>
    /// 获取相对归档根目录的重启入口；为空时尝试使用安装目录内的当前应用可执行文件。
    /// </summary>
    /// <remarks>准备时验证并固定入口，是否重启由本次 CommitAsync 的 restart 参数决定。</remarks>
    public string? RestartEntryPoint { get; init; }

    /// <summary>
    /// 获取重启参数；默认不转交当前命令行，调用方可声明实际需要保留的参数。
    /// </summary>
    public IReadOnlyList<string> RestartArguments { get; init; } = [];

    /// <summary>
    /// 获取默认目录执行器保护的本地相对路径，支持目录，不支持通配符。
    /// </summary>
    public IReadOnlyList<string> PreservePaths { get; init; } = [];

    /// <summary>
    /// 获取安装包展开后的最大字节数，默认为 4 GiB。
    /// </summary>
    public long MaxExpandedBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// 获取安装包最多允许的条目数，包括文件、目录及支持的链接，默认为 100,000。
    /// </summary>
    public int MaxArchiveEntries { get; init; } = 100_000;

    /// <summary>
    /// 获取 helper 等待发起进程退出的时限，默认为五分钟。
    /// </summary>
    public TimeSpan ParentExitTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 获取已签名原生 helper 的路径覆盖值；默认使用随 SDK 交付的资产。
    /// </summary>
    public string? HelperPath { get; init; }

    /// <summary>
    /// 获取下载缓存目录覆盖值；为空时在当前用户缓存目录中按应用路径隔离。
    /// </summary>
    public string? DownloadDirectory { get; init; }

    /// <summary>
    /// 获取下载字节上限，默认为 4 GiB。
    /// </summary>
    public long MaxDownloadBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// 获取闲置下载缓存的总量预算，默认为 4 GiB；零表示释放使用权后不保留，不限制合法更新的大小。
    /// </summary>
    public long MaxCacheBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// 获取缓存未使用时的保留期限，默认七天；过期文件在后续下载或显式清理时回收。
    /// </summary>
    public TimeSpan CacheRetention { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// 复制配置及可变集合，使创建或注册后的行为不受外部集合修改影响。
    /// </summary>
    internal UpdateOptions Snapshot() => this with
    {
        RestartArguments = RestartArguments.ToArray(),
        PreservePaths = PreservePaths.ToArray()
    };
}
