using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Vernext.Directory.Internal;

/// <summary>
/// 校验并读写 helper 本地计划和事务记录，使用静态 JSON 元数据及明确的资源上限。
/// </summary>
internal static class HelperProtocol
{
    /// <summary>
    /// 普通计划、确认和结果 JSON 的最大字节数。
    /// </summary>
    internal const int MaxJsonBytes = 64 * 1024;
    /// <summary>
    /// 包含大量文件条目的恢复清单允许的最大字节数。
    /// </summary>
    internal const int MaxRecordBytes = 64 * 1024 * 1024;
    /// <summary>
    /// 归档允许声明的最大文件条目数，同时作为解压与指纹遍历的限制基准。
    /// </summary>
    internal const int MaxEntries = 100_000;

    /// <summary>
    /// 在文件或协议输入不满足条件时抛出数据异常，阻止继续执行事务。
    /// </summary>
    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    /// <summary>
    /// 读取有限长度的常规 JSON 文件，拒绝空文件以及读取期间增长的记录。
    /// </summary>
    internal static byte[] ReadBytes(string path, int limit = MaxJsonBytes)
    {
        InstallPaths.RegularFile(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Require(input.Length > 0 && input.Length <= limit, "Local JSON is empty or too large.");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        Require(input.ReadByte() == -1, "Local JSON grew during reading.");
        return bytes;
    }

    /// <summary>
    /// 使用调用方指定的静态类型元数据反序列化本地记录，并限制读取量。
    /// </summary>
    internal static T Read<T>(string path, JsonTypeInfo<T> type, int limit = MaxJsonBytes)
        => JsonSerializer.Deserialize(ReadBytes(path, limit), type) ?? throw new InvalidDataException("Empty JSON value.");

    /// <summary>
    /// 使用与 Rust 一致的紧凑 JSON 和默认字符转义，不附加换行，预检与落盘共用此编码。
    /// </summary>
    internal static byte[] JsonBytes<T>(T value, JsonTypeInfo<T> type) => JsonSerializer.SerializeToUtf8Bytes(value, type);

    /// <summary>
    /// 将完整 JSON 写入临时文件并刷盘，再替换目标记录并同步父目录。
    /// </summary>
    /// <remarks>替换前失败保留旧记录；临时文件不代表新的事务阶段已经提交。</remarks>
    internal static void Write<T>(string path, T value, JsonTypeInfo<T> type, int limit = MaxJsonBytes)
        => WriteBytes(path, JsonBytes(value, type), limit);

    /// <summary>
    /// 确认最终编码未超出对应记录上限，再创建临时文件。
    /// </summary>
    internal static void WriteBytes(string path, byte[] bytes, int limit = MaxJsonBytes)
    {
        Require(bytes.Length <= limit, "Transaction record is too large.");
        DirectoryFiles.RejectLink(path);
        var temporary = path + ".tmp";
        DirectoryFiles.RejectLink(temporary);
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            output.Write(bytes);
            output.Flush(flushToDisk: true);
        }
        HelperPlatform.ReplaceFile(temporary, path);
        HelperPlatform.SyncDirectory(Path.GetDirectoryName(path)!);
    }

