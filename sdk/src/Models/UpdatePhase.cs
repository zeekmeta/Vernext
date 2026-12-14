namespace Vernext;

/// <summary>
/// 标识更新结果所属的执行阶段。
/// </summary>
public enum UpdatePhase
{
    /// <summary>
    /// 未记录执行阶段。
    /// </summary>
    None,

    /// <summary>
    /// 正在准备更新文件或执行器。
    /// </summary>
    Preparing,

    /// <summary>
    /// 正在等待进程退出并释放目标。
    /// </summary>
    WaitingForExit,

    /// <summary>
    /// 正在修改更新目标。
    /// </summary>
    Applying,

    /// <summary>
    /// 正在恢复旧目标。
    /// </summary>
    Restoring,

    /// <summary>
    /// 执行器已完成应用更新。
    /// </summary>
    Completed
}
