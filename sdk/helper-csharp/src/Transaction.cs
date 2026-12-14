using static Vernext.Directory.Internal.HelperProtocol;
using IO = System.IO.Directory;

namespace Vernext.Directory.Internal;

/// <summary>
/// C# helper 的事务入口，协调准备、父进程退出、文件替换、恢复和重启。
/// </summary>
/// <remarks>
/// 与 Rust helper 承担相同交付职责，应用只通过 SDK 交接计划，不选择实现语言。
/// current.json 指向未完成事务，files.json 保存普通目录变更，result.json 记录诊断结果。
/// 这些文件参与恢复，清理必须遵循提交顺序；恢复使用事务保留的匹配 helper。
/// </remarks>
internal static class Transaction
{
    /// <summary>
    /// 复验并解压本地归档，记录暂存目录身份和指纹；此阶段不修改安装目录。
    /// </summary>
    internal static void Prepare(string planPath)
    {
        var (plan, hash) = ReadPlan(planPath);
        var paths = new InstallPaths(plan.InstallDirectory);
        var operation = paths.CheckedOperation(plan);
        using var lease = operation.Lock();
        CheckPlanPath(planPath, operation);
        Require(!InstallPaths.Exists(operation.Staging) && !InstallPaths.Exists(operation.Backup), "Unowned staging or backup directory already exists.");
        var input = DirectoryFiles.Canonical(plan.Package.Path);
        Require(!InstallPaths.Contains(DirectoryFiles.Canonical(paths.Install), input) || InstallPaths.Comparer.Equals(input, operation.File("payload")),
            "The package must stay outside the install directory.");
        operation.Log("Verifying and extracting package");
        try
        {
            ArchivePackage.Extract(plan.Package, operation.Staging);
            InstallPaths.VerifyStaged(operation.Staging, plan.Restart?.EntryPoint);
            // 新旧目录均已存在，按包含实际回滚结果的最大记录预检。
            var stagedId = InstallPaths.DirectoryId(operation.Staging);
            CheckJournalBudget(new Journal(DirectoryProtocol.SchemaVersion, hash, TransactionPhase.Prepared,
                InstallPaths.DirectoryId(paths.Install), stagedId, false, plan));
            Write(operation.File("prepared.json"), new Prepared(hash, stagedId,
                FileTransaction.Fingerprint(operation.Staging)), HelperJsonContext.Default.Prepared);
        }
        catch (Exception error)
        {
            operation.Log($"Preparation failed: {error.Message}");
            try { InstallPaths.RemoveTree(operation.Staging); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            { operation.Log($"Preparation cleanup failed: {cleanup.Message}"); }
            throw;
        }
    }

    /// <summary>
    /// 确认接管计划，等待父进程退出并取得安装锁后替换文件，成功后按本次选择重启。
    /// </summary>
    /// <remarks>安装、清理和重启分别记录；自动重启只发生于新版已安装，恢复旧版不会自动重启。</remarks>
    /// <param name="planPath">准备阶段已绑定哈希的计划路径，提交时保持不变。</param>
    /// <param name="restart">是否允许使用计划内的重启入口；false 只抑制重启。</param>
    internal static DirectoryOutcome Apply(string planPath, bool restart)
    {
        var (plan, hash) = ReadPlan(planPath);
        var paths = new InstallPaths(plan.InstallDirectory);
        var operation = paths.CheckedOperation(plan);
        CheckPlanPath(planPath, operation);
        // 操作锁保护最终重启结果；安装锁在重启前释放，允许新版取得运行租约。
        using var operationLease = operation.Lock();
        // 新版可能已经持有运行租约，不能用 busy 覆盖已完成计划的结果。
        var pending = ReadJournal(paths);
        if (pending is not null)
            Require(pending.PlanSha256 == hash &&
                JsonBytes(pending.Plan, HelperJsonContext.Default.DirectoryPlan).AsSpan()
                    .SequenceEqual(JsonBytes(plan, HelperJsonContext.Default.DirectoryPlan)),
                "An unfinished installation exists. Recover it before applying another plan.");
        var previous = ReadOutcome(operation, plan, hash, pending);
        if (previous is { Installation: "recoveryRequired" }) return previous;
        if (pending is not null) return RecoverPending(paths, pending, previous, applying: true);
        if (previous is { Installation: not "busy" }) return previous;
        // 这只是接管确认，SDK 收到后才能退出父进程；不能解释为文件已经替换成功。
        Write(operation.File("started.json"), new Started(plan.OperationId), HelperJsonContext.Default.Started);
        operation.Log("Waiting for parent process");
        FileStream installLease;
        try
        {
            HelperPlatform.WaitForParent(plan.ParentProcess, plan.WaitTimeoutSeconds);
            installLease = paths.Lock(exclusive: true);
        }
        catch (Exception error)
        {
            if (ReadJournal(paths)?.Plan.OperationId == plan.OperationId) throw;
            var failed = Outcome(plan, hash, error is DirectoryLockBusyException ? "busy" : "unchanged") with { Error = error.Message };
            return SaveResult(operation, failed);
        }
        DirectoryOutcome outcome;
        bool shouldRestart;
        using (installLease)
        {
            // 等待父进程期间，其他计划可能已进入替换阶段。
            Require(ReadJournal(paths) is null, "An unfinished installation exists. Recover it before applying another plan.");
            var journal = new Journal(DirectoryProtocol.SchemaVersion, hash, TransactionPhase.Prepared, InstallPaths.DirectoryId(paths.Install), null, false, plan);
            try
            {
                journal = Install(paths, operation, journal);
                outcome = Outcome(plan, hash, "installed");
            }
            catch (Exception error)
            {
                operation.Log($"Install failed: {error.Message}");
                var saved = ReadJournal(paths);
                if (saved is null) outcome = Outcome(plan, hash, "unchanged") with { Error = error.Message };
                else
                {
                    journal = saved;
                    try
                    {
                        var installation = RecoverFiles(paths, saved);
                        outcome = Outcome(plan, hash, installation);
                        outcome = installation == "installed"
                            ? outcome with { Warnings = [$"Installation completed during recovery: {error.Message}"] }
                            : outcome with { Error = error.Message };
                    }
                    catch (Exception recovery)
                    {
                        outcome = Outcome(plan, hash, "recoveryRequired") with { Error = $"{error.Message}. Recovery failed: {recovery.Message}" };
                    }
                }
            }
            shouldRestart = restart && outcome.Installation == "installed" && plan.Restart is not null;
            if (shouldRestart) outcome = outcome with { Restart = "requested" };
            outcome = Finish(paths, journal, outcome);
        }
        if (shouldRestart)
        {
            try
            {
                var entry = plan.Restart!;
                HelperPlatform.Restart(paths.Install, InstallPaths.VerifyEntry(paths.Install, entry.EntryPoint), entry.Arguments);
                outcome = outcome with { Restart = "started" };
            }
            catch (Exception error)
            {
                outcome = outcome with { Restart = "failed", Error = $"Installation succeeded, but restart failed: {error.Message}" };
            }
            // 重启请求已经执行。保存失败只记录诊断，不重复启动或回滚已提交的安装。
            try { outcome = SaveResult(operation, outcome); }
            catch (Exception error)
            {
                operation.Log($"Cannot save final restart result ({outcome.Restart}) to result.json: {error.Message}");
                throw;
            }
        }
        operation.Log($"Completed: {outcome.Installation}, restart {outcome.Restart}");
        return outcome;
    }

    /// <summary>
    /// 只收尾目标目录的现有事务；没有 journal 时返回空，不重复发起安装或重启。
    /// </summary>
    internal static DirectoryOutcome? Recover(string install)
    {
        var paths = new InstallPaths(install);
        if (!InstallPaths.Exists(paths.State)) return null;
        var journal = ReadJournal(paths);
        if (journal is null) return null;
        var operation = paths.CheckedOperation(journal.Plan);
        using var operationLease = operation.Lock();
        var previous = ReadOutcome(operation, journal.Plan, journal.PlanSha256, journal);
        return RecoverPending(paths, journal, previous, applying: false);
    }

    /// <summary>
    /// 在安装锁内复核准备材料，并在第一次修改目标前持久化恢复依据。
    /// </summary>
    private static Journal Install(InstallPaths paths, OperationPaths operation, Journal journal)
    {
        Require(InstallPaths.DirectoryId(paths.Install) == journal.OldDirectoryId, "Installed directory changed.");
        Require(!InstallPaths.Exists(operation.Backup), "Unowned backup directory already exists.");
        var prepared = Read(operation.File("prepared.json"), HelperJsonContext.Default.Prepared);
        Require(prepared.PlanSha256 == journal.PlanSha256, "Prepared plan changed.");
        Require(InstallPaths.DirectoryId(operation.Staging) == prepared.DirectoryId, "Prepared directory changed.");
        journal = journal with { NewDirectoryId = prepared.DirectoryId };
        // 两份计划可以先后准备。等待提交期间，另一份计划可能换入身份长度不同的 bundle。
        CheckJournalBudget(journal);
        journal = SavePhase(paths, journal, TransactionPhase.Prepared);
        Require(FileTransaction.Fingerprint(operation.Staging) == prepared.Fingerprint, "Prepared files changed.");
        InstallPaths.VerifyStaged(operation.Staging, journal.Plan.Restart?.EntryPoint);
        if (!OperatingSystem.IsMacOS())
        {
            IO.CreateDirectory(operation.Backup);
            var files = FileTransaction.Plan(paths.Install, operation.Staging, operation.Backup, journal.Plan.PreservePaths);
            // 先保存完整清单并让 journal 引用它，再移动文件；逐文件进度通过文件身份恢复。
            Write(operation.File("files.json"), files, HelperJsonContext.Default.FileTransaction, MaxRecordBytes);
            journal = SavePhase(paths, journal with { Files = true }, TransactionPhase.Prepared);
            files.Apply(paths.Install, operation.Staging, operation.Backup);
            if (journal.Plan.Restart is { } installedRestart) InstallPaths.VerifyEntry(paths.Install, installedRestart.EntryPoint);
        }
        else
        {
            // macOS 整体交换 .app；移动与 phase 写入之间可能中断，恢复还需核对目录身份。
            HelperPlatform.Move(paths.Install, operation.Backup);
            HelperPlatform.SyncDirectory(paths.Parent);
            HelperPlatform.SyncDirectory(operation.Work);
            journal = SavePhase(paths, journal, TransactionPhase.OldMoved);
            HelperPlatform.Move(operation.Staging, paths.Install);
            HelperPlatform.SyncDirectory(paths.Parent);
            HelperPlatform.SyncDirectory(operation.Work);
            journal = SavePhase(paths, journal, TransactionPhase.NewActivated);
            Require(InstallPaths.DirectoryId(paths.Install) == journal.NewDirectoryId, "Activated directory changed.");
        }
        journal = SavePhase(paths, journal, TransactionPhase.Committed);
        operation.Log("Installation committed");
        return journal;
    }

    /// <summary>
    /// 已持有操作锁。按快照选择安装锁并在锁内复核，终态仅核实身份和清理材料。
    /// </summary>
    private static DirectoryOutcome RecoverPending(InstallPaths paths, Journal journal, DirectoryOutcome? previous, bool applying)
    {
        var terminal = journal.Phase is TransactionPhase.Committed or TransactionPhase.RolledBack;
        using var lease = paths.Lock(exclusive: !terminal);
        var current = ReadJournal(paths);
        Require(current is not null && JsonBytes(current, HelperJsonContext.Default.Journal).AsSpan()
            .SequenceEqual(JsonBytes(journal, HelperJsonContext.Default.Journal)),
            "Pending transaction changed; retry recovery.");
        if (!terminal) HelperPlatform.WaitForParent(journal.Plan.ParentProcess, journal.Plan.WaitTimeoutSeconds);
        var operation = paths.CheckedOperation(journal.Plan);
        operation.Log("Recovering pending installation");
        if (previous is { Installation: "installed" or "unchanged" or "restored" })
        {
            // 终态已记录是否移动过文件。身份不符时保留原结果和现场。
            RecoverFiles(paths, journal);
            return Finish(paths, journal, previous, saved: true);
        }
        DirectoryOutcome outcome;
        try { outcome = Outcome(journal.Plan, journal.PlanSha256, RecoverFiles(paths, journal)); }
        catch (Exception error)
        { outcome = Outcome(journal.Plan, journal.PlanSha256, "recoveryRequired") with { Error = $"Recovery failed: {error.Message}" }; }
        if (applying && outcome.Installation != "installed" && outcome.Error is null)
            outcome = outcome with { Error = "The interrupted update was not installed. Prepare a new operation before retrying." };
        return Finish(paths, journal, outcome);
    }

    /// <summary>
    /// 普通目录的未提交事务逆序恢复；macOS 新目录已就位则补记提交，否则还原旧目录。
    /// </summary>
    private static string RecoverFiles(InstallPaths paths, Journal journal)
    {
        var operation = paths.CheckedOperation(journal.Plan);
        foreach (var path in new[] { paths.Install, operation.Staging, operation.Backup }) DirectoryFiles.RejectLink(path);
        // 终态只核对安装身份；共享安装锁内不能移动安装文件或重写阶段。
        if (journal.Phase is TransactionPhase.Committed or TransactionPhase.RolledBack)
        {
            var expected = OperatingSystem.IsMacOS() && journal.Phase == TransactionPhase.Committed
                ? journal.NewDirectoryId : journal.OldDirectoryId;
            Require(InstallPaths.DirectoryId(paths.Install) == expected, "Installed directory changed; retaining backups.");
            if (OperatingSystem.IsMacOS())
                Require(journal.Phase == TransactionPhase.Committed ? !InstallPaths.Exists(operation.Staging) : !InstallPaths.Exists(operation.Backup),
                    "Unexpected directory after completed bundle replacement.");
            return journal.Phase == TransactionPhase.Committed ? "installed" : journal.RollbackInstallation!;
        }
        if (!OperatingSystem.IsMacOS())
        {
            Require(InstallPaths.DirectoryId(paths.Install) == journal.OldDirectoryId, "Installed directory changed; retaining backups.");
            if (!journal.Files) return SaveRollback(paths, journal, changed: false);
            Require(InstallPaths.DirectoryId(operation.Staging) == journal.NewDirectoryId, "Staging directory changed; retaining backups.");
            var files = Read(operation.File("files.json"), HelperJsonContext.Default.FileTransaction, MaxRecordBytes);
            var changed = files.Restore(paths.Install, operation.Staging, operation.Backup);
            return SaveRollback(paths, journal, changed);
        }
        return RecoverBundle(paths, operation, journal);
    }

    /// <summary>
    /// 根据 bundle 的实际目录身份补记提交或恢复旧版，回滚结果取决于是否移回备份。
    /// </summary>
    internal static string RecoverBundle(InstallPaths paths, OperationPaths operation, Journal journal)
    {
        if (InstallPaths.Exists(paths.Install) && InstallPaths.DirectoryId(paths.Install) == journal.NewDirectoryId)
        {
            Require(!InstallPaths.Exists(operation.Staging), "Both target installation and staging exist; refusing ambiguous recovery.");
            SavePhase(paths, journal, TransactionPhase.Committed);
            return "installed";
        }
        Require(journal.Phase != TransactionPhase.Committed, "Committed installation is missing or has changed; backups were retained.");
        if (InstallPaths.Exists(paths.Install))
        {
            Require(InstallPaths.DirectoryId(paths.Install) == journal.OldDirectoryId, "Unknown installation directory; refusing recovery.");
            Require(!InstallPaths.Exists(operation.Backup), "Both old installation and backup exist; refusing ambiguous recovery.");
            return SaveRollback(paths, journal, changed: false);
        }
        Require(InstallPaths.DirectoryId(operation.Backup) == journal.OldDirectoryId, "No owned old installation is available for recovery.");
        HelperPlatform.Move(operation.Backup, paths.Install);
        HelperPlatform.SyncDirectory(paths.Parent);
        HelperPlatform.SyncDirectory(operation.Work);
        return SaveRollback(paths, journal, changed: true);
    }

    /// <summary>
    /// 将恢复事实与终态写入同一份 journal，确保结果文件写入前中断也能准确重放。
    /// </summary>
    private static string SaveRollback(InstallPaths paths, Journal journal, bool changed)
    {
        var installation = changed ? "restored" : "unchanged";
        SavePhase(paths, journal with { RollbackInstallation = installation }, TransactionPhase.RolledBack);
        return installation;
    }

    /// <summary>
    /// 清理已确认归属的暂存和备份；恢复未完成或清理失败时保留 journal 和所需材料。
    /// </summary>
    private static DirectoryOutcome Finish(InstallPaths paths, Journal journal, DirectoryOutcome outcome, bool saved = false)
    {
        var operation = paths.CheckedOperation(journal.Plan);
        var cleanupComplete = InstallPaths.Exists(paths.JournalPath) && outcome.Installation != "recoveryRequired";
        if (cleanupComplete)
        {
            try
            {
                if (InstallPaths.Exists(operation.Backup))
                {
                    if (OperatingSystem.IsMacOS())
                        Require(outcome.Installation == "installed" && InstallPaths.DirectoryId(operation.Backup) == journal.OldDirectoryId,
                            "Backup directory changed; retaining it.");
                    else if (journal.Files)
                    {
                        var files = Read(operation.File("files.json"), HelperJsonContext.Default.FileTransaction, MaxRecordBytes);
                        Require(InstallPaths.DirectoryId(operation.Backup) == files.BackupId, "Backup directory changed; retaining it.");
                    }
                    else IO.Delete(operation.Backup); // 规划失败只能删除空目录，不能清理未知内容。
                    InstallPaths.RemoveTree(operation.Backup);
                }
                if (InstallPaths.Exists(operation.Staging) && journal.NewDirectoryId is { } expected)
                    Require(InstallPaths.DirectoryId(operation.Staging) == expected, "Staging directory changed; retaining it.");
                InstallPaths.RemoveTree(operation.Staging);
            }
            catch (Exception error)
            {
                cleanupComplete = false;
                outcome = outcome with { Warnings = [.. outcome.Warnings, $"Installation cleanup is incomplete: {error.Message}"] };
                saved = false;
            }
        }
        // 保存结果失败则留下 journal，不能删除最后一份安装事实。
        if (!saved) outcome = SaveResult(operation, outcome);
        if (cleanupComplete)
        {
            try { File.Delete(paths.JournalPath); HelperPlatform.SyncDirectory(paths.State); }
            catch (Exception error)
            {
                outcome = outcome with { Warnings = [.. outcome.Warnings, $"Cannot clear the completed journal: {error.Message}"] };
                outcome = SaveResult(operation, outcome);
            }
        }
        return outcome;
    }

    /// <summary>
    /// 读取并验证属于当前安装与协议版本的 journal，不接受未知阶段或操作归属。
    /// </summary>
    private static Journal? ReadJournal(InstallPaths paths)
    {
        if (!InstallPaths.Exists(paths.JournalPath)) return null;
        var journal = Read(paths.JournalPath, HelperJsonContext.Default.Journal);
        Require(journal.SchemaVersion == DirectoryProtocol.SchemaVersion, "Unsupported journal schemaVersion; use the retained matching helper.");
        Validate(journal.Plan);
        Require(InstallPaths.Comparer.Equals(new InstallPaths(journal.Plan.InstallDirectory).State, paths.State), "Journal belongs to a different installation.");
        Require(IsHash(journal.PlanSha256), "Invalid journal plan hash.");
        Require(journal.Phase == TransactionPhase.RolledBack
            ? journal.RollbackInstallation is "unchanged" or "restored"
            : journal.RollbackInstallation is null, "Invalid rollback installation state.");
        paths.CheckedOperation(journal.Plan);
        return journal;
    }

    /// <summary>
    /// 按实际目录身份预检最大记录，回滚结果 unchanged 和文件标记 false 分别占用最多字节。
    /// </summary>
    private static void CheckJournalBudget(Journal journal)
    {
        var largest = journal with { Phase = TransactionPhase.RolledBack, RollbackInstallation = "unchanged", Files = false };
        Require(JsonBytes(largest, HelperJsonContext.Default.Journal).Length <= MaxJsonBytes,
            "Transaction record is too large.");
    }

    /// <summary>
    /// 持久化新的事务阶段并返回更新后的记录，供随后文件操作与恢复使用。
    /// </summary>
    private static Journal SavePhase(InstallPaths paths, Journal journal, TransactionPhase phase)
    {
        journal = journal with { Phase = phase };
        Write(paths.JournalPath, journal, HelperJsonContext.Default.Journal);
        return journal;
    }

    /// <summary>
    /// 要求实际读取的计划就是当前操作目录的 plan.json，避免计划与材料错配。
    /// </summary>
    private static void CheckPlanPath(string path, OperationPaths operation)
        => Require(InstallPaths.Comparer.Equals(DirectoryFiles.Canonical(path), DirectoryFiles.Canonical(operation.File("plan.json"))),
            "Plan must belong to the operation directory.");

    /// <summary>
    /// 创建绑定操作、计划摘要与目标版本的初始诊断结果，默认未请求重启。
    /// </summary>
    private static DirectoryOutcome Outcome(DirectoryPlan plan, string hash, string installation)
        => new(DirectoryProtocol.SchemaVersion, plan.OperationId, hash, plan.TargetVersion, installation, "notRequested", null, []);

    /// <summary>
    /// 按最终 JSON 字节数裁剪诊断，保留身份、状态和错误是否存在的语义。
    /// </summary>
    internal static DirectoryOutcome SaveResult(OperationPaths operation, DirectoryOutcome outcome)
    {
        while (true)
        {
            var bytes = JsonBytes(outcome, HelperJsonContext.Default.DirectoryOutcome);
            if (bytes.Length <= MaxJsonBytes)
            {
                WriteBytes(operation.File("result.json"), bytes);
                return outcome;
            }
            // JSON 转义可能放大诊断。每次缩短后重算，避免截断 UTF-16 代理对。
            var warnings = outcome.Warnings;
            if (warnings.Length > 1)
                outcome = outcome with { Warnings = warnings[..((warnings.Length + 1) / 2)] };
            else if (outcome.Error is { } error && error.Length > (warnings.FirstOrDefault()?.Length ?? 0))
                outcome = outcome with { Error = Shorten(error) };
            else if (warnings.Length == 1)
                outcome = outcome with { Warnings = warnings[0].Length > 0 ? [Shorten(warnings[0])] : [] };
            else
                throw new InvalidDataException("Result identity is too large.");
        }

        static string Shorten(string text)
        {
            var end = text.Length / 2;
            if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
            return text[..end];
        }
    }

    /// <summary>
    /// 在修改安装或清理材料之前，确认现有结果与计划、恢复阶段一致。
    /// </summary>
    private static DirectoryOutcome? ReadOutcome(OperationPaths operation, DirectoryPlan plan, string hash, Journal? journal)
    {
        var path = operation.File("result.json");
        if (!InstallPaths.Exists(path)) return null;
        var outcome = Read(path, HelperJsonContext.Default.DirectoryOutcome);
        Require(outcome.SchemaVersion == DirectoryProtocol.SchemaVersion && outcome.OperationId == plan.OperationId &&
            outcome.PlanSha256 == hash && outcome.TargetVersion == plan.TargetVersion, "Existing result does not match this operation.");
        Require(outcome.Warnings.All(w => w is not null) && (outcome.Restart == "notRequested" ||
            plan.Restart is not null && outcome.Installation == "installed" && outcome.Restart is "requested" or "started" or "failed"),
            "Invalid installation diagnostics or restart state.");
        Require(outcome.Installation switch
        {
            "installed" => journal is null or { Phase: TransactionPhase.Committed },
            "restored" or "unchanged" => journal is null || journal.RollbackInstallation == outcome.Installation,
            "busy" or "recoveryRequired" => true,
            _ => false
        }, "Existing result contradicts the transaction phase.");
        return outcome;
    }
}
