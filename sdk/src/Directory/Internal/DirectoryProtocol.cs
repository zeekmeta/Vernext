using System.Text.Json.Serialization;

namespace Vernext.Directory.Internal;

/// <summary>
/// 定义 SDK 与独立 helper 使用的私有交接协议版本。
/// </summary>
/// <remarks>字段变更须同步两种 helper 实现、协议版本和恢复规则。</remarks>
internal static class DirectoryProtocol
{
    /// <summary>
    /// 当前计划、事务及结果记录的协议版本，未知版本不由当前 helper 猜测处理。
    /// </summary>
    internal const int SchemaVersion = 2;
}

/// <summary>
/// 绑定父进程 PID 与启动标识，防止等待同 PID 的后来进程。
/// </summary>
/// <param name="Pid">待退出父进程的系统 PID。</param>
/// <param name="StartToken">平台启动标识，与 PID 一起确定原进程身份。</param>
internal sealed record DirectoryParent(uint Pid, ulong StartToken);
/// <summary>
/// 描述事务内的受控归档、内容身份、格式及解压资源限制。
/// </summary>
/// <param name="Path">本次准备使用的受控归档绝对路径；后续提交与恢复使用暂存树。</param>
/// <param name="Size">预期归档字节数。</param>
/// <param name="Sha256">预期归档 SHA-256 十六进制摘要。</param>
/// <param name="Format">归档格式，当前接受 zip 或 tar.gz。</param>
/// <param name="MaxExpandedBytes">允许展开的文件内容总字节上限。</param>
/// <param name="MaxEntries">允许读取的归档条目数量上限。</param>
internal sealed record DirectoryPackage(string Path, long Size, string Sha256, string Format, long MaxExpandedBytes, int MaxEntries);
/// <summary>
/// 描述相对安装根的重启入口及原样传递的参数，不包含 shell 命令。
/// </summary>
/// <param name="EntryPoint">相对安装根的重启入口路径。</param>
/// <param name="Arguments">逐项传递的启动参数，不经 shell 拼接。</param>
internal sealed record DirectoryRestart(string EntryPoint, string[] Arguments);
/// <summary>
/// 一次目录更新的本地授权计划，绑定目标、归档、父进程等待和本地保留策略。
/// </summary>
/// <param name="SchemaVersion">私有计划协议版本。</param>
/// <param name="OperationId">本次操作的小写 GUID 标识。</param>
/// <param name="InstallDirectory">本地授权的安装目标绝对路径。</param>
/// <param name="TargetVersion">本次安装的目标版本，供结果记录使用。</param>
/// <param name="Package">完整归档副本及校验和解压限制。</param>
/// <param name="ParentProcess">需等待退出的原进程身份；独立恢复时可为空。</param>
/// <param name="WaitTimeoutSeconds">等待父进程正常退出的上限，单位为秒。</param>
/// <param name="Restart">可选重启请求。</param>
/// <param name="PreservePaths">普通目录中保留本地内容的相对路径；macOS bundle 必须为空。</param>
internal sealed record DirectoryPlan(int SchemaVersion, string OperationId, string InstallDirectory, string TargetVersion,
    DirectoryPackage Package, DirectoryParent? ParentProcess, int WaitTimeoutSeconds, DirectoryRestart? Restart, string[] PreservePaths);
/// <summary>
/// 保存单次操作的安装、重启与清理诊断；安装状态和重启状态独立解释。
/// </summary>
/// <param name="SchemaVersion">结果协议版本。</param>
/// <param name="OperationId">产生结果的操作标识。</param>
/// <param name="PlanSha256">对应原始计划字节的摘要。</param>
/// <param name="TargetVersion">本次操作希望安装的版本。</param>
/// <param name="Installation">安装或恢复结果，不代表重启成功。</param>
/// <param name="Restart">单独记录的重启状态。</param>
/// <param name="Error">导致失败的诊断信息，无失败时可为空。</param>
/// <param name="Warnings">不改变安装终态的清理等警告。</param>
internal sealed record DirectoryOutcome(int SchemaVersion, string OperationId, string PlanSha256, string TargetVersion,
    string Installation, string Restart, string? Error, string[] Warnings);
/// <summary>
/// SDK 恢复所需的当前事务视图；helper 自身记录还包含目录与文件恢复细节。
/// </summary>
/// <param name="SchemaVersion">事务记录协议版本。</param>
/// <param name="PlanSha256">原计划字节摘要，用于匹配操作材料。</param>
/// <param name="Phase">helper 持久化的当前阶段名称。</param>
/// <param name="Plan">恢复所需的计划快照。</param>
internal sealed record DirectoryJournal(int SchemaVersion, string PlanSha256, string Phase, DirectoryPlan Plan);

/// <summary>
/// 为 SDK 使用的计划、journal 和结果提供静态 JSON 元数据。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DirectoryPlan))]
[JsonSerializable(typeof(DirectoryOutcome))]
[JsonSerializable(typeof(DirectoryJournal))]
internal partial class DirectoryJsonContext : JsonSerializerContext;
