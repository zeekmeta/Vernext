namespace Vernext;

/// <summary>
/// 标识当前报告进度的操作。
/// </summary>
public enum UpdateProgressStage
{
    /// <summary>
    /// 正在下载更新文件。
    /// </summary>
    Downloading,

    /// <summary>
    /// 正在校验更新文件完整性。
    /// </summary>
    Verifying,

    /// <summary>
    /// 所选执行器正在准备更新。
    /// </summary>
    Preparing,

    /// <summary>
    /// 所选执行器正在应用更新。
    /// </summary>
    Applying
}
