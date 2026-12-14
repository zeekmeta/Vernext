using System.Globalization;
using Vernext.Directory.Internal;
using IO = System.IO.Directory;

namespace Vernext.HelperProbe;

/// <summary>
/// 通过实际事务记录和文件移动边界构造中断状态，验证独立 helper 恢复。
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// 持运行共享锁清理两种终态；并发 helper、未知安装身份与未完成替换仍保留材料。
    /// </summary>
    private static async Task TerminalCleanupAsync()
    {
        foreach (var phase in new[] { TransactionPhase.Committed, TransactionPhase.RolledBack, TransactionPhase.Prepared })
        {
            Installation f;
            if (OperatingSystem.IsMacOS())
            {
                f = new Installation();
                (await f.Prepare()).Success();
                f.Journal(phase);
                if (phase == TransactionPhase.Committed)
                {
                    HelperPlatform.Move(f.Paths.Install, f.Operation.Backup);
                    HelperPlatform.Move(f.Operation.Staging, f.Paths.Install);
                }
            }
            else
            {
                (f, _, _) = await InterruptedFilesAsync(phase == TransactionPhase.Committed ? int.MaxValue : 0);
                f.SaveJournal(HelperProtocol.Read(f.Paths.JournalPath, HelperJsonContext.Default.Journal) with { Phase = phase });
            }
            // 即使记录的父进程仍在运行，已完成事务也不需要等待它退出。
            var journal = HelperProtocol.Read(f.Paths.JournalPath, HelperJsonContext.Default.Journal);
            journal = journal with
            {
                Plan = journal.Plan with { ParentProcess = DirectoryNative.CurrentProcess(), WaitTimeoutSeconds = 1 },
                RollbackInstallation = phase == TransactionPhase.RolledBack ? "unchanged" : null
            };
            f.SaveJournal(journal);
            using var running = DirectoryNative.Lock(Path.Combine(f.Paths.State, "install.lock"), false);
            var original = File.ReadAllBytes(f.Paths.JournalPath);
            if (phase == TransactionPhase.Prepared)
            {
                (await f.Recover()).Fails(4);
                Check(original.SequenceEqual(File.ReadAllBytes(f.Paths.JournalPath)) && IO.Exists(f.Operation.Staging),
                    "A running application allowed unfinished recovery or lost its material.");
                continue;
            }
            using (DirectoryNative.Lock(f.Operation.File("operation.lock"), true))
            {
                (await f.Recover()).Fails(4);
                Check(original.SequenceEqual(File.ReadAllBytes(f.Paths.JournalPath)), "Active helper journal changed.");
            }
            // 只改身份记录即可模拟目标被替换，不能仅凭终态枚举授权删除备份。
            f.SaveJournal(journal with { OldDirectoryId = "unknown", NewDirectoryId = "unknown" });
            (await f.Recover()).Fails(2);
            Check(File.Exists(f.Paths.JournalPath), "Unowned target authorized terminal cleanup.");
            File.Delete(f.Operation.File("result.json"));
            f.SaveJournal(journal);
            (await f.Recover()).Success();
            Check(!File.Exists(f.Paths.JournalPath) && !IO.Exists(f.Operation.Staging) && !IO.Exists(f.Operation.Backup),
                "A running lease blocked terminal cleanup.");
            Check(f.Text("version.txt") == (phase == TransactionPhase.Committed ? "new" : "old"), "Terminal cleanup changed the installation.");
        }
    }

    /// <summary>
    /// 在移动文件前按 helper 的顺序持久化变更清单和引用它的 journal。
    /// </summary>
    private static FileTransaction RecordFilePlan(Installation f, bool committed = false)
    {
        IO.CreateDirectory(f.Operation.Backup);
        var files = FileTransaction.Plan(f.Paths.Install, f.Operation.Staging, f.Operation.Backup, f.Plan.PreservePaths);
        HelperProtocol.Write(f.Operation.File("files.json"), files, HelperJsonContext.Default.FileTransaction, HelperProtocol.MaxRecordBytes);
        f.Journal(committed ? TransactionPhase.Committed : TransactionPhase.Prepared, files: true);
        return files;
    }

    /// <summary>
    /// 使用真实文件计划器执行指定数量的移动，留下可重放的中断状态。
    /// </summary>
    /// <param name="stopAfter">实际执行的移动数，后续移动只计数。</param>
    /// <param name="committed">是否把事务标记为已提交，以验证清理而非回滚路径。</param>
    /// <returns>隔离安装、文件变更计划和完整流程所需的移动数。</returns>
    private static async Task<(Installation Install, FileTransaction Files, int Moves)> InterruptedFilesAsync(int stopAfter, bool committed = false)
    {
        var f = new Installation();
        f.Package(Installation.Entry.File("new-dir/new.txt", "added"));
        (await f.Prepare()).Success();
        var files = RecordFilePlan(f, committed);
        var moves = 0;
        for (var index = 0; index < files.Changes.Length; index++)
        {
            var change = files.Changes[index];
            if (change.OldId is not null && ++moves <= stopAfter)
                HelperPlatform.Move(Path.Combine(f.Paths.Install, change.Path), f.Operation.File("backup/" + index.ToString(CultureInfo.InvariantCulture)));
            if (++moves <= stopAfter)
                HelperPlatform.Move(Path.Combine(f.Operation.Staging, change.Path), Path.Combine(f.Paths.Install, change.Path));
        }
        return (f, files, moves);
    }

    /// <summary>
    /// 遍历每个文件移动边界，验证缺少原归档和计划时仍能重复恢复旧版。
    /// </summary>
    private static async Task FileRecoveryAsync()
    {
        var moveCount = int.MaxValue;
        for (var boundary = 0; boundary <= moveCount; boundary++)
        {
            var (f, _, moves) = await InterruptedFilesAsync(boundary);
            moveCount = moves;
            File.Delete(f.PlanPath);
            File.Delete(f.Plan.Package.Path);
            // 阻止结果临时文件写入，强制下一次恢复从终态 journal 读取实际回滚结果。
            var blocker = f.Operation.File("result.json.tmp");
            IO.CreateDirectory(blocker);
            (await f.Recover()).Fails(5);
            IO.Delete(blocker);
            Check(!File.Exists(f.Operation.File("result.json")), "Interrupted recovery unexpectedly saved a result.");
            (await f.Recover()).Success();
            Check(f.Outcome().Installation == (boundary == 0 ? "unchanged" : "restored"), "Incorrect file rollback state.");
            (await f.Recover()).Success();
            f.AssertOld();
            Check(!IO.Exists(Path.Combine(f.Paths.Install, "new-dir")) && !IO.Exists(f.Operation.Backup), "Rollback retained new files or backups.");
        }
    }

    /// <summary>
    /// 同一暂存父目录下多次移动后中断，由独立 helper 回滚；Unix 上再次收紧父目录权限。
    /// </summary>
    private static async Task StagedParentRecoveryAsync()
    {
        var f = new Installation();
        f.Put("lib/sub/a", "old a");
        f.Put("lib/sub/b", "old b");
        var installed = Path.Combine(f.Paths.Install, "lib/sub");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(installed, (UnixFileMode)0x1e8);
        f.Package(Installation.Entry.Directory("lib/", 0x16d), Installation.Entry.Directory("lib/sub/", 0x16d),
            Installation.Entry.File("lib/sub/a", "new a"), Installation.Entry.File("lib/sub/b", "new b"),
            Installation.Entry.Directory("lib/sub/new/", 0x16d), Installation.Entry.File("lib/sub/new/file", "added"));
        (await f.Prepare()).Success();
        using (f.Operation.Lock())
        using (f.Paths.Lock(exclusive: true))
        {
            var files = RecordFilePlan(f);
            files.Apply(f.Paths.Install, f.Operation.Staging, f.Operation.Backup);
            Check(f.Text("lib/sub/a") == "new a" && f.Text("lib/sub/b") == "new b" && f.Text("lib/sub/new/file") == "added",
                "Sibling moves did not finish before interruption.");
            if (!OperatingSystem.IsWindows())
            {
                Check((int)File.GetUnixFileMode(Path.Combine(installed, "new")) == 0x16d, "Moved directory lost its mode.");
                File.SetUnixFileMode(Path.Combine(f.Operation.Staging, "lib/sub"), (UnixFileMode)0x16d);
                File.SetUnixFileMode(Path.Combine(f.Operation.Staging, "lib"), (UnixFileMode)0x16d);
            }
        }
        // 保留 prepared 阶段，模拟文件已移入、提交记录尚未落盘的中断。
        (await f.Recover()).Success();
        (await f.Recover()).Success();
        f.AssertOld();
        Check(f.Outcome().Installation == "restored" && f.Text("lib/sub/a") == "old a" && f.Text("lib/sub/b") == "old b" &&
            !IO.Exists(Path.Combine(installed, "new")) && !IO.Exists(f.Operation.Backup) && !IO.Exists(f.Operation.Staging),
            "Recovery did not restore siblings and remove the new subtree.");
        if (!OperatingSystem.IsWindows())
            Check((int)File.GetUnixFileMode(installed) == 0x1e8, "Recovery changed the installed parent mode.");
    }

    /// <summary>
    /// 验证回滚再次中断、提交后清理和未知替换文件，防止恢复破坏不属于事务的数据。
    /// </summary>
    private static async Task RecoveryEdgesAsync()
    {
        var (f, files, _) = await InterruptedFilesAsync(int.MaxValue);
        var change = files.Changes.Last(c => c.NewId is not null);
        HelperPlatform.Move(Path.Combine(f.Paths.Install, change.Path), Path.Combine(f.Operation.Staging, change.Path));
        (await f.Recover()).Success();
        f.AssertOld();

        (f, files, _) = await InterruptedFilesAsync(int.MaxValue, committed: true);
        var oldIndex = Array.FindIndex(files.Changes, c => c.OldId is not null);
        File.Delete(f.Operation.File("backup/" + oldIndex.ToString(CultureInfo.InvariantCulture)));
        (await f.Recover()).Success();
        Check(f.Text("version.txt") == "new" && File.Exists(Path.Combine(f.Paths.Install, "new-dir/new.txt")), "Committed cleanup rolled back.");

        (f, files, _) = await InterruptedFilesAsync(1);
        var old = files.Changes.First(c => c.OldId is not null);
        f.Put(old.Path, "unrelated replacement");
        (await f.Recover()).Fails(2);
        Check(f.Text(old.Path) == "unrelated replacement" && IO.Exists(f.Operation.Backup) && File.Exists(f.Paths.JournalPath),
            "Recovery destroyed an unknown replacement or its owned backup.");

        (f, _, _) = await InterruptedFilesAsync(int.MaxValue, committed: true);
        HelperPlatform.Move(f.Operation.Backup, Path.Combine(f.Root, "retained-backup"));
        IO.CreateDirectory(f.Operation.Backup);
        var unknown = f.Operation.File("backup/unknown");
        File.WriteAllText(unknown, "retain");
        (await f.Recover()).Success();
        Check(File.ReadAllText(unknown) == "retain" && File.Exists(f.Paths.JournalPath) && f.Outcome().Warnings.Length > 0,
            "Committed cleanup removed a replaced backup or its recovery record.");
    }

    /// <summary>
    /// 在各宿主执行 bundle 的真实回移逻辑，再由独立 helper 从未写结果的终态恢复。
    /// </summary>
    private static async Task BundleRollbackAsync()
    {
        foreach (var moved in new[] { false, true })
        {
            var f = new Installation();
            (await f.Prepare()).Success();
            var journal = f.Journal();
            // 普通目录的事务随安装目录移动，使用目标外的备份位置模拟 bundle 布局。
            var bundle = new OperationPaths(Path.Combine(f.Root, "bundle-operation"));
            IO.CreateDirectory(bundle.Work);
            if (moved) HelperPlatform.Move(f.Paths.Install, bundle.Backup);
            var expected = moved ? "restored" : "unchanged";
            Check(Transaction.RecoverBundle(f.Paths, bundle, journal) == expected, "Incorrect bundle rollback state.");
            var saved = HelperProtocol.Read(f.Paths.JournalPath, HelperJsonContext.Default.Journal);
            Check(saved.Phase == TransactionPhase.RolledBack && saved.RollbackInstallation == expected &&
                !File.Exists(f.Operation.File("result.json")), "Missing bundle rollback evidence.");
            (await f.Recover()).Success();
            Check(f.Outcome().Installation == expected, "Bundle rollback replay changed the result.");
            f.AssertOld();
        }
    }

    /// <summary>
    /// 遍历 macOS bundle 两次重命名边界及记录阶段，验证旧版恢复、新版保留和未知目录保护。
    /// </summary>
    private static async Task BundleRecoveryAsync()
    {
        for (var boundary = 0; boundary <= 2; boundary++)
        foreach (var phase in new[] { TransactionPhase.Prepared, TransactionPhase.OldMoved, TransactionPhase.NewActivated, TransactionPhase.Committed })
        {
            if (phase == TransactionPhase.Committed && boundary != 2) continue;
            var f = new Installation();
            (await f.Prepare()).Success();
            f.Journal(phase);
            if (boundary >= 1) HelperPlatform.Move(f.Paths.Install, f.Operation.Backup);
            if (boundary >= 2) HelperPlatform.Move(f.Operation.Staging, f.Paths.Install);
            if (phase == TransactionPhase.Committed) File.Delete(f.Operation.File("backup/version.txt"));
            File.Delete(f.PlanPath);
            File.Delete(f.Plan.Package.Path);
            (await f.Recover()).Success();
            (await f.Recover()).Success();
            if (boundary == 2) Check(f.Text("version.txt") == "new", "Activated bundle was rolled back.");
            else f.AssertOld();
            Check(!IO.Exists(f.Operation.Backup) && !IO.Exists(f.Operation.Staging), "Bundle cleanup incomplete.");
        }
        var replaced = new Installation();
        (await replaced.Prepare()).Success();
        replaced.Journal(TransactionPhase.Committed);
        HelperPlatform.Move(replaced.Paths.Install, Path.Combine(replaced.Root, "retained-old.app"));
        HelperPlatform.Move(replaced.Operation.Staging, replaced.Paths.Install);
        IO.CreateDirectory(replaced.Operation.Backup);
        File.WriteAllText(replaced.Operation.File("backup/unknown"), "retain");
        (await replaced.Recover()).Success();
        Check(File.ReadAllText(replaced.Operation.File("backup/unknown")) == "retain" && File.Exists(replaced.Paths.JournalPath) && replaced.Outcome().Warnings.Length > 0,
            "Bundle cleanup removed an unknown backup.");
        var unknown = new Installation();
        (await unknown.Prepare()).Success();
        unknown.Journal();
        HelperPlatform.Move(unknown.Paths.Install, unknown.Operation.Backup);
        unknown.Put("unknown", "do not replace");
        (await unknown.Recover()).Fails(2);
        Check(unknown.Text("unknown") == "do not replace" && IO.Exists(unknown.Operation.Backup), "Unknown bundle replacement was overwritten.");
    }
}