    /// <summary>
    /// 验证绝对计划路径及协议内容，同时计算原始字节摘要以绑定准备和应用结果。
    /// </summary>
    internal static (DirectoryPlan Plan, string Hash) ReadPlan(string path)
    {
        Require(Path.IsPathFullyQualified(path), "Plan path must be absolute.");
        var bytes = ReadBytes(path);
        var plan = JsonSerializer.Deserialize(bytes, HelperJsonContext.Default.DirectoryPlan)
            ?? throw new InvalidDataException("Invalid apply plan.");
        Validate(plan);
        return (plan, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    /// <summary>
    /// 校验计划版本、操作标识、进程身份、归档边界及本地路径策略。
    /// </summary>
    internal static void Validate(DirectoryPlan plan)
    {
        Require(plan.SchemaVersion == DirectoryProtocol.SchemaVersion, "Unsupported plan schemaVersion.");
        Require(plan.OperationId is { Length: 32 } && plan.OperationId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'),
            "operationId must contain 32 lowercase hexadecimal characters.");
        Require(Path.IsPathFullyQualified(plan.InstallDirectory), "Install directory must be absolute.");
        Require(!string.IsNullOrWhiteSpace(plan.TargetVersion), "Target version is required.");
        Require(plan.WaitTimeoutSeconds is >= 1 and <= 300, "Parent wait must be between 1 and 300 seconds.");
        if (plan.ParentProcess is { } parent)
            Require(parent.Pid is > 0 and <= int.MaxValue && parent.StartToken > 0, "Invalid parent process identity.");
        if (plan.Restart is { } restart)
        {
            InstallPaths.InstallRelative(restart.EntryPoint);
            Require(restart.Arguments is not null && restart.Arguments.All(a => a is not null && !a.Contains('\0')),
                "Invalid restart arguments.");
        }
        Require(plan.PreservePaths is not null, "Missing preserve paths.");
        foreach (var path in plan.PreservePaths!) InstallPaths.InstallRelative(path);
        Require(!OperatingSystem.IsMacOS() || plan.PreservePaths.Length == 0, "Preserve paths cannot be used inside a macOS app bundle.");
        var package = plan.Package ?? throw new InvalidDataException("Missing package.");
        Require(Path.IsPathFullyQualified(package.Path), "Package path must be absolute.");
        Require(package.Size > 0 && package.MaxExpandedBytes > 0, "Invalid package size or expanded size limit.");
        Require(package.MaxEntries is >= 1 and <= MaxEntries, "Invalid archive entry limit.");
        Require(package.Format is "zip" or "tar.gz", "Unsupported archive format.");
        Require(IsHash(package.Sha256), "Invalid package SHA256.");
    }

    /// <summary>
    /// 判断值是否为完整的 64 字符 SHA-256 十六进制文本。
    /// </summary>
    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}

/// <summary>
/// 记录准备时的计划摘要、暂存目录身份与树指纹，供应用阶段复核。
/// </summary>
/// <param name="PlanSha256">准备时原始计划字节的摘要。</param>
/// <param name="DirectoryId">暂存目录的文件系统身份。</param>
/// <param name="Fingerprint">准备完成时暂存树的内容与元数据指纹。</param>
internal sealed record Prepared(string PlanSha256, string DirectoryId, string Fingerprint);
/// <summary>
/// 表示 helper 已接受指定操作，SDK 可据此协调父应用正常退出。
/// </summary>
/// <param name="OperationId">helper 已接受并开始处理的操作标识。</param>
internal sealed record Started(string OperationId);
/// <summary>
/// 记录当前安装事务及新旧目录身份，作为中断恢复的持久依据。
/// </summary>
/// <param name="SchemaVersion">当前事务记录协议版本。</param>
/// <param name="PlanSha256">原计划字节摘要。</param>
/// <param name="Phase">最近持久化的安装阶段。</param>
/// <param name="OldDirectoryId">旧安装目录的文件系统身份。</param>
/// <param name="NewDirectoryId">已知的新目录身份；尚不可用时为空。</param>
/// <param name="Files">是否已保存普通目录的文件变更清单并进入可恢复文件操作阶段。</param>
/// <param name="Plan">脱离原应用进程后恢复所需的计划快照。</param>
/// <param name="RollbackInstallation">仅在回滚终态记录实际结果 unchanged 或 restored，与阶段一起原子替换。</param>
internal sealed record Journal(int SchemaVersion, string PlanSha256, TransactionPhase Phase, string OldDirectoryId,
    string? NewDirectoryId, bool Files, DirectoryPlan Plan,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RollbackInstallation = null);
/// <summary>
/// 记录一个条目的旧/新身份及目录权限，支持识别移动进度和重复恢复。
/// </summary>
/// <param name="Path">相对安装根的条目路径。</param>
/// <param name="OldId">原条目身份；null 表示本次新增。</param>
/// <param name="NewId">暂存条目身份。</param>
/// <param name="OldDirectoryMode">旧目录的 Unix 权限；非目录或非 Unix 情况为空。</param>
/// <param name="NewDirectoryMode">新目录的 Unix 权限；非目录或非 Unix 情况为空。</param>
internal sealed record FileChange(string Path, string? OldId, string NewId,
    int? OldDirectoryMode = null, int? NewDirectoryMode = null);

/// <summary>
/// 已持久化的事务阶段；崩溃恢复同时核对文件身份，不单凭枚举推测磁盘状态。
/// </summary>
[JsonConverter(typeof(TransactionPhaseJsonConverter))]
internal enum TransactionPhase
{
    /// <summary>
    /// 准备信息已记录；普通目录的逐文件变更在正式提交前也停留于此阶段。
    /// </summary>
    Prepared,
    /// <summary>
    /// macOS 旧 bundle 已移入备份，新 bundle 尚未确认激活。
    /// </summary>
    OldMoved,
    /// <summary>
    /// macOS 暂存 bundle 已移到安装位置，等待最终身份复核与提交。
    /// </summary>
    NewActivated,
    /// <summary>
    /// 新版安装已提交，后续只收尾清理并按计划处理重启。
    /// </summary>
    Committed,
    /// <summary>
    /// 已确认原安装未变或已还原，实际结果与阶段一同持久化，后续只清理事务材料。
    /// </summary>
    RolledBack
}

/// <summary>
/// 只接受协议中完整且大小写一致的阶段名，避免组合枚举名被按位合并成另一终态。
/// </summary>
internal sealed class TransactionPhaseJsonConverter : JsonConverter<TransactionPhase>
{
    /// <inheritdoc />
    public override TransactionPhase Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.GetString() switch
        {
            "prepared" => TransactionPhase.Prepared,
            "oldMoved" => TransactionPhase.OldMoved,
            "newActivated" => TransactionPhase.NewActivated,
            "committed" => TransactionPhase.Committed,
            "rolledBack" => TransactionPhase.RolledBack,
            _ => throw new JsonException("Unknown transaction phase.")
        };

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, TransactionPhase value, JsonSerializerOptions options)
        => writer.WriteStringValue(value switch
        {
            TransactionPhase.Prepared => "prepared",
            TransactionPhase.OldMoved => "oldMoved",
            TransactionPhase.NewActivated => "newActivated",
            TransactionPhase.Committed => "committed",
            TransactionPhase.RolledBack => "rolledBack",
            _ => throw new JsonException("Unknown transaction phase.")
        });
}

/// <summary>
/// 为 helper 的输入、事务和结果提供严格的 AOT JSON 元数据，拒绝未知字段和缺失必需值。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DirectoryPlan))]
[JsonSerializable(typeof(DirectoryOutcome))]
[JsonSerializable(typeof(DirectoryParent))]
[JsonSerializable(typeof(Prepared))]
[JsonSerializable(typeof(Started))]
[JsonSerializable(typeof(Journal))]
[JsonSerializable(typeof(FileTransaction))]
internal partial class HelperJsonContext : JsonSerializerContext;
