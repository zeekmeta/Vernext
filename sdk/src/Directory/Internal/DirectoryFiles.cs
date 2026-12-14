using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Vernext.Directory.Internal;

/// <summary>
/// 在 SDK 侧读写交接文件、转换当次操作结果并清理已放弃的准备材料。
/// </summary>
internal static partial class DirectoryFiles
{
    /// <summary>
    /// 当前平台原生 helper 的固定文件名，Windows 使用 .exe 后缀。
    /// </summary>
    internal static string HelperName => OperatingSystem.IsWindows() ? "Vernext.Directory.Helper.exe" : "Vernext.Directory.Helper";
    /// <summary>
    /// 目标路径比较规则；Windows 忽略大小写，Unix 使用序号比较。
    /// </summary>
    internal static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// 在写入大文件前持有操作租约，标记写完后，其他进程才能认领已经退出的创建者的文件。
    /// </summary>
    internal static FileStream Own(string directory)
    {
        var owner = DirectoryNative.Lock(Path.Combine(directory, "owner.lock"), exclusive: true);
        try
        {
            owner.WriteByte(1);
            owner.Flush(flushToDisk: true);
            return owner;
        }
        catch { owner.Dispose(); throw; }
    }

    /// <summary>
    /// 只认领已写完所有权标记且当前无人使用的目录。文件缺失或锁冲突由扫描方跳过。
    /// </summary>
    internal static FileStream Reclaim(string directory)
    {
        RejectLink(directory);
        var owner = DirectoryNative.Lock(Path.Combine(directory, "owner.lock"), exclusive: true, existingOnly: true);
        try
        {
            if (owner.Length != 1 || owner.ReadByte() != 1)
                throw new InvalidDataException("Unrecognized update directory owner.");
            return owner;
        }
        catch { owner.Dispose(); throw; }
    }

    /// <summary>
    /// 读取有大小上限的本地 JSON，使用显式元数据并允许 helper 原子替换记录。
    /// </summary>
    internal static T ReadJson<T>(string path, JsonTypeInfo<T> type)
    {
        RejectLink(path);
        // helper 原子替换 JSON；Windows 读取句柄须允许删除共享，避免阻挡重命名。
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > 64 * 1024)
            throw new InvalidDataException("Local update JSON is empty or too large.");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return JsonSerializer.Deserialize(bytes, type) ?? throw new InvalidDataException("Local update JSON is empty.");
    }

    /// <summary>
    /// 创建新的安装计划文件并刷盘，拒绝覆盖已有计划或写入超限记录。
    /// </summary>
    internal static void WritePlan(string path, DirectoryPlan plan)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(plan, DirectoryJsonContext.Default.DirectoryPlan);
        if (bytes.Length > 64 * 1024) throw new InvalidDataException("Update plan is too large.");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    /// <summary>
    /// 校验单次事务结果，将 helper 的安装状态转换为当次操作结果。
    /// </summary>
    internal static UpdateResult ReadResult(string work)
        => ReadResult(work, ReadJson(Path.Combine(work, "result.json"), DirectoryJsonContext.Default.DirectoryOutcome));

    /// <summary>
    /// 验证同一次读取的终态记录，用于返回结果或判定清理范围。
    /// </summary>
    internal static UpdateResult ReadResult(string work, DirectoryOutcome outcome)
    {
        if (outcome.SchemaVersion != DirectoryProtocol.SchemaVersion || outcome.OperationId != Path.GetFileName(work))
            throw new InvalidDataException("Update result does not belong to this operation.");
        var status = outcome.Installation switch
        {
            "installed" => UpdateResultStatus.Completed,
            "busy" => UpdateResultStatus.Busy,
            "unchanged" => outcome.Error is null ? UpdateResultStatus.Unchanged : UpdateResultStatus.Failed,
            "restored" => UpdateResultStatus.Restored,
            "recoveryRequired" => UpdateResultStatus.NeedsRecovery,
            _ => throw new InvalidDataException("Unknown installation result.")
        };
        var phase = status is UpdateResultStatus.Restored or UpdateResultStatus.NeedsRecovery ? UpdatePhase.Restoring :
            status == UpdateResultStatus.Completed ? UpdatePhase.Completed : UpdatePhase.Applying;
        if (outcome.Restart is not ("notRequested" or "requested" or "started" or "failed"))
            throw new InvalidDataException("Unknown restart result.");
        return new UpdateResult(status, phase, outcome.Error);
    }

    /// <summary>
    /// 尝试删除本次尚未安装的准备目录；Windows 对短暂共享冲突有限重试。
    /// </summary>
    /// <remarks>调用前须确认 helper 已退出且该目录不再用于安装或恢复。清理失败及其诊断不得覆盖准备或交接结果。</remarks>
    internal static async Task DeletePreparedAsync(string work, bool operation = true)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                RejectLink(work);
                if (System.IO.Directory.Exists(work))
                {
                    if (operation)
                    {
                        // 占用的映像可能要等下次才能删除。先回收材料，最后才移除用于识别归属的锁文件。
                        foreach (var path in System.IO.Directory.EnumerateFileSystemEntries(work))
                        {
                            if (Path.GetFileName(path) is "owner.lock" or "operation.lock") continue;
                            MakeRemovable(path);
                            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                                System.IO.Directory.Delete(path, recursive: true);
                            else File.Delete(path);
                        }
                        File.Delete(Path.Combine(work, "operation.lock"));
                        File.Delete(Path.Combine(work, "owner.lock"));
                        System.IO.Directory.Delete(work);
                    }
                    else
                    {
                        MakeRemovable(work);
                        System.IO.Directory.Delete(work, recursive: true);
                    }
                }
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 与 native 目录移动一致：Windows 进程退出后映像或扫描句柄可能短暂占用文件。
                // 最多等待两秒，只重试访问/共享失败；清理错误不覆盖原始失败或取消。
                if (!OperatingSystem.IsWindows() || (error.HResult & 0xffff) is not (5 or 32 or 33) ||
                    Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(2))
                {
                    UpdateFile.ReportCleanupFailure(work, error);
                    return;
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 调整本次拥有的只读文件树权限以便删除，不沿链接修改外部内容。
    /// </summary>
    private static void MakeRemovable(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return;
        if (OperatingSystem.IsWindows()) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        else if ((attributes & FileAttributes.Directory) != 0)
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((attributes & FileAttributes.Directory) != 0)
            foreach (var child in System.IO.Directory.EnumerateFileSystemEntries(path)) MakeRemovable(child);
    }
}
