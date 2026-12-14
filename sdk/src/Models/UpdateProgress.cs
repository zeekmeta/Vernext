namespace Vernext;

/// <summary>
/// 报告某个更新阶段的字节进度；进度通知不代表操作已成功完成。
/// </summary>
/// <param name="Stage">当前操作阶段。</param>
/// <param name="CompletedBytes">当前阶段已处理的字节数。</param>
/// <param name="TotalBytes">当前阶段预计处理的总字节数；未知时为空。</param>
public readonly record struct UpdateProgress(
    UpdateProgressStage Stage,
    long CompletedBytes,
    long? TotalBytes);
