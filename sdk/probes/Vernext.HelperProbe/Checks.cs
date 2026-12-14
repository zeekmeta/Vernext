using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Vernext.Directory.Internal;
using static Vernext.HelperProbe.Installation;
using IO = System.IO.Directory;

namespace Vernext.HelperProbe;

/// <summary>
/// helper 验收场景集合，按当前平台选择实际适用的文件、进程和权限检查。
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// 按执行顺序枚举检查名称与动作，跳过不适用当前平台的场景。
    /// </summary>
    private static IEnumerable<(string Name, Func<Task> Check)> Checks()
    {
        yield return ("ZIP/tar.gz installation, Unicode and idempotence", ArchivesAsync);
        yield return ("Package integrity, CRC, TAR checksum and extraction limits", IntegrityAsync);
        yield return ("Unsafe paths, duplicates and type conflicts", PathsAsync);
        yield return ("Protocol validation and missing restart entry", ProtocolAsync);
        yield return ("Bounded JSON with escaped Unicode diagnostics", ResultBudgetAsync);
        yield return ("Staged content tampering", TamperingAsync);
        yield return ("Unowned staging and helper location", OwnershipAsync);
        yield return ("Shared/exclusive leases and release after process death", LocksAsync);
        yield return ("Concurrent commit: 25 rounds, one installation per round", ConcurrencyAsync);
        yield return ("Parent wait, timeout and reused PID", ParentsAsync);
        yield return ("Pending transaction and result ownership", PendingAsync);
        yield return ("Prepared recovery without plan or archive", PreparedRecoveryAsync);
        yield return ("Terminal cleanup with running lease and operation ownership", TerminalCleanupAsync);
        yield return ("Unknown journal schema and phase retain recovery state", UnknownJournalAsync);
        yield return ("Commit restart choice and unchanged prepared plan", RestartAsync);
        yield return ("Bundle executable, permissions and optional restart entry", BundleExecutableAsync);
        yield return ("Bundle rollback state before result persistence", BundleRollbackAsync);
        if (OperatingSystem.IsMacOS())
        {
            yield return ("Bundle recovery at both rename boundaries", BundleRecoveryAsync);
            yield return ("Bundle metadata and forbidden file rules", BundleRulesAsync);
        }
        else
        {
            yield return ("Preservation, initialization and unlisted files", FileRulesAsync);
            yield return ("Conflicting file rules rejected before installation", ConflictingRulesAsync);
            yield return ("Recovery at every file move boundary", FileRecoveryAsync);
            yield return ("Recovery after moving sibling files before commit", StagedParentRecoveryAsync);
            yield return ("Interrupted rollback, committed cleanup and unknown replacement", RecoveryEdgesAsync);
        }
        if (OperatingSystem.IsWindows())
        {
            yield return ("Windows record replacement waits for a short-lived reader", RecordReaderAsync);
            yield return ("Windows missing record source fails without retry", MissingRecordSourceAsync);
            yield return ("Windows occupation rolls back earlier changes", OccupationAsync);
            yield return ("Windows read-only files cleaned after commit", ReadOnlyAsync);
        }
        else
        {
            yield return ("Unix modes and framework links", UnixModesAsync);
            yield return ("Escaped, cyclic and broken links; hard links and FIFO", UnixInvalidEntriesAsync);
            yield return ("Transaction links and external file permissions", UnixOwnershipAsync);
            if (!OperatingSystem.IsMacOS()) yield return ("New subtree links and preserved local paths", PreservedLinksAsync);
        }
        // macOS 的 open 接受请求不代表应用成功启动，缺失解释器不能稳定模拟 LaunchServices 拒绝。
        if (!OperatingSystem.IsMacOS()) yield return ("Restart failure preserves committed installation", RestartFailureAsync);
    }

    /// <summary>
    /// 验证两种归档安装、中文路径、包外内容规则和重复执行的幂等性。
    /// </summary>
    private static async Task ArchivesAsync()
    {
        foreach (var format in new[] { "zip", "tar.gz" })
        {
            var f = new Installation(format);
            f.Package(Entry.Directory("nested/"), Entry.File("nested/中文.txt", "content"));
            (await f.Prepare()).Success();
            (await f.Apply()).Success();
            Check(f.Text("version.txt") == "new" && f.Text("nested/中文.txt") == "content", "Incomplete installation.");
            Check(File.Exists(Path.Combine(f.Paths.Install, "obsolete.txt")) != OperatingSystem.IsMacOS(), "Wrong package-external behavior.");
            File.Delete(f.Plan.Package.Path);
            (await f.Apply()).Success();
            (await f.Recover()).Success();
            Check(!IO.Exists(f.Operation.Backup) && !IO.Exists(f.Operation.Staging), "Completed files were not cleaned.");
        }
    }

    /// <summary>
    /// 验证归档校验和资源上限触发拒绝时不残留解压文件。
    /// </summary>
    private static async Task IntegrityAsync()
    {
        string[] common = ["hash", "size", "entries", "expanded", "crc"];
        foreach (var format in new[] { "zip", "tar.gz" })
        foreach (var invalid in format == "zip" ? common : [.. common, "tar-checksum"])
        {
            var f = new Installation(format);
            switch (invalid)
            {
                case "hash": f.Plan = f.Plan with { Package = f.Plan.Package with { Sha256 = new string('0', 64) } }; break;
                case "size": f.Plan = f.Plan with { Package = f.Plan.Package with { Size = 1 } }; break;
                case "entries": f.Plan = f.Plan with { Package = f.Plan.Package with { MaxEntries = 1 } }; break;
                case "expanded": f.Plan = f.Plan with { Package = f.Plan.Package with { MaxExpandedBytes = 1 } }; break;
                case "crc":
                    var bytes = File.ReadAllBytes(f.Plan.Package.Path);
                    var offset = format == "zip" ? bytes.AsSpan().IndexOf("PK\x01\x02"u8) + 16 : bytes.Length - 8;
                    Check(offset >= 16, "Missing archive CRC field.");
                    bytes[offset] ^= 1;
                    File.WriteAllBytes(f.Plan.Package.Path, bytes);
                    f.Rehash();
                    break;
                case "tar-checksum":
                {
                    using var tar = new MemoryStream();
                    using (var gzip = new GZipStream(File.OpenRead(f.Plan.Package.Path), CompressionMode.Decompress))
                        gzip.CopyTo(tar);
                    var tarBytes = tar.ToArray();
                    // 改动首个条目头的 mtime 最低位，保留原头校验和。
                    const int lastMtimeDigit = 146;
                    tarBytes[lastMtimeDigit] ^= 1;
                    using (var gzip = new GZipStream(File.Create(f.Plan.Package.Path), CompressionLevel.Fastest))
                        gzip.Write(tarBytes);
                    f.Rehash();
                    break;
                }
            }
            f.Save();
            (await f.Prepare()).Fails();
            f.AssertOld();
            Check(!InstallPaths.Exists(f.Operation.Staging), $"Failed {invalid} left extracted files.");
        }
    }

    /// <summary>
    /// 验证越界、绝对路径、重复条目和文件目录冲突；Windows 另查保留名与大小写冲突。
    /// </summary>
    private static async Task PathsAsync()
    {
        List<Entry[]> entries =
        [
            [Entry.File("../escaped", "bad")], [Entry.File("/absolute", "bad")], [Entry.File("a\\b", "bad")],
            [Entry.File("version.txt", "duplicate")], [Entry.File("nested", "file"), Entry.File("nested/child", "bad")]
        ];
        if (OperatingSystem.IsWindows())
            entries.AddRange([[Entry.File("CON.txt", "bad")], [Entry.File("name.", "bad")],
                [Entry.File("A/one", "a"), Entry.File("a/two", "b")], [Entry.File("Version.TXT", "duplicate")]]);
        foreach (var invalid in entries)
        {
            var f = new Installation();
            f.Package(invalid);
            (await f.Prepare()).Fails();
            f.AssertOld();
            Check(!File.Exists(Path.Combine(f.Root, "escaped")), "Archive path escaped staging.");
        }
    }

    /// <summary>
    /// 验证未知协议、无效身份、缺失字段及不存在的重启入口在准备前被拒绝。
    /// </summary>
    private static async Task ProtocolAsync()
    {
        foreach (var invalid in new[] { "version", "id", "relative", "missing", "unknown", "restart" })
        {
            var f = new Installation();
            switch (invalid)
            {
                case "version": f.Plan = f.Plan with { SchemaVersion = 999 }; break;
                case "id": f.Plan = f.Plan with { OperationId = "../bad" }; break;
                case "relative": f.Plan = f.Plan with { InstallDirectory = "relative" }; break;
                case "restart": f.Plan = f.Plan with { Restart = new("missing", []) }; break;
            }
            f.Save();
            if (invalid == "missing") File.WriteAllText(f.PlanPath, "{}");
            if (invalid == "unknown") File.WriteAllText(f.PlanPath, File.ReadAllText(f.PlanPath).Replace("{", "{\"unknown\":true,", StringComparison.Ordinal));
            (await f.Prepare()).Fails();
            f.AssertOld();
        }
    }

    /// <summary>
    /// 篡改已准备文件，验证提交前拒绝改变且原安装保持不变。
    /// </summary>
    private static async Task TamperingAsync()
    {
        var f = new Installation();
        (await f.Prepare()).Success();
        File.WriteAllText(Path.Combine(f.Operation.Staging, "version.txt"), "changed after verification");
        (await f.Apply()).Fails();
        f.AssertOld();
        Check(!File.Exists(f.Paths.JournalPath), "Safe failure left a pending transaction.");
    }

    /// <summary>
    /// 验证不会删除无主暂存目录，并拒绝位于安装目标内的 helper 或归档。
    /// </summary>
    private static async Task OwnershipAsync()
    {
        var f = new Installation();
        IO.CreateDirectory(f.Operation.Staging);
        File.WriteAllText(Path.Combine(f.Operation.Staging, "unowned"), "retain");
        (await f.Prepare()).Fails();
        Check(File.ReadAllText(Path.Combine(f.Operation.Staging, "unowned")) == "retain", "Deleted unowned staging.");
        f = new Installation();
        var misplaced = Path.Combine(f.Paths.Install, "helper" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        File.Copy(Helper, misplaced);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(misplaced, (UnixFileMode)0x1ed);
        (await RunAsync(misplaced, "prepare", "--plan", f.PlanPath)).Fails();
        f.AssertOld();
        f = new Installation();
        var inside = Path.Combine(f.Paths.Install, "update.zip");
        File.Copy(f.Plan.Package.Path, inside);
        f.Plan = f.Plan with { Package = f.Plan.Package with { Path = inside } };
        f.Save();
        (await f.Prepare()).Fails();
    }

    /// <summary>
    /// 用真实子进程验证共享与独占锁、进程退出释放锁，以及路径错误不误报忙碌。
    /// </summary>
    private static async Task LocksAsync()
    {
        foreach (var exclusive in new[] { false, true })
        {
            var f = new Installation();
            var path = Path.Combine(f.Paths.State, "install.lock");
            var ready = Path.Combine(f.Root, "ready");
            var release = Path.Combine(f.Root, "release");
            using var owner = new Child(Self, "--hold-lock", path, exclusive ? "exclusive" : "shared", ready, release);
            await WaitUntilAsync(() => File.Exists(ready), owner);
            var shared = await RunAsync(Self, "--try-lock", path, "shared");
            if (exclusive) shared.Fails(4); else shared.Success();
            (await RunAsync(Self, "--try-lock", path, "exclusive")).Fails(4);
            (await f.Prepare()).Success();
            (await f.Apply()).Fails(4);
            f.AssertOld();
            owner.Process.Kill();
            (await owner.FinishAsync()).Fails();
            (await RunAsync(Self, "--try-lock", path, "exclusive")).Success();
            (await f.Apply()).Success();
        }
        var bad = new Installation();
        (await RunAsync(Self, "--try-lock", bad.Paths.Install, "exclusive")).Fails(1);
        try { DirectoryNative.Lock(bad.Paths.Install, true).Dispose(); throw new InvalidOperationException("Locked a directory."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Check(error is not DirectoryLockBusyException, "A path error was classified as busy."); }
    }

    /// <summary>
    /// 重复二十五轮并发提交，验证每轮只发生一次安装，重复 apply 不改写终态结果。
    /// </summary>
    private static async Task ConcurrencyAsync()
    {
        for (var round = 0; round < 25; round++)
        {
            var f = new Installation();
            var ready = Path.Combine(f.Root, "parent.json");
            var release = Path.Combine(f.Root, "parent-exit");
            using var parent = new Child(Self, "--wait", ready, release);
            await WaitUntilAsync(() => File.Exists(ready), parent);
            f.Plan = f.Plan with { ParentProcess = HelperProtocol.Read(ready, HelperJsonContext.Default.DirectoryParent) };
            f.Save();
            (await f.Prepare()).Success();
            using var first = f.StartApply();
            using var second = f.StartApply();
            await WaitUntilAsync(() => File.Exists(f.Operation.File("started.json")) || first.Process.HasExited && second.Process.HasExited);
            Check(File.Exists(f.Operation.File("started.json")), $"Both helpers failed before acknowledgement in round {round}.");
            Signal(release, "exit");
            (await parent.FinishAsync()).Success();
            var results = await Task.WhenAll(first.FinishAsync(), second.FinishAsync());
            Check(results.Any(r => r.Code == 0) && results.All(r => r.Code is 0 or 4), $"Concurrent results: {string.Join(", ", results.Select(r => r.ToString()))}");
            Check(f.Text("version.txt") == "new" && f.Outcome().Installation == "installed", "Concurrent install did not commit.");
            Check(File.ReadLines(f.Operation.File("helper.log")).Count(line => line.EndsWith(" Installation committed", StringComparison.Ordinal)) == 1,
                "Concurrent helpers committed more than once.");
            // 幂等再次 apply 不生成新结果。
            var result = File.ReadAllBytes(f.Operation.File("result.json"));
            (await f.Apply()).Success();
            Check(result.SequenceEqual(File.ReadAllBytes(f.Operation.File("result.json"))), "Idempotent apply changed the result.");
        }
    }

    /// <summary>
    /// 验证父进程正常退出、等待超时和 PID 身份不匹配，确认 helper 不强杀父进程。
    /// </summary>
    private static async Task ParentsAsync()
    {
        foreach (var mode in new[] { "wait", "timeout", "reused" })
        {
            var f = new Installation();
            var ready = Path.Combine(f.Root, "parent.json");
            var release = Path.Combine(f.Root, "parent-exit");
            using var parent = new Child(Self, "--wait", ready, release);
            await WaitUntilAsync(() => File.Exists(ready), parent);
            var identity = HelperProtocol.Read(ready, HelperJsonContext.Default.DirectoryParent);
            f.Plan = f.Plan with { ParentProcess = mode == "reused" ? identity with { StartToken = identity.StartToken + 1 } : identity, WaitTimeoutSeconds = 1 };
            f.Save();
            (await f.Prepare()).Success();
            using var apply = f.StartApply();
            await WaitUntilAsync(() => File.Exists(f.Operation.File("started.json")), apply);
            if (mode == "wait") { f.AssertOld(); Signal(release, "exit"); }
            var result = await apply.FinishAsync();
            if (mode == "timeout") { result.Fails(1); f.AssertOld(); }
            else result.Success();
            if (mode != "wait")
            {
                Check(!parent.Process.HasExited, "Helper terminated the parent.");
                Signal(release, "exit");
            }
            (await parent.FinishAsync()).Success();
        }
    }

    /// <summary>
    /// 验证活跃操作与未完成事务的所有权，其他操作不得覆盖其结果或恢复记录。
    /// </summary>
    private static async Task PendingAsync()
    {
        var f = new Installation();
        (await f.Prepare()).Success();
        var journal = f.Journal();
        using (DirectoryNative.Lock(f.Operation.File("operation.lock"), true))
        {
            (await f.Recover()).Fails(4);
            Check(!File.Exists(f.Operation.File("result.json")), "Recovery overwrote an active operation result.");
        }
        var other = f.Paths.Operation(Guid.NewGuid().ToString("N"));
        IO.CreateDirectory(other.Work);
        var plan = f.Plan with { OperationId = Path.GetFileName(other.Work) };
        HelperProtocol.Write(other.File("plan.json"), plan, HelperJsonContext.Default.DirectoryPlan);
        (await RunAsync(Helper, "apply", "--plan", other.File("plan.json"))).Fails();
        Check(HelperProtocol.Read(f.Paths.JournalPath, HelperJsonContext.Default.Journal).Plan.OperationId == journal.Plan.OperationId,
            "Another operation replaced the pending transaction.");
        (await f.Recover()).Success();
    }

    /// <summary>
    /// 验证缺少原计划或归档仍能清理未提交准备，重复恢复保持幂等。
    /// </summary>
    private static async Task PreparedRecoveryAsync()
    {
        var f = new Installation();
        (await f.Prepare()).Success();
        f.Journal();
        File.Delete(f.PlanPath);
        File.Delete(f.Plan.Package.Path);
        (await f.Recover()).Success();
        (await f.Recover()).Success();
        f.AssertOld();
        Check(!IO.Exists(f.Operation.Staging) && !File.Exists(f.Paths.JournalPath), "Prepared recovery did not clean owned staging.");

        f = new Installation();
        (await f.Prepare()).Success();
        f.Journal();
        File.Delete(f.Plan.Package.Path);
        (await f.Apply()).Fails(1);
        f.AssertOld();
        Check(f.Outcome().Installation == "unchanged" && !File.Exists(f.Paths.JournalPath), "Apply did not recover its interrupted preparation.");
    }

    /// <summary>
    /// 验证未知记录版本和阶段被拒绝，并保留后续恢复所需的文件。
    /// </summary>
    private static async Task UnknownJournalAsync()
    {
        foreach (var invalid in new[] { "schema", "phase", "numeric" })
        {
            var f = new Installation();
            (await f.Prepare()).Success();
            var journal = f.Journal();
            if (invalid == "schema") f.SaveJournal(journal with { SchemaVersion = 999 });
            else File.WriteAllText(f.Paths.JournalPath, File.ReadAllText(f.Paths.JournalPath)
                .Replace("\"phase\":\"prepared\"", invalid == "phase" ? "\"phase\":\"unknown\"" : "\"phase\":3", StringComparison.Ordinal));
            (await f.Recover()).Fails();
            f.AssertOld();
            Check(IO.Exists(f.Operation.Staging) && File.Exists(f.Paths.JournalPath), "Unknown journal lost recovery files.");
        }
    }

    /// <summary>
    /// 验证提交可抑制已配置的重启且不改计划；实际重启的新进程能够取得共享运行锁。
    /// </summary>
    private static async Task RestartAsync()
    {
        foreach (var restart in new[] { false, true })
        {
            var f = new Installation();
            var entries = new List<Entry> { new(EntryPoint, File.ReadAllBytes(Self), 0x1ed), Entry.File("version.txt", "new") };
            if (OperatingSystem.IsMacOS()) entries.Add(Entry.File("Contents/Info.plist", Plist));
            f.WritePackage(entries);
            f.Plan = f.Plan with { Restart = new(EntryPoint, []) };
            f.Save();
            (await f.Prepare()).Success();
            var planBefore = File.ReadAllBytes(f.PlanPath);
            (await (restart ? f.Apply() : RunAsync(Helper, "apply", "--plan", f.PlanPath, "--no-restart"))).Success();
            Check(planBefore.SequenceEqual(File.ReadAllBytes(f.PlanPath)), "Commit changed the prepared plan.");
            var marker = Path.Combine(f.Root, "restarted.txt");
            if (!restart)
            {
                Check(f.Outcome().Installation == "installed" && f.Outcome().Restart == "notRequested" && !File.Exists(marker),
                    "No-restart commit launched an application or did not install.");
                // 重复 apply 不得根据原计划补发之前已抑制的重启。
                (await f.Apply()).Success();
                Check(f.Outcome().Restart == "notRequested" && !File.Exists(marker), "Repeated apply restarted a completed operation.");
                continue;
            }
            await WaitUntilAsync(() => File.Exists(marker));
            Check(File.ReadAllText(marker) == "new" && f.Outcome().Restart == "started", "New entry did not restart with a shared lease.");
        }
    }

    /// <summary>
    /// 验证保留最新本地设置、初始化缺失保留项、保留包外日志及未列入归档的旧文件。
    /// </summary>
    private static async Task FileRulesAsync()
    {
        var f = new Installation();
        f.Put("data/config", "before preparation");
        f.Put("logs/app.log", "keep log");
        f.Package(Entry.File("data/config", "defaults"), Entry.File("data/missing", "initialize"));
        f.Plan = f.Plan with { PreservePaths = ["data"] };
        f.Save();
        (await f.Prepare()).Success();
        f.Put("data/config", "saved after preparation");
        (await f.Apply()).Success();
        Check(f.Text("data/config") == "saved after preparation" && f.Text("data/missing") == "initialize" && f.Text("logs/app.log") == "keep log",
            "Preservation or initialization is incorrect.");
        Check(f.Text("obsolete.txt") == "old data", "Unlisted file changed.");
    }

    /// <summary>
    /// 验证事务路径与文件类型冲突时拒绝修改安装。
    /// </summary>
    private static async Task ConflictingRulesAsync()
    {
        var reserved = new Installation();
        reserved.Package(Entry.File(".vernext/current.json", "reserved"));
        (await reserved.Prepare()).Fails();
        reserved.AssertOld();
        var conflict = new Installation();
        conflict.Put("nested", "file");
        conflict.Package(Entry.File("nested/child", "new"));
        (await conflict.Prepare()).Success();
        (await conflict.Apply()).Fails();
        conflict.AssertOld();
    }

    /// <summary>
    /// 用与目录执行器探针相同的共享模式短暂读取旧结果，释放后才应替换成功。
    /// </summary>
    private static async Task RecordReaderAsync()
    {
        var target = new Installation().Operation.File("result.json");
        var source = target + ".tmp";
        File.WriteAllText(target, "requested");
        File.WriteAllText(source, "started");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task replacement;
        bool waiting;
        using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            replacement = Task.Run(() =>
            {
                entered.SetResult();
                HelperPlatform.ReplaceFile(source, target);
            });
            await entered.Task;
            await Task.Delay(150);
            waiting = !replacement.IsCompleted && File.Exists(source) && File.ReadAllText(target) == "requested";
        }
        await replacement;
        Check(waiting && !File.Exists(source) && File.ReadAllText(target) == "started",
            "Record replacement did not wait for the reader and then publish the new result.");
    }

    /// <summary>
    /// 缺少临时文件时应直接报告 Windows 错误 2，并保留原记录。
    /// </summary>
    private static Task MissingRecordSourceAsync()
    {
        var target = new Installation().Operation.File("result.json");
        File.WriteAllText(target, "requested");
        var timer = Stopwatch.StartNew();
        try { HelperPlatform.ReplaceFile(target + ".tmp", target); }
        catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 2 })
        {
            Check(timer.ElapsedMilliseconds < 300 && error.Message.Contains("os error 2", StringComparison.Ordinal) &&
                File.ReadAllText(target) == "requested", "Missing source was delayed, misreported or changed the result.");
            return Task.CompletedTask;
        }
        throw new InvalidOperationException("Replaced the record with a missing source.");
    }

    /// <summary>
    /// 在 Windows 占用后续待替换文件，验证此前已执行的移动回滚到旧版。
    /// </summary>
    private static async Task OccupationAsync()
    {
        var f = new Installation();
        (await f.Prepare()).Success();
        using var occupied = new FileStream(Path.Combine(f.Paths.Install, "version.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
        (await f.Apply()).Fails(1);
        Check(f.Outcome().Installation == "restored", "A later locked file did not roll back earlier moves.");
        f.AssertOld();
    }

    /// <summary>
    /// 验证 Windows 只读旧文件可更新，提交后其备份可清理。
    /// </summary>
    private static async Task ReadOnlyAsync()
    {
        var f = new Installation();
        File.SetAttributes(Path.Combine(f.Paths.Install, EntryPoint), FileAttributes.ReadOnly);
        (await f.Prepare()).Success();
        (await f.Apply()).Success();
        Check(!IO.Exists(f.Operation.Backup), "Read-only backup was not cleaned.");
    }

    /// <summary>
    /// 验证 Unix framework 链接和权限保留，以及已有普通目录的权限不被覆盖。
    /// </summary>
    private static async Task UnixModesAsync()
    {
        if (OperatingSystem.IsWindows()) return;
        var f = new Installation("tar.gz");
        f.Package(Entry.Directory("Demo.framework/Versions/A", 0x16d), Entry.File("Demo.framework/Versions/A/Demo", "framework", 0x16d),
            Entry.SymbolicLink("Demo.framework/Versions/Current", "A"), Entry.SymbolicLink("Demo.framework/Demo", "Versions/Current/Demo"));
        (await f.Prepare()).Success();
        (await f.Apply()).Success();
        Check(f.Text("Demo.framework/Demo") == "framework" && (int)File.GetUnixFileMode(Path.Combine(f.Paths.Install, "Demo.framework/Versions/A")) == 0x16d,
            "Framework links or permissions were lost.");
        if (OperatingSystem.IsMacOS()) return;
        f = new Installation("tar.gz");
        f.Put("lib/app.so", "old");
        File.SetUnixFileMode(Path.Combine(f.Paths.Install, "lib"), (UnixFileMode)0x1e8);
        f.Package(Entry.Directory("lib", 0x16d), Entry.File("lib/app.so", "new", 0x16d));
        (await f.Prepare()).Success();
        (await f.Apply()).Success();
        Check(f.Text("lib/app.so") == "new" && (int)File.GetUnixFileMode(Path.Combine(f.Paths.Install, "lib")) == 0x1e8, "Existing directory permissions changed.");
    }

    /// <summary>
    /// 验证逃逸、绝对、循环、断裂链接及硬链接、FIFO 等不受支持输入被拒绝。
    /// </summary>
    private static async Task UnixInvalidEntriesAsync()
    {
        foreach (var invalid in new[] { "escape", "absolute", "cycle", "broken", "parent", "hard", "fifo" })
        {
            var f = new Installation("tar.gz");
            var entries = invalid switch
            {
                "escape" => new[] { Entry.SymbolicLink("bad", "../user-data") },
                "absolute" => [Entry.SymbolicLink("bad", "/tmp")],
                "cycle" => [Entry.SymbolicLink("a", "b"), Entry.SymbolicLink("b", "a")],
                "broken" => [Entry.SymbolicLink("bad", "missing")],
                "parent" => [Entry.SymbolicLink("link", "."), Entry.File("link/injected", "bad")],
                "hard" => [new Entry("hard", [], 0x1a4, TarEntryType.HardLink, "version.txt")],
                _ => [new Entry("fifo", [], 0x180, TarEntryType.Fifo)]
            };
            f.Package(entries);
            (await f.Prepare()).Fails();
            f.AssertOld();
        }
        var fifo = new Installation();
        File.Delete(fifo.Plan.Package.Path);
        (await RunAsync("/usr/bin/mkfifo", fifo.Plan.Package.Path)).Success();
        (await fifo.Prepare()).Fails();
    }

    /// <summary>
    /// 验证事务链接和清理不会触及外部数据或权限，并拒绝保留路径造成的链接逃逸。
    /// </summary>
    private static async Task UnixOwnershipAsync()
    {
        if (OperatingSystem.IsWindows()) return;
        var f = new Installation();
        IO.CreateSymbolicLink(f.Operation.Staging, f.Root);
        (await f.Prepare()).Fails();
        Check(new DirectoryInfo(f.Operation.Staging).LinkTarget is not null, "Unowned link was removed.");
        IO.Delete(f.Operation.Staging);
        var external = Path.Combine(f.Root, "user-data");
        File.SetUnixFileMode(external, (UnixFileMode)0x100);
        f.Put("readonly/library", "old");
        File.CreateSymbolicLink(Path.Combine(f.Paths.Install, "readonly/external"), external);
        File.SetUnixFileMode(Path.Combine(f.Paths.Install, "readonly"), (UnixFileMode)0x16d);
        (await f.Prepare()).Success();
        (await f.Apply()).Success();
        Check((int)File.GetUnixFileMode(external) == 0x100 && File.ReadAllText(external) == "external data", "Cleanup followed an external link.");
        if (OperatingSystem.IsMacOS()) return;
        f = new Installation("tar.gz");
        File.CreateSymbolicLink(Path.Combine(f.Paths.Install, "config"), Path.Combine(f.Root, "user-data"));
        f.Package(Entry.File("config", "default"), Entry.SymbolicLink("alias", "config"));
        f.Plan = f.Plan with { PreservePaths = ["config"] };
        f.Save();
        (await f.Prepare()).Success();
        (await f.Apply()).Fails();
        f.AssertOld();
    }

    /// <summary>
    /// 新增子树整体移动后，链接必须按保留的本地内容解析；保留项本身是归档链接时也要检查。
    /// </summary>
    private static async Task PreservedLinksAsync()
    {
        foreach (var scenario in new[] { "local", "external", "reserved" })
        {
            var f = new Installation("tar.gz");
            if (scenario == "local") f.Put("config", "local");
            else File.CreateSymbolicLink(Path.Combine(f.Paths.Install, "config"),
                scenario == "external" ? Path.Combine(f.Root, "user-data") : f.PlanPath);
            // reserved 中子树链接本身安全，只有检查被保留的 config 才能发现它指向 .vernext。
            f.Package(scenario == "reserved" ? Entry.SymbolicLink("config", "version.txt") : Entry.File("config", "default"),
                Entry.SymbolicLink("new-dir/nested/alias", scenario == "reserved" ? "../../version.txt" : "../../config"));
            f.Plan = f.Plan with { PreservePaths = ["config"] };
            f.Save();
            (await f.Prepare()).Success();
            var result = await f.Apply();
            if (scenario == "local")
            {
                result.Success();
                Check(f.Text("new-dir/nested/alias") == "local", "A new subtree link lost the preserved value.");
            }
            else
            {
                result.Fails(1);
                f.AssertOld();
                Check(f.Outcome().Installation == "restored" && !IO.Exists(Path.Combine(f.Paths.Install, "new-dir")),
                    "An unsafe link did not roll back the new subtree.");
            }
            var files = HelperProtocol.Read(f.Operation.File("files.json"), HelperJsonContext.Default.FileTransaction, HelperProtocol.MaxRecordBytes);
            Check(files.Changes.Any(c => c.Path == "new-dir") &&
                !files.Changes.Any(c => c.Path == "config" || c.Path.StartsWith("new-dir/", StringComparison.Ordinal)) &&
                files.Links.Contains("new-dir/nested/alias") && files.Links.Contains("config") == (scenario == "reserved"),
                "The transaction missed a staged link or split a new subtree into multiple changes.");
        }
    }

    /// <summary>
    /// 验证重启失败单独报告，已经提交的新版本不会因此回滚。
    /// </summary>
    private static async Task RestartFailureAsync()
    {
        var f = new Installation();
        var entries = new List<Entry> { Entry.File(EntryPoint, "#!/vernext-missing-interpreter\n", 0x1ed), Entry.File("version.txt", "new") };
        if (OperatingSystem.IsMacOS()) entries.Add(Entry.File("Contents/Info.plist", Plist));
        f.WritePackage(entries);
        f.Plan = f.Plan with { Restart = new(EntryPoint, []) };
        f.Save();
        (await f.Prepare()).Success();
        (await f.Apply()).Fails(3);
        Check(f.Text("version.txt") == "new" && f.Outcome().Installation == "installed", "Restart failure rolled back installation.");
    }

    /// <summary>
    /// 用接近上限的版本、代理对和转义字符验证结果裁剪后可读，重启失败语义与身份不变。
    /// </summary>
    private static Task ResultBudgetAsync()
    {
        var f = new Installation();
        var text = string.Concat(Enumerable.Repeat("故障🛠\n\"\\\u0001", 12000));
        var result = new DirectoryOutcome(DirectoryProtocol.SchemaVersion, f.Plan.OperationId, new string('a', 64),
            new string('v', 63000), "installed", "failed", text, [text, "extra"]);
        Transaction.SaveResult(f.Operation, result);
        var saved = f.Outcome();
        Check(saved.TargetVersion == result.TargetVersion && saved.Restart == "failed" && saved.Error is { Length: > 0 } &&
            text.StartsWith(saved.Error, StringComparison.Ordinal) && saved.Warnings is [{ Length: > 0 }, ..] &&
            text.StartsWith(saved.Warnings[0], StringComparison.Ordinal), "Invalid result diagnostics or identity after truncation.");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 各宿主直接检查 bundle 主程序规则，Unix 额外验证执行位与路径上的符号链接。
    /// </summary>
    private static Task BundleExecutableAsync()
    {
        var root = Path.Combine(new Installation().Root, "Test.app");
        var contents = Path.Combine(root, "Contents");
        var binaries = Path.Combine(contents, "MacOS");
        var main = Path.Combine(binaries, "TestApp");
        IO.CreateDirectory(binaries);
        if (!OperatingSystem.IsMacOS()) InstallPaths.VerifyStaged(root, null);

        void Reject(string name, string? entry = null)
        {
            try { InstallPaths.VerifyBundleExecutable(root, name, entry); }
            catch (Exception error) when (error is InvalidDataException or IOException) { return; }
            throw new InvalidOperationException($"Accepted invalid bundle executable '{name}' or restart '{entry}'.");
        }

        Reject("TestApp");
        File.WriteAllText(main, "main");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(main, (UnixFileMode)0x1a4);
            Reject("TestApp");
            File.SetUnixFileMode(main, (UnixFileMode)0x1ed);
        }
        Check(InstallPaths.VerifyBundleExecutable(root, "TestApp", null) == main, "Wrong bundle executable.");
        Check(InstallPaths.VerifyBundleExecutable(root, "TestApp", "Contents/MacOS/TestApp") == main, "Wrong restart entry.");
        File.Copy(main, Path.Combine(binaries, "Other"));
        Reject("TestApp", "Contents/MacOS/Other");
        foreach (var invalid in new[] { "", " ", ".", "..", "./TestApp", "TestApp/", "..\\TestApp" })
            Reject(invalid);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(binaries, "alias"), main);
            Reject("alias");
            IO.Move(contents, Path.Combine(root, "moved"));
            IO.CreateSymbolicLink(contents, "moved");
            Reject("TestApp");
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 验证 macOS 拒绝保留规则、入口不一致及无重启时的非字符串元数据。
    /// </summary>
    private static async Task BundleRulesAsync()
    {
        foreach (var mode in new[] { "preserve", "plist" })
        {
            var f = new Installation();
            if (mode == "preserve") f.Plan = f.Plan with { PreservePaths = ["data"] };
            if (mode == "plist")
            {
                f.WritePackage([Entry.File(EntryPoint, "entry", 0x1ed), Entry.File("Contents/Info.plist", Plist.Replace("TestApp", "OtherApp"))]);
                f.Plan = f.Plan with { Restart = new(EntryPoint, []) };
            }
            f.Save();
            (await f.Prepare()).Fails();
            f.AssertOld();
        }
        var bundle = new Installation();
        var invalid = Plist.Replace("<string>TestApp</string>", "<integer>42</integer>");
        bundle.WritePackage([Entry.File("Contents/MacOS/42", "entry", 0x1ed), Entry.File("Contents/Info.plist", invalid)]);
        (await bundle.Prepare()).Fails();
        bundle.AssertOld();

        bundle.Package(Entry.File("Contents/MacOS/42", "entry", 0x1ed));
        (await bundle.Prepare()).Success();
        File.WriteAllText(Path.Combine(bundle.Operation.Staging, "Contents", "Info.plist"), invalid);
        // 同步指纹以单独验证 apply 的 bundle 检查，避免提前被普通篡改检测拦下。
        var path = bundle.Operation.File("prepared.json");
        var prepared = HelperProtocol.Read(path, HelperJsonContext.Default.Prepared);
        HelperProtocol.Write(path, prepared with { Fingerprint = FileTransaction.Fingerprint(bundle.Operation.Staging) },
            HelperJsonContext.Default.Prepared);
        (await bundle.Apply()).Fails();
        bundle.AssertOld();
    }
}
