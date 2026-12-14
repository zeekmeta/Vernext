namespace Vernext;

/// <summary>
/// 区分更新交接、执行及恢复的结果。
/// </summary>
public enum UpdateResultStatus
{
    /// <summary>
    /// 外部执行器已接受交接，最终安装结果仍由其负责。
    /// </summary>
    Started,

    /// <summary>
    /// 所选执行器已完成更新。
    /// </summary>
    Completed,

    /// <summary>
    /// 目标正被其他更新或参与协调的进程占用。
    /// </summary>
    Busy,

    /// <summary>
    /// 执行器确认无需修改目标。
    /// </summary>
    Unchanged,

    /// <summary>
    /// 交接在不可逆步骤之前已被取消。
    /// </summary>
    Cancelled,

    /// <summary>
    /// 所选执行器不支持当前输入或环境。
    /// </summary>
    Unsupported,

    /// <summary>
    /// 更新失败，未确认旧目标已恢复。
    /// </summary>
    Failed,

    /// <summary>
    /// 更新失败后已恢复旧目标。
    /// </summary>
    Restored,

    /// <summary>
    /// 执行器无法确认或完成恢复，需要进一步处理。
    /// </summary>
    NeedsRecovery
}
