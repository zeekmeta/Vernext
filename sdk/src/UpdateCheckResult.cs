namespace Vernext;

/// <summary>
/// 一次成功检查的完整结果；最新发布与可安装候选分开，保留当前版及本机较新时的发布说明。
/// </summary>
public sealed record UpdateCheckResult
{
    /// <summary>
    /// 创建由检查器决定的结果，管理器不再次比较或筛选版本。
    /// </summary>
    /// <param name="status">来源策略给出的版本关系。</param>
    /// <param name="latest">渠道最新发布；仅未发布时为空。</param>
    /// <param name="minimumSupportedVersion">当前已验证的最低支持版本。</param>
    /// <param name="isRequired">检查器确认本机版本低于支持要求；可以没有合规下载目标。</param>
    /// <param name="latestIsSupported">最新发布是否满足支持要求。</param>
    public UpdateCheckResult(UpdateCheckStatus status, UpdateCandidate? latest = null,
        string? minimumSupportedVersion = null, bool isRequired = false, bool latestIsSupported = true)
    {
        if (!Enum.IsDefined(status) || (status == UpdateCheckStatus.NoRelease) != (latest is null))
            throw new ArgumentException("The check status and latest release must agree.", nameof(latest));
        Status = status;
        Latest = latest;
        MinimumSupportedVersion = minimumSupportedVersion;
        IsRequired = isRequired;
        LatestIsSupported = latestIsSupported;
    }

    /// <summary>
    /// 来源决定的版本关系；不允许把网络或验证失败转换为成功结果。
    /// </summary>
    public UpdateCheckStatus Status { get; }

    /// <summary>
    /// 已验证的渠道最新发布，可能等于或早于本机版本。
    /// </summary>
    public UpdateCandidate? Latest { get; }

    /// <summary>
    /// 来源声明的最低支持版本，与归档是否可用独立。
    /// </summary>
    public string? MinimumSupportedVersion { get; }

    /// <summary>
    /// 本机必须升级；失败不产生可解除该要求的新成功结果。
    /// </summary>
    public bool IsRequired { get; }

    /// <summary>
    /// 最新发布满足当前支持要求；不合规发布可展示但不能用于安装。
    /// </summary>
    public bool LatestIsSupported { get; }

    /// <summary>
    /// 本次允许安装的候选；当前版和本机较新时为空，防止渠道切换隐式降级。
    /// </summary>
    public UpdateCandidate? Update => Status == UpdateCheckStatus.UpdateAvailable && LatestIsSupported ? Latest : null;
}

/// <summary>
/// 成功检查后的版本关系；这些值不作为持久化协议。
/// </summary>
public enum UpdateCheckStatus
{
    /// <summary>
    /// 该目标没有已发布版本。
    /// </summary>
    NoRelease,
    /// <summary>
    /// 渠道最新发布与本机版本相同。
    /// </summary>
    Current,
    /// <summary>
    /// 检查器选中一个可安装的新版本。
    /// </summary>
    UpdateAvailable,
    /// <summary>
    /// 本机版本高于渠道最新发布，不自动降级。
    /// </summary>
    InstalledNewer
}
