namespace Vernext;

/// <summary>
/// 描述执行器当前能够确认的更新结果。
/// </summary>
/// <param name="Status">交接、执行或恢复的结果分类。</param>
/// <param name="Phase">结果所属的执行阶段。</param>
/// <param name="Diagnostic">可选开发者诊断；不是稳定协议或可直接展示的本地化文案。</param>
public sealed record UpdateResult(
    UpdateResultStatus Status,
    UpdatePhase Phase,
    string? Diagnostic = null);
