namespace Vernext;

/// <summary>
/// 当前更新来源的一页发布说明；仅用于浏览，不产生安装授权。
/// </summary>
public sealed record UpdateHistory
{
    /// <summary>
    /// 按版本倒序排列的发布信息。
    /// </summary>
    public required UpdateHistoryItem[] Items { get; init; }
    /// <summary>
    /// 下一页偏移；空表示已读完。
    /// </summary>
    public int? NextOffset { get; init; }
}

/// <summary>
/// 历史发布的展示信息，不携带可执行命令或安装材料。
/// </summary>
/// <param name="Version">发布版本。</param>
/// <param name="PublishedAt">来源提供的发布时间；未知时为空。</param>
/// <param name="Notes">Markdown 说明。</param>
/// <param name="PackageSize">来源提供的归档字节数；未知时为空。</param>
public sealed record UpdateHistoryItem(string Version, DateTimeOffset? PublishedAt = null, string? Notes = null, long? PackageSize = null);
