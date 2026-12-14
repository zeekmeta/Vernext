using System.Text.Json.Serialization;

namespace Vernext;

/// <summary>
/// 描述一个应用、渠道和平台的当前支持要求与最新发布；无发布时仍签名支持要求。
/// </summary>
public sealed record UpdateManifest
{
    /// <summary>
    /// 获取稳定应用标识。
    /// </summary>
    public required string AppId { get; init; }

    /// <summary>
    /// 获取发布渠道。
    /// </summary>
    public required string Channel { get; init; }

    /// <summary>
    /// 获取归档的运行时标识。
    /// </summary>
    public required string Rid { get; init; }

    /// <summary>
    /// 最低支持版本；空值表示没有强制升级要求，不代表网络检查失败。
    /// </summary>
    public string? MinimumSupportedVersion { get; init; }

    /// <summary>
    /// 最新有效发布；JSON 必须包含此字段，显式 null 表示无发布，支持要求独立保留。
    /// </summary>
    [JsonRequired]
    public UpdatePublication? Latest { get; init; }
}

/// <summary>
/// 不可变发布内容；身份和当前支持要求由外层签名清单绑定。
/// </summary>
public sealed record UpdatePublication
{
    /// <summary>
    /// 获取更新版本号。
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// 获取发布时间，仅用于展示与追溯。
    /// </summary>
    public DateTimeOffset PublishedAt { get; init; }

    /// <summary>
    /// 获取 Markdown 更新说明。
    /// </summary>
    public string? Notes { get; init; }

    /// <summary>
    /// 获取本 RID 对应的完整归档。
    /// </summary>
    public required ManifestArtifact Artifact { get; init; }
}
