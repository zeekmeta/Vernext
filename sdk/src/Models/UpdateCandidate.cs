namespace Vernext;

/// <summary>
/// 描述由来源或应用选出的单个更新版本，不绑定安装方式。
/// </summary>
public sealed class UpdateCandidate
{
    /// <summary>
    /// 创建更新候选，保存版本标识、可选归档信息和发布说明。
    /// </summary>
    /// <param name="version">非空版本标识；仅去除首尾空白，具体比较规则由选择策略决定。</param>
    /// <param name="artifact">供所选下载器或验证器使用的可选归档信息。</param>
    /// <param name="releaseNotes">供应用展示的可选发布说明。</param>
    /// <param name="publishedAt">来源提供的发布时间；不从版本号或文件时间推导。</param>
    public UpdateCandidate(string version, UpdateArtifact? artifact = null, string? releaseNotes = null,
        DateTimeOffset? publishedAt = null)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new ArgumentException("A candidate version is required.", nameof(version));
        }

        Version = version.Trim();
        Artifact = artifact;
        ReleaseNotes = releaseNotes;
        PublishedAt = publishedAt;
    }

    /// <summary>
    /// 获取应用定义的版本标识。
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// 获取可选的完整归档信息；所选步骤自行约定必需字段。
    /// </summary>
    public UpdateArtifact? Artifact { get; }

    /// <summary>
    /// 获取可选发布说明；内容的展示方式由应用决定。
    /// </summary>
    public string? ReleaseNotes { get; }

    /// <summary>
    /// 发布时间，仅用于展示，不参与版本比较。
    /// </summary>
    public DateTimeOffset? PublishedAt { get; }
}
