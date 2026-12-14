using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Vernext;
using Vernext.Directory;
using IO = System.IO.Directory;

namespace Vernext.DirectoryExecutorProbe;

/// <summary>
/// 使用公开 SDK 在隔离目录验证目录更新、helper 交接、恢复与真实重启。
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// 当前平台交付的 helper 文件名。
    /// </summary>
    private static string HelperName => OperatingSystem.IsWindows() ? "Vernext.Directory.Helper.exe" : "Vernext.Directory.Helper";
    /// <summary>
    /// 为 macOS 验收目标添加 .app 后缀，其他平台保留普通目录名。
    /// </summary>
    private static string InstallName(string name) => OperatingSystem.IsMacOS() ? name + ".app" : name;
    /// <summary>
    /// 取得隔离目标的可执行文件目录，兼容 macOS bundle 布局。
    /// </summary>
    private static string ExecutablesDirectory(string target) => OperatingSystem.IsMacOS() ? Path.Combine(target, "Contents", "MacOS") : target;

    /// <summary>
    /// 定位已知隔离目标的事务记录，供验收断言使用。
    /// </summary>
    private static string TransactionDirectory(string target) => OperatingSystem.IsMacOS()
        ? Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.vernext-update")
        : Path.Combine(target, ".vernext");
    /// <summary>
    /// 分派独立检查、安装子进程及恢复模式，并以退出码报告验收结果。
    /// </summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--runtime-info"])
            {
                using var writer = new Utf8JsonWriter(Console.OpenStandardOutput());
                WriteRuntimeInfo(writer);
                writer.WriteEndObject();
                writer.Flush();
                Console.WriteLine();
                return 0;
            }
            if (args is ["--headless-upgrade", var feedUrl, var installDir, var evidenceDir])
            {
                return await RunHeadlessUpgradeAsync(feedUrl, installDir, evidenceDir).ConfigureAwait(false);
            }
            if (args is ["--licenses", var output])
            {
                await File.WriteAllTextAsync(output, VernextLicenses.GetText());
                return 0;
            }
            if (args is ["--verify-default-helper" or "--verify-helper", var reference, var expectedHash])
            {
                var target = Path.Combine(reference, InstallName("multi-file"));
                IO.CreateDirectory(target);
                var archivePath = Path.Combine(reference, "multi-file.zip");
                using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                    await WriteTestApplicationAsync(zip);
                using var file = UpdateFile.FromFile(archivePath);
                var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target });
                await using var handoff = await executor.PrepareAsync(new VerifiedUpdateFile(new UpdateCandidate("2.0"), file));
                var work = IO.EnumerateDirectories(TransactionDirectory(target)).Single();
                Require(await HashFileAsync(Path.Combine(work, HelperName)) == expectedHash, "Wrong default helper bytes.");
                if (args[0] == "--verify-default-helper")
                {
                    foreach (var mode in new[] { "dotnet-restart", "dotnet-no-restart" })
                        await RunInstalledApplicationAsync(Path.Combine(reference, mode), Path.Combine(reference, HelperName), mode);
                }
                return 0;
            }

            if (args is ["--interrupt-download", var downloads, var archiveFile])
            {
                using var http = new HttpClient(new FeedHandler(await File.ReadAllBytesAsync(archiveFile)));
                using var downloader = new UpdateFileDownloader(http, downloads);
                var candidate = await CreateCandidateAsync(archiveFile, new Uri("https://download.test/archive"));
                using var interrupted = await downloader.GetFileAsync(candidate, new InlineProgress(p => { if (p.CompletedBytes > 0) Environment.Exit(0); }));
                return 1;
            }
            if (args is ["--interrupt-preparation", var earlyTarget, var earlyHelper, var archiveInput])
            {
                var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = earlyTarget, HelperPath = earlyHelper });
                using var file = UpdateFile.FromFile(archiveInput);
                await using var interrupted = await executor.PrepareAsync(new VerifiedUpdateFile(new UpdateCandidate("2.0"), file),
                    new InlineProgress(_ => Environment.Exit(0)));
                return 1;
            }
            if (args is ["--leave-prepared", var abandonedTarget, var abandonedHelper, var input])
            {
                var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = abandonedTarget, HelperPath = abandonedHelper });
                using var file = UpdateFile.FromFile(input);
                var operation = await executor.PrepareAsync(new VerifiedUpdateFile(new UpdateCandidate("2.0"), file));
                // 进程结束而未提交或释放，验证操作所有权随进程消失。
                GC.KeepAlive(operation);
                return 0;
            }

            if (args is ["--cache-tests", var cacheRoot])
            {
                await CheckCacheAsync(Path.GetFullPath(cacheRoot));
                return 0;
            }
            if (args is ["--cache-worker", var cacheDirectory, var cacheUrl, var cacheHash, var cacheMode, var ready])
            {
                await CacheWorkerAsync(cacheDirectory, cacheUrl, cacheHash, cacheMode, ready);
                return 0;
            }
            if (args is ["--check-only"])
            {
                await CheckFeedAsync().ConfigureAwait(false);
                await CheckChannelsAsync().ConfigureAwait(false);
                await CheckManagerAsync().ConfigureAwait(false);
                return 0;
            }

            if (args is ["--acquire-lease", var leaseTarget])
            {
                var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = leaseTarget });
                using var lease = executor.AcquireApplicationLock();
                return 0;
            }

            if (args.Length == 4 && args[0] == "--source-fixtures")
            {
                await RunSelfTestAsync(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]), fixturesOnly: true);
                return 0;
            }

            if (args.Length is >= 1 and <= 4 && args[0] == "--self-test")
            {
                var helper = args.Length >= 2 ? Path.GetFullPath(args[1])
                    : Path.Combine(AppContext.BaseDirectory, HelperName);
                await RunSelfTestAsync(helper, args.Length >= 3 ? Path.GetFullPath(args[2]) : helper,
                    args.Length == 4 ? Path.GetFullPath(args[3]) : null).ConfigureAwait(false);
                return 0;
            }

            if (args is ["--prepare-after-recovery", var recoveryTarget, var recoveryHelper, var archive])
            {
                var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = recoveryTarget, HelperPath = recoveryHelper });
                using var file = UpdateFile.FromFile(archive);
                var verified = await new Sha256Verifier().VerifyAsync(await CreateCandidateAsync(archive), file);
                await using var handoff = await executor.PrepareAsync(verified);
                Require(!File.Exists(Path.Combine(TransactionDirectory(recoveryTarget), "current.json")),
                    "Preparation did not recover the previous transaction.");
                return 0;
            }

            if (args.Length == 3 && args[0] == "--worker")
            {
                await RunWorkerAsync(Path.GetFullPath(args[1]), args[2]).ConfigureAwait(false);
                return 0;
            }

            if (args is ["--version"])
            {
                Console.WriteLine(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "version.txt")).ConfigureAwait(false));
                return 0;
            }

            if (args is ["--restarted", var marker])
            {
                // 标记出现时内容必须已写完，避免 Windows 读取撞上尚未关闭的写入句柄。
                await File.WriteAllTextAsync(marker + ".tmp", await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "version.txt"))).ConfigureAwait(false);
                File.Move(marker + ".tmp", marker);
                return 0;
            }

            Console.Error.WriteLine("Usage: <probe> --self-test [helper-path] [retained-helper-path] [unresponsive-helper-path] | --check-only | --runtime-info | --headless-upgrade <feedUrl> <installDir> <evidenceDir>");
            return 64;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>
    /// 写入运行时证据的公共字段，供调用方按模式补充字段并结束 JSON 对象。
    /// </summary>
    private static void WriteRuntimeInfo(Utf8JsonWriter writer)
    {
#if NET11_0
        const string targetFramework = "net11.0";
#elif NET10_0
        const string targetFramework = "net10.0";
#elif NET8_0
        const string targetFramework = "net8.0";
#else
#error Unsupported probe target framework.
#endif
        writer.WriteStartObject();
        writer.WriteString("targetFramework", targetFramework);
        writer.WriteString("frameworkDescription", RuntimeInformation.FrameworkDescription);
        writer.WriteString("runtimeIdentifier", RuntimeInformation.RuntimeIdentifier);
        writer.WriteString("processArchitecture", RuntimeInformation.ProcessArchitecture.ToString());
        writer.WriteBoolean("isDynamicCodeSupported", RuntimeFeature.IsDynamicCodeSupported);
        writer.WriteString("processPath", Environment.ProcessPath);
        writer.WriteString("appVersion", ProbeAppVersion);
    }

    /// <summary>
    /// 原子写入当前进程快照，记录实际载入的程序集简单名称。
    /// </summary>
    private static void WriteUpgradeRuntimeInfo(string path)
    {
        using (var output = File.Create(path + ".tmp"))
        using (var writer = new Utf8JsonWriter(output))
        {
            WriteRuntimeInfo(writer);
            writer.WriteNumber("processId", Environment.ProcessId);
            writer.WriteStartArray("loadedAssemblies");
            foreach (var name in AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName().Name)
                         .OrderBy(name => name, StringComparer.Ordinal))
                writer.WriteStringValue(name);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        File.Move(path + ".tmp", path);
    }

    /// <summary>
    /// 在旧版 JIT 探针中载入独立的测试程序集，供进程快照记录。
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only the old JIT test probe loads this fixture, and no members are invoked.")]
    private static void LoadLegacyUpgradeAssembly(string install)
    {
        var legacyAssembly = Path.Combine(install, "Vernext.LegacyOnly.dll");
        if (RuntimeFeature.IsDynamicCodeSupported && File.Exists(legacyAssembly))
            AssemblyLoadContext.Default.LoadFromAssemblyPath(legacyAssembly);
    }

    /// <summary>
    /// 通过真实更新源准备并提交安装，重启后验证版本、保留内容和更新状态。
    /// </summary>
    private static async Task<int> RunHeadlessUpgradeAsync(string feedUrl, string installDir, string evidenceDir)
    {
        var evidence = Path.GetFullPath(evidenceDir);
        IO.CreateDirectory(evidence);
        try
        {
            var install = Path.GetFullPath(installDir);
            var options = new UpdateOptions
            {
                TargetDirectory = install,
                DownloadDirectory = Path.Combine(evidence, "downloads"),
                PreservePaths = ["settings.txt", "logs/"],
                RestartArguments = ["--headless-upgrade", feedUrl, install, evidence]
            };
            var oldRuntime = Path.Combine(evidence, "old-runtime.json");
            var restarted = File.Exists(oldRuntime);
            Require(ProbeAppVersion == (restarted ? "2.0.0" : "1.0.0"), $"Unexpected upgrade process version: {ProbeAppVersion}.");
            if (!restarted)
            {
                LoadLegacyUpgradeAssembly(install);
                WriteUpgradeRuntimeInfo(oldRuntime);
            }

            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
            {
                var token = timeout.Token;
                var executor = new DirectoryUpdateExecutor(options);
                using var lease = executor.AcquireCurrentApplicationLock();
                Require(lease is not null, "The probe must hold its installation lease.");
                using var manager = UpdateManager.Create(new Uri(feedUrl), options, executor: executor);
                Require(manager.CurrentVersion == ProbeAppVersion, "The updater and probe disagree on the current version.");
                var check = await manager.CheckAsync(token).ConfigureAwait(false);
                var settings = Path.Combine(install, "settings.txt");
                if (restarted)
                {
                    var log = Path.Combine(install, "logs", "keep.txt");
                    Require(File.Exists(Path.Combine(evidence, "committed.txt")), "The old process did not record an accepted handoff.");
                    Require(check is { Status: UpdateCheckStatus.Current, Update: null }, "The restarted probe still selects an update.");
                    Require(await File.ReadAllTextAsync(settings, token) == "original local settings" &&
                        await File.ReadAllTextAsync(log, token) == "keep log", "The update changed protected local files.");
                    WriteUpgradeRuntimeInfo(Path.Combine(evidence, "new-runtime.json"));
                }
                else
                {
                    var candidate = check.Update ?? throw new InvalidOperationException("Expected a 2.0.0 update.");
                    Require(candidate.Version == "2.0.0", $"Unexpected available version: {candidate.Version}.");
                    await using (var vetoed = await manager.DownloadAndPrepareAsync(candidate, cancellationToken: token).ConfigureAwait(false))
                    {
                        // 否决退出时保留准备结果。调用方随后显式取消，才放弃这次准备。
                        var work = TransactionDirectory(install);
                        var prepared = IO.EnumerateDirectories(work).Single(path => File.Exists(Path.Combine(path, "prepared.json")));
                        var declined = await CommitOnApprovedExitAsync(vetoed, shutdownApproved: false, token).ConfigureAwait(false);
                        Require(declined is null && vetoed.CanRestart && !File.Exists(Path.Combine(prepared, "started.json")) &&
                            await File.ReadAllTextAsync(settings, token) == "original local settings",
                            "The close veto did not leave a ready, unsubmitted update.");
                        Require((await vetoed.CancelAsync(token).ConfigureAwait(false)).Status == UpdateResultStatus.Cancelled &&
                            !File.Exists(Path.Combine(prepared, "prepared.json")), "Cancellation did not discard the prepared update.");
                    }

                    await using var handoff = await manager.DownloadAndPrepareAsync(candidate, cancellationToken: token).ConfigureAwait(false);
                    Require(handoff.CanRestart, "The second preparation did not bind a restart entry.");
                    var commit = await CommitOnApprovedExitAsync(handoff, shutdownApproved: true, token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("Approved exit did not submit the update.");
                    Require(commit.Status == UpdateResultStatus.Started, $"Handoff returned {commit.Status}: {commit.Diagnostic}");
                    await File.WriteAllTextAsync(Path.Combine(evidence, "committed.txt"), commit.Status.ToString()).ConfigureAwait(false);
                    return 0;
                }
            }

            var passed = Path.Combine(evidence, "passed.txt");
            await File.WriteAllTextAsync(passed + ".tmp", ProbeAppVersion).ConfigureAwait(false);
            File.Move(passed + ".tmp", passed);
            return 0;
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(Path.Combine(evidence, "failed.txt"), error.ToString()).ConfigureAwait(false);
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>
    /// 只在无界面应用批准退出后提交，关闭否决时由调用方继续持有 handoff。
    /// </summary>
    private static async Task<UpdateResult?> CommitOnApprovedExitAsync(IUpdateHandoff handoff, bool shutdownApproved, CancellationToken token)
    {
        if (!shutdownApproved) return null;
        return await handoff.CommitAsync(restart: true, cancellationToken: token).ConfigureAwait(false);
    }

    /// <summary>
    /// 建立隔离根目录并执行选定检查；全部通过后清理，失败时保留磁盘证据。
    /// </summary>
    private static async Task RunSelfTestAsync(string helperPath, string retainedHelperPath, string? unresponsiveHelperPath, bool fixturesOnly = false)
    {
        Require(File.Exists(helperPath), $"The helper was not published: {helperPath}");
        var root = Path.Combine(Path.GetTempPath(), $"vernext-probe-{Guid.NewGuid():N}");
        IO.CreateDirectory(root);
        var passed = false;
        try
        {
            using (var archive = ZipFile.Open(Path.Combine(root, "small.zip"), ZipArchiveMode.Create))
                await WriteTestApplicationAsync(archive).ConfigureAwait(false);
            if (!fixturesOnly)
            {
                await CheckFeedAsync().ConfigureAwait(false);
                await CheckChannelsAsync().ConfigureAwait(false);
                await CheckManagerAsync().ConfigureAwait(false);
                await RunInputValidationAsync(root, helperPath).ConfigureAwait(false);
                await CheckArchiveLifetimeAsync(root, helperPath);
                CheckCurrentApplicationLease(root);
                await CheckApplicationLeaseAsync(root, helperPath).ConfigureAwait(false);
                await CheckCompletedCleanupAsync(root, helperPath);
                await CheckTerminalCleanupAsync(root, helperPath);
            }
            await CheckDirectoryCleanupDiagnosticsAsync(root, helperPath, fixturesOnly ? unresponsiveHelperPath : null).ConfigureAwait(false);
            await RunHelperValidationAsync(root, helperPath, retainedHelperPath).ConfigureAwait(false);
            if (unresponsiveHelperPath is not null)
                await CheckUnacknowledgedHandoffAsync(root, unresponsiveHelperPath).ConfigureAwait(false);
            if (!fixturesOnly)
                foreach (var mode in new[] { "local", "download", "di", "no-restart" })
                    await RunInstalledApplicationAsync(Path.Combine(root, mode), helperPath, mode).ConfigureAwait(false);

            passed = true;
            Console.WriteLine(fixturesOnly ? "Passed: signed helper fixtures, retained recovery and unacknowledged handoff."
                : "Passed: signed feed and version selection, HTTP/local ZIP, verification, cancellation, parent exit, replacement, automatic restart and transaction cleanup.");
        }
        finally
        {
            if (passed)
            {
                await CleanupAsync(root).ConfigureAwait(false);
            }
            else
            {
                Console.Error.WriteLine($"Probe evidence retained at: {root}");
            }
        }
    }

    /// <summary>
    /// 验证多个应用进程可共持共享租约，无事务的恢复不争用应用运行锁。
    /// </summary>
    private static void CheckCurrentApplicationLease(string root)
    {
        // 包探针直接发布在平面目录；完整 macOS bundle 在安装子进程中验证。
        using var defaultLease = new DirectoryUpdateExecutor().AcquireCurrentApplicationLock();
        if (OperatingSystem.IsMacOS())
            Require(defaultLease is null, "A flat macOS output was treated as a bundle.");
        else
        {
            Require(defaultLease is not null, "The default application location did not provide a lease.");
            using var explicitLease = new DirectoryUpdateExecutor(new UpdateOptions
                { TargetDirectory = Path.Combine(AppContext.BaseDirectory, ".") }).AcquireCurrentApplicationLock();
            Require(explicitLease is not null, "The explicit current directory did not provide a lease.");
        }

        var target = Path.Combine(root, InstallName("Another installation"));
        IO.CreateDirectory(target);
        var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target });
        try
        {
            using var foreignLease = executor.AcquireCurrentApplicationLock();
            throw new InvalidOperationException("A different installation was accepted as the current application.");
        }
        catch (ArgumentException error) when (error.ParamName == nameof(UpdateOptions.TargetDirectory))
        {
            Require(!IO.Exists(TransactionDirectory(target)), "Rejecting the target created foreign transaction state.");
        }
    }

    private static async Task CheckApplicationLeaseAsync(string root, string helperPath)
    {
        var target = Path.Combine(root, InstallName("leases"));
        IO.CreateDirectory(target);
        var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = helperPath });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (var round = 0; round < 2; round++)
        {
            // .NET 8 消费进程验证 SDK 共享租约，并与实际 helper 的独占租约交互。
            using (executor.AcquireApplicationLock())
            {
                using var application = StartApplication(AppContext.BaseDirectory, root, "--acquire-lease", target);
                await WaitForExitAsync(application, timeout.Token);
                Require(application.ExitCode == 0, "SDK application leases must coexist across processes.");
                await RecoverWithHelperAsync(expectedExit: 0);
            }
            await RecoverWithHelperAsync(expectedExit: 0);
        }
        Console.WriteLine("Leases: SDK applications coexist; recovery without a transaction is a no-op.");

        // 没有 journal 时不需要安装锁，不能因其他应用正在运行而虚报恢复失败。
        async Task RecoverWithHelperAsync(int expectedExit)
        {
            var start = new ProcessStartInfo(helperPath) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { "recover", "--install", target }) start.ArgumentList.Add(argument);
            using var helper = Process.Start(start) ?? throw new IOException("Cannot start helper lease check.");
            await WaitForExitAsync(helper, timeout.Token);
            Require(helper.ExitCode == expectedExit, $"Unexpected helper lease exit: {helper.ExitCode}.");
        }
    }

    /// <summary>
    /// 复制探针为可安装应用，验证真实进程退出后的更新、数据保留、删除和新版本重启。
    /// </summary>
    private static async Task RunInstalledApplicationAsync(string root, string helperPath, string mode)
    {
        var hosted = mode is "dotnet-restart" or "dotnet-no-restart";
        var restart = mode is not ("no-restart" or "dotnet-no-restart");
        var target = Path.Combine(root, InstallName("Probe App 中文"));
        var binaries = ExecutablesDirectory(target);
        IO.CreateDirectory(binaries);
        foreach (var file in IO.EnumerateFiles(AppContext.BaseDirectory))
        {
            if (!file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(file) != HelperName + ".sig")
            {
                File.Copy(file, Path.Combine(binaries, Path.GetFileName(file)));
            }
        }
        if (!OperatingSystem.IsWindows()) File.Copy(helperPath, Path.Combine(binaries, HelperName), overwrite: true);
        var resources = OperatingSystem.IsMacOS() ? Path.Combine(target, "Contents", "Resources") : binaries;
        IO.CreateDirectory(resources);
        if (!OperatingSystem.IsWindows()) File.Copy(helperPath + ".sig", Path.Combine(resources, HelperName + ".sig"), overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(binaries, "version.txt"), "old").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(binaries, "OldPlugin.dll"), "remove with old version").ConfigureAwait(false);
        var data = OperatingSystem.IsMacOS() ? Path.Combine(root, "user-data") : target;
        IO.CreateDirectory(Path.Combine(data, "logs"));
        await File.WriteAllTextAsync(Path.Combine(data, "logs/app.log"), "keep log").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(data, "settings.json"), "local settings").ConfigureAwait(false);

        if (OperatingSystem.IsMacOS())
        {
            var executable = Assembly.GetEntryAssembly()!.GetName().Name;
            await File.WriteAllTextAsync(Path.Combine(target, "Contents", "Info.plist"), $$"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                <key>CFBundleExecutable</key><string>{{executable}}</string>
                <key>CFBundleIdentifier</key><string>org.vernext.probe.{{Guid.NewGuid():N}}</string>
                <key>CFBundlePackageType</key><string>APPL</string>
                <key>CFBundleVersion</key><string>1.0</string>
                <key>LSUIElement</key><true/>
                </dict></plist>
                """).ConfigureAwait(false);
        }

        var archivePath = Path.Combine(root, "update.archive");
        var files = IO.EnumerateFiles(target, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) is not ("version.txt" or "OldPlugin.dll" or "settings.json"))
            .Select(file => (Path: file, Name: Path.GetRelativePath(target, file).Replace('\\', '/')))
            .Where(file => !file.Name.StartsWith("logs/", StringComparison.Ordinal))
            .ToArray();
        Require(!files.Any(file => file.Name.StartsWith(".vernext/", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(file.Path).StartsWith("Vernext.", StringComparison.Ordinal) &&
            (file.Name.Contains("Notices") || file.Name.Contains("LICENSE")) ||
            OperatingSystem.IsWindows() && Path.GetFileName(file.Path).StartsWith(HelperName, StringComparison.OrdinalIgnoreCase)),
            "The final update archive contains transaction files or loose Vernext assets.");

        var prefix = OperatingSystem.IsMacOS() ? "Contents/MacOS/" : "";
        var additions = new List<(string Name, string Content)>
        {
            (prefix + "version.txt", "new"),
            (prefix + "assets/message.txt", "new asset")
        };
        if (!OperatingSystem.IsMacOS() && !hosted)
        {
            additions.Add(("settings.json", "package settings"));
            additions.Add(("initial.json", "first value"));
        }

        if (mode == "dotnet-no-restart")
        {
            await using var output = File.Create(archivePath);
            await using var gzip = new GZipStream(output, CompressionLevel.Fastest);
            await using var archive = new TarWriter(gzip, TarEntryFormat.Pax);
            foreach (var file in files) await archive.WriteEntryAsync(file.Path, file.Name);
            foreach (var (name, value) in additions)
            {
                using var content = new MemoryStream(Encoding.UTF8.GetBytes(value));
                await archive.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = content });
            }
        }
        else
        {
            using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
            foreach (var file in files)
            {
                var entry = archive.CreateEntryFromFile(file.Path, file.Name, CompressionLevel.Fastest);
                if (!OperatingSystem.IsWindows())
                    entry.ExternalAttributes = ((int)File.GetUnixFileMode(file.Path) | 0x8000) << 16;
            }
            foreach (var (name, value) in additions) await WriteEntryAsync(archive, name, value);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using (var worker = StartApplication(binaries, root, "--worker", root, mode))
        {
            await WaitForExitAsync(worker, timeout.Token).ConfigureAwait(false);
            Require(worker.ExitCode == 0, $"The {mode} worker failed: {worker.ExitCode}.");
        }

        // 在目标外读取持久结果，避免探针自己的读取句柄占用待更新文件。
        var operation = IO.EnumerateDirectories(TransactionDirectory(target)).Single();
        JsonElement? result;
        do
        {
            result = ReadOperationResult(operation);
            if (result is null || result.Value.GetProperty("restart").GetString() == "requested")
                await Task.Delay(25, timeout.Token).ConfigureAwait(false);
        } while (result is null || result.Value.GetProperty("restart").GetString() == "requested");
        Require(result.Value.GetProperty("installation").GetString() == "installed" &&
            result.Value.GetProperty("restart").GetString() == (restart ? "started" : "notRequested"),
            $"Unexpected operation result: {result}");
        Require(File.Exists(Path.Combine(operation, "helper.log")), "Native helper log was lost during cleanup.");
        Require(await File.ReadAllTextAsync(Path.Combine(binaries, "version.txt"), timeout.Token).ConfigureAwait(false) == "new", "New version was not installed.");
        Require(File.Exists(Path.Combine(binaries, "OldPlugin.dll")) != OperatingSystem.IsMacOS(), "An unlisted plugin was handled incorrectly.");
        Require(await File.ReadAllTextAsync(Path.Combine(data, "settings.json"), timeout.Token).ConfigureAwait(false) == "latest settings", "Local settings were overwritten.");
        Require(await File.ReadAllTextAsync(Path.Combine(data, "logs/app.log"), timeout.Token).ConfigureAwait(false) == "keep log", "An unlisted log was modified.");
        if (!OperatingSystem.IsMacOS() && !hosted)
            Require(await File.ReadAllTextAsync(Path.Combine(target, "initial.json"), timeout.Token).ConfigureAwait(false) == "first value", "A missing preserved file was not initialized.");
        Require(File.Exists(Path.Combine(binaries, "assets/message.txt")), "The new asset was not installed.");
        var restarted = Path.Combine(root, "restarted.txt");
        if (!restart)
            Require(!File.Exists(restarted), "Installation unexpectedly restarted the application.");
        else
        {
            while (!File.Exists(restarted)) await Task.Delay(25, timeout.Token).ConfigureAwait(false);
            Require(await File.ReadAllTextAsync(restarted, timeout.Token).ConfigureAwait(false) == "new", "Helper did not restart the new application.");
        }

        using var updated = StartApplication(binaries, root, "--version");
        var version = await updated.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
        await WaitForExitAsync(updated, timeout.Token).ConfigureAwait(false);
        Require(updated.ExitCode == 0 && version.Trim() == "new", "The installed application could not start as the new version.");
        var noticesPath = Path.Combine(root, "installed-notices.txt");
        using var notices = StartApplication(binaries, root, "--licenses", noticesPath);
        await WaitForExitAsync(notices, timeout.Token);
        Require(notices.ExitCode == 0 && await File.ReadAllTextAsync(noticesPath, timeout.Token) == VernextLicenses.GetText(),
            "The installed executable did not return the complete offline notices.");
        Console.WriteLine($"{mode}: installation, restart choice, manual launch and installed offline notices verified.");
    }

    /// <summary>
    /// 在待更新应用中通过直接创建或 DI 准备更新，释放创建方后仍能独立提交并正常退出。
    /// </summary>
    /// <param name="root">本轮隔离安装、归档和重启证据所在目录。</param>
    /// <param name="mode">指定来源、宿主与重启场景。</param>
    private static async Task RunWorkerAsync(string root, string mode)
    {
        var hosted = mode is "dotnet-restart" or "dotnet-no-restart";
        var download = mode is "download" or "di" or "dotnet-no-restart";
        var restart = mode is not ("no-restart" or "dotnet-no-restart");
        var target = Path.Combine(root, InstallName("Probe App 中文"));
        var archivePath = Path.Combine(root, "update.archive");
        using var client = new HttpClient(new FeedHandler(await File.ReadAllBytesAsync(archivePath)));
        if (hosted)
            Require(string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase),
                "The hosted upgrade probe must run through dotnet.");

        var restartArguments = new[] { "--restarted", Path.Combine(root, "restarted.txt") };
        var options = mode switch
        {
            "dotnet-restart" => new UpdateOptions
            {
                RestartEntryPoint = Path.GetRelativePath(target, Path.Combine(ExecutablesDirectory(target),
                    Assembly.GetEntryAssembly()!.GetName().Name + (OperatingSystem.IsWindows() ? ".exe" : ""))).Replace('\\', '/'),
                RestartArguments = restartArguments
            },
            "dotnet-no-restart" => new UpdateOptions { MaxExpandedBytes = 32L * 1024 * 1024 },
            _ => new UpdateOptions
            {
                PreservePaths = OperatingSystem.IsMacOS() ? [] : ["settings.json", "initial.json"],
                RestartArguments = restartArguments
            }
        };
        var candidate = await CreateCandidateAsync(archivePath, new Uri("http://download.test/package"));
        using var container = mode is "di" or "dotnet-no-restart"
            ? new ServiceCollection().AddVernext(options)
                .AddSingleton<IUpdateChecker>(new FixedChecker(candidate))
                .AddSingleton<IUpdateFileProvider>(_ => new UpdateFileDownloader(client, Path.Combine(root, "downloads")))
                .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true })
            : null;
        var executor = container?.GetRequiredService<DirectoryUpdateExecutor>() ??
            (mode == "dotnet-restart" ? null : new DirectoryUpdateExecutor(options));
        using var running = executor?.AcquireCurrentApplicationLock();
        Require(executor is null || running is not null, "The running installation did not provide a shared lease.");
        using var downloader = download && container is null ? new UpdateFileDownloader(client, Path.Combine(root, "downloads")) : null;
        using var updater = container?.GetRequiredService<IUpdateManager>() ??
            UpdateManager.Create(new FixedChecker(candidate), options, executor: executor,
                fileProvider: download ? downloader : new LocalFileProvider(archivePath, deleteOnDispose: true));
        var selected = (await updater.CheckAsync()).Update ?? throw new InvalidOperationException("No selected update.");
        var handoff = await updater.DownloadAndPrepareAsync(selected);
        Require(handoff.CanRestart == (mode != "dotnet-no-restart"), "Prepared restart capability does not match the plan.");
        if (download)
        {
            Require(await updater.ClearDownloadCacheAsync() is { DeletedBytes: > 0, Errors.Count: 0 } &&
                await updater.GetDownloadCacheInfoAsync() is { TotalBytes: 0 }, "Prepared cache could not be cleared before installation.");
        }
        // 创建方和容器先结束；独立 handoff 仍可提交，运行租约由外层入口继续持有。
        updater.Dispose();
        container?.Dispose();
        downloader?.Dispose();
        client.Dispose();
        var operation = IO.EnumerateDirectories(TransactionDirectory(target)).Single();
        var planPath = Path.Combine(operation, "plan.json");
        var planBefore = await File.ReadAllBytesAsync(planPath);

        await using (handoff.ConfigureAwait(false))
        {
            if (!download)
            {
                Require(!File.Exists(archivePath), "The owned archive was not released before commit.");
            }
            if (mode == "dotnet-no-restart")
            {
                using var plan = JsonDocument.Parse(planBefore);
                var package = plan.RootElement.GetProperty("package");
                Require(package.GetProperty("format").GetString() == "tar.gz" &&
                    package.GetProperty("maxExpandedBytes").GetInt64() == options.MaxExpandedBytes,
                    "Changing the expansion limit did not preserve automatic archive recognition.");
                await AssertThrowsAsync<InvalidOperationException>(() => handoff.CommitAsync(restart: true));
            }
            var data = OperatingSystem.IsMacOS() ? Path.Combine(root, "user-data") : target;
            await File.WriteAllTextAsync(Path.Combine(data, "settings.json"), "latest settings").ConfigureAwait(false);
            var result = await handoff.CommitAsync(restart).ConfigureAwait(false);
            Require(result.Status == UpdateResultStatus.Started, $"Handoff returned {result.Status}: {result.Diagnostic}");
            var planAfter = await File.ReadAllBytesAsync(planPath);
            Require(planBefore.SequenceEqual(planAfter), "Commit changed the prepared plan.");
            Require(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "version.txt")).ConfigureAwait(false) == "old",
                "The helper changed the installation before its parent exited.");
        }
    }

    /// <summary>
    /// 验证下载完整性、自定义摘要、缺失 helper、篡改、取消与临时目录清理。
    /// </summary>
    private static async Task RunInputValidationAsync(string root, string helperPath)
    {
        var target = Path.Combine(root, InstallName("validation"));
        IO.CreateDirectory(target);
        var work = TransactionDirectory(target);
        var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = helperPath });
        var archivePath = Path.Combine(root, "small.zip");
        // 小于 FileStream 缓冲区的响应也必须在交出更新文件前完全写入。
        await using (var downloaded = await DownloadAndPrepareAsync(executor, archivePath, Path.Combine(root, "downloads")).ConfigureAwait(false))
        {
            Require((await downloaded.CancelAsync().ConfigureAwait(false)).Status == UpdateResultStatus.Cancelled, "Prepared download could not be cancelled.");
        }

        using var file = UpdateFile.FromFile(archivePath);
        var invalidCandidate = new UpdateCandidate("2.0", new UpdateArtifact(sha256: new string('0', 64)));
        await AssertThrowsAsync<UpdateFileIntegrityException>(() => new Sha256Verifier().VerifyAsync(invalidCandidate, file)).ConfigureAwait(false);

        // 自有验证器可以提供摘要证据，不必重复填入候选元数据。
        var evidence = new VerifiedUpdateFile(new UpdateCandidate("custom-version"), file, await HashFileAsync(archivePath).ConfigureAwait(false));
        using (var custom = UpdateManager.Create(new FixedChecker(evidence.Candidate),
            new UpdateOptions { CurrentVersion = "custom-old" }, new LocalFileProvider(archivePath),
            new EvidenceVerifier(evidence.Sha256!), executor))
        {
            var selected = (await custom.CheckAsync()).Update ?? throw new InvalidOperationException("Custom source was ignored.");
            await using var prepared = await custom.DownloadAndPrepareAsync(selected);
        }
        var missingHelper = new DirectoryUpdateExecutor(new UpdateOptions
        {
            TargetDirectory = target,
            HelperPath = Path.Combine(root, "missing-helper")
        });
        await AssertThrowsAsync<FileNotFoundException>(() => missingHelper.PrepareAsync(evidence)).ConfigureAwait(false);
        var preparationProgress = new List<UpdateProgress>();
        await using (var handoff = await executor.PrepareAsync(evidence, new InlineProgress(preparationProgress.Add)).ConfigureAwait(false))
        {
            Require(preparationProgress.Count > 0 && preparationProgress.All(p =>
                p.Stage == UpdateProgressStage.Preparing && p.TotalBytes is null), "Preparation must remain indeterminate until it returns.");
            Require((await handoff.CancelAsync().ConfigureAwait(false)).Status == UpdateResultStatus.Cancelled, "Custom verification could not prepare an update.");
        }

        using (var client = new HttpClient(new FeedHandler(await File.ReadAllBytesAsync(archivePath))))
        {
            var candidate = await CreateCandidateAsync(archivePath, new Uri("http://download.test/package.zip"));
            string temporaryPath;
            using var downloader = new UpdateFileDownloader(client, Path.Combine(root, "input-downloads"));
            using (var downloaded = await downloader.GetFileAsync(candidate))
            {
                temporaryPath = downloaded.FilePath;
                Require(await HashFileAsync(temporaryPath) == candidate.Artifact!.Sha256, "Default download was not complete.");
            }
            Require(File.Exists(temporaryPath) && await downloader.GetDownloadCacheInfoAsync() is { InUseBytes: 0 },
                "Default download did not retain idle cached bytes.");
            using var downloading = UpdateManager.Create(new FixedChecker(candidate), fileProvider: downloader, executor: executor);
            await using var prepared = await downloading.DownloadAndPrepareAsync(candidate);
            using var limitedDownloader = new UpdateFileDownloader(client, maxBytes: 1);
            using var limited = UpdateManager.Create(new FixedChecker(candidate), fileProvider: limitedDownloader, executor: executor);
            await AssertThrowsAsync<InvalidDataException>(() => limited.DownloadAndPrepareAsync(candidate));
        }

        var changed = await File.ReadAllBytesAsync(archivePath).ConfigureAwait(false);
        changed[^1] ^= 1;
        await File.WriteAllBytesAsync(archivePath, changed).ConfigureAwait(false);
        await AssertThrowsAsync<InvalidDataException>(() => executor.PrepareAsync(evidence)).ConfigureAwait(false);
        changed[^1] ^= 1;
        await File.WriteAllBytesAsync(archivePath, changed).ConfigureAwait(false);
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            await AssertThrowsAsync<OperationCanceledException>(() => executor.PrepareAsync(evidence, cancellationToken: cancellation.Token)).ConfigureAwait(false);
        }
        RequireNoPreparedOperations(work, "Cancelled or failed preparation left an operation behind.");

        if (OperatingSystem.IsWindows())
        {
            await using var prepared = await executor.PrepareAsync(evidence).ConfigureAwait(false);
            var operation = IO.EnumerateDirectories(work).Single();
            Task<UpdateResult> cancelling;
            using (var occupied = new FileStream(Path.Combine(operation, HelperName), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                cancelling = prepared.CancelAsync();
                Require(!cancelling.IsCompleted, "Cleanup did not wait for the temporarily occupied helper.");
            }
            Require((await cancelling.ConfigureAwait(false)).Status == UpdateResultStatus.Cancelled, "Occupied preparation could not be cancelled.");
            RequireNoPreparedOperations(work, "Cleanup did not retry after the helper file was released.");
        }

        // 在 native 解压已开始后取消，验证子进程退出及暂存清理，而不只验证预取消令牌。
        var cancellableArchive = Path.Combine(root, "cancel-preparation.zip");
        using (var archive = ZipFile.Open(cancellableArchive, ZipArchiveMode.Create))
        {
            await WriteTestApplicationAsync(archive).ConfigureAwait(false);
            for (var index = 0; index < 1000; index++)
                await WriteEntryAsync(archive, $"files/{index}.txt", new string('x', 1024)).ConfigureAwait(false);
        }
        using (var cancellableFile = UpdateFile.FromFile(cancellableArchive))
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            var preparing = executor.PrepareAsync(new VerifiedUpdateFile(new UpdateCandidate("cancel-test"), cancellableFile), cancellationToken: cancellation.Token);
            while (!preparing.IsCompleted && !IO.EnumerateDirectories(work).Any(path => File.Exists(Path.Combine(path, "helper.log"))))
                await Task.Delay(1, cancellation.Token).ConfigureAwait(false);
            Require(!preparing.IsCompleted, "Preparation finished before the cancellation scenario started.");
            cancellation.Cancel();
            await AssertThrowsAsync<OperationCanceledException>(() => preparing).ConfigureAwait(false);
        }
        RequireNoPreparedOperations(work, "Native preparation cancellation left a child operation behind.");

        // 与当前操作同名但计划摘要不符，helper 拒绝接管时 SDK 不能复用这份旧结果。
        await using (var handoff = await executor.PrepareAsync(evidence))
        {
            var operation = IO.EnumerateDirectories(work).Single();
            var resultPath = Path.Combine(operation, "result.json");
            var stale = $$"""
                {"schemaVersion":2,"operationId":"{{Path.GetFileName(operation)}}","planSha256":"{{new string('0', 64)}}","targetVersion":"custom-version","installation":"installed","restart":"notRequested","error":null,"warnings":[]}
                """;
            await File.WriteAllTextAsync(resultPath, stale);
            var rejected = await handoff.CommitAsync(restart: false);
            Require(rejected.Status == UpdateResultStatus.Failed && !File.Exists(Path.Combine(operation, "started.json")) &&
                await File.ReadAllTextAsync(resultPath) == stale, "A rejected handoff reused or changed a stale result.");
        }

        Console.WriteLine("Inputs: small HTTP response, digest mismatch, custom evidence, tampering and native preparation cancellation passed.");
    }

    /// <summary>
    /// 断言准备目录已清空；失败时输出有限诊断并尝试普通删除，但仍报告原断言失败。
    /// </summary>
    private static void RequireNoPreparedOperations(string work, string message)
    {
        var remaining = IO.EnumerateDirectories(work).ToArray();
        if (remaining.Length == 0) return;
        foreach (var operation in remaining)
        {
            Console.Error.WriteLine($"Remaining preparation: {operation}");
            foreach (var file in IO.EnumerateFiles(operation, "*", SearchOption.AllDirectories).Take(20))
                Console.Error.WriteLine($"  {Path.GetRelativePath(operation, file)} ({File.GetAttributes(file)})");
            // 失败后只做一次普通删除以记录具体错误；即使重试成功，原断言仍然失败。
            try { IO.Delete(operation, recursive: true); Console.Error.WriteLine("Diagnostic deletion succeeded after the failed cleanup."); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(error); }
        }
        throw new InvalidOperationException(message);
    }

    /// <summary>
    /// 验证 helper 签名及事务副本篡改拒绝，并在缺少分发 helper 时使用保留副本恢复。
    /// </summary>
    private static async Task RunHelperValidationAsync(string root, string helperPath, string retainedHelperPath)
    {
        var target = Path.Combine(root, InstallName("helper-validation"));
        IO.CreateDirectory(target);
        var copiedHelper = Path.Combine(root, HelperName);
        File.Copy(helperPath, copiedHelper);
        var signature = await File.ReadAllBytesAsync(helperPath + ".sig").ConfigureAwait(false);
        var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = copiedHelper });
        var work = TransactionDirectory(target);
        using var file = UpdateFile.FromFile(Path.Combine(root, "small.zip"));
        var verified = new VerifiedUpdateFile(new UpdateCandidate("helper-check"), file);

        await AssertThrowsAsync<FileNotFoundException>(() => executor.PrepareAsync(verified)).ConfigureAwait(false);
        await File.WriteAllBytesAsync(copiedHelper + ".sig", new byte[65]).ConfigureAwait(false);
        await AssertThrowsAsync<CryptographicException>(() => executor.PrepareAsync(verified)).ConfigureAwait(false);
        var original = await File.ReadAllBytesAsync(copiedHelper).ConfigureAwait(false);
        var changed = original.ToArray();
        changed[^1] ^= 1;
        ReplaceHelperBytes(copiedHelper, changed);
        await File.WriteAllBytesAsync(copiedHelper + ".sig", signature).ConfigureAwait(false);
        await AssertThrowsAsync<CryptographicException>(() => executor.PrepareAsync(verified)).ConfigureAwait(false);
        using (var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            await File.WriteAllBytesAsync(copiedHelper + ".sig", wrongKey.SignData(changed, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation)).ConfigureAwait(false);
        }
        await AssertThrowsAsync<CryptographicException>(() => executor.PrepareAsync(verified)).ConfigureAwait(false);
        Require(!IO.EnumerateDirectories(work).Any(), "An untrusted helper left a transaction.");
        ReplaceHelperBytes(copiedHelper, original);
        await File.WriteAllBytesAsync(copiedHelper + ".sig", signature).ConfigureAwait(false);

        // 归档复制时改事务副本，必须在首次启动 prepare 之前被拒绝。
        var tamper = new InlineProgress(_ =>
        {
            var operation = IO.EnumerateDirectories(work).Single();
            ReplaceHelperBytes(Path.Combine(operation, HelperName), changed);
        });
        await AssertThrowsAsync<InvalidDataException>(() => executor.PrepareAsync(verified, tamper)).ConfigureAwait(false);
        await using (var handoff = await executor.PrepareAsync(verified).ConfigureAwait(false))
        {
            var operation = IO.EnumerateDirectories(work).Single();
            ReplaceHelperBytes(Path.Combine(operation, HelperName), changed);
            await File.WriteAllTextAsync(Path.Combine(operation, "helper.sha256"), Convert.ToHexString(SHA256.HashData(changed))).ConfigureAwait(false);
            await AssertThrowsAsync<InvalidDataException>(() => handoff.CommitAsync(restart: false)).ConfigureAwait(false);
        }
        Require(!IO.EnumerateDirectories(work).Any(), "Rejected helper left a prepared transaction.");

        // 保留另一个已签名二进制，构造尚未修改文件的恢复记录；新进程只从磁盘恢复。
        foreach (var automatic in new[] { false, true })
        {
            target = Path.Combine(root, InstallName("retained-" + automatic));
            work = TransactionDirectory(target);
            executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = copiedHelper });
            var targetId = await SeedTargetAsync(root, target, helperPath, file);
            await LeavePreparedAsync(root, target, retainedHelperPath, file.FilePath);
            var operation = IO.EnumerateDirectories(work).Single();
            var helper = Path.Combine(operation, HelperName);
            var retainedBytes = await File.ReadAllBytesAsync(helper).ConfigureAwait(false);
            var retainedHash = await File.ReadAllTextAsync(Path.Combine(operation, "helper.sha256")).ConfigureAwait(false);
            using var prepared = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(operation, "prepared.json")).ConfigureAwait(false));
            using var plan = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(operation, "plan.json")).ConfigureAwait(false));
            var journalPath = Path.Combine(work, "current.json");
            using (var journal = File.Create(journalPath))
            using (var writer = new Utf8JsonWriter(journal))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", 2);
                writer.WriteString("phase", "prepared");
                writer.WriteString("planSha256", prepared.RootElement.GetProperty("planSha256").GetString());
                writer.WriteString("oldDirectoryId", targetId);
                writer.WriteNull("newDirectoryId");
                writer.WriteBoolean("files", false);
                writer.WriteStartObject("plan");
                foreach (var property in plan.RootElement.EnumerateObject())
                {
                    if (property.Name == "parentProcess") writer.WriteNull("parentProcess");
                    else property.WriteTo(writer);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            retainedBytes[^1] ^= 1;
            ReplaceHelperBytes(helper, retainedBytes);
            await File.WriteAllTextAsync(Path.Combine(operation, "helper.sha256"), Convert.ToHexString(SHA256.HashData(retainedBytes))).ConfigureAwait(false);
            await AssertThrowsAsync<CryptographicException>(() => executor.PrepareAsync(verified)).ConfigureAwait(false);
            Require(File.Exists(journalPath) && File.Exists(helper), "Rejected recovery removed the pending transaction.");
            retainedBytes[^1] ^= 1;
            ReplaceHelperBytes(helper, retainedBytes);
            await File.WriteAllTextAsync(Path.Combine(operation, "helper.sha256"), retainedHash).ConfigureAwait(false);
            File.Delete(copiedHelper);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (automatic)
            {
                using var recovery = StartApplication(AppContext.BaseDirectory, root, "--prepare-after-recovery", target, helperPath, file.FilePath);
                await WaitForExitAsync(recovery, timeout.Token).ConfigureAwait(false);
                Require(recovery.ExitCode == 0, "Preparation did not recover using the retained helper.");
            }
            else
            {
                // 外部恢复直接运行已保留的 helper，不依赖应用可启动或 SDK 历史查询接口。
                var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var argument in new[] { "recover", "--install", target }) start.ArgumentList.Add(argument);
                using var recovery = Process.Start(start) ?? throw new IOException("Cannot start retained helper.");
                await WaitForExitAsync(recovery, timeout.Token).ConfigureAwait(false);
                Require(recovery.ExitCode == 0 && ReadOperationResult(operation)?.GetProperty("installation").GetString() == "unchanged",
                    "The retained helper did not recover the prepared transaction.");
                // helper 退出后，下一次准备自行清理终态副本，无需应用读取或确认结果。
                var next = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = helperPath });
                await using var preparedNext = await next.PrepareAsync(verified).ConfigureAwait(false);
            }
            Require(!File.Exists(journalPath), "Recovery left the completed journal.");
            Require(!File.Exists(helper) && !File.Exists(helper + ".sig"), "Completed recovery did not clean its native assets.");
        }
        Console.WriteLine("Helper: tampering rejected; independent recovery and automatic recovery before preparation passed.");
    }

    /// <summary>
    /// 用替换文件构造 helper 篡改或还原，保留 Unix 执行权限并避免原地修改运行映像。
    /// </summary>
    private static void ReplaceHelperBytes(string path, byte[] bytes)
    {
        // 替换文件构造篡改，不就地写入刚执行过的 Linux 映像（ETXTBSY）；还原后仍须可执行。
        var replacement = path + ".replacement";
        File.WriteAllBytes(replacement, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(replacement, File.GetUnixFileMode(path));
        // Windows 可能短暂占用刚复制的 EXE。仅等待夹具替换，持续拒绝访问时保留原异常。
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(replacement, path, overwrite: true); return; }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && attempt < 20)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// 同步转发进度，使探针能够在确定的准备步骤观察或修改隔离文件。
    /// </summary>
    /// <param name="report">在当前线程执行的观察或故障注入动作。</param>
    private sealed class InlineProgress(Action<UpdateProgress> report) : IProgress<UpdateProgress>
    {
        /// <inheritdoc />
        /// <remarks>直接在调用线程执行观察动作，不投递异步回调。</remarks>
        public void Report(UpdateProgress value) => report(value);
    }

    /// <summary>
    /// 验证不确认接管的 helper 会使提交失败、子进程结束且准备文件清理，目标保持不变。
    /// </summary>
    private static async Task CheckUnacknowledgedHandoffAsync(string root, string helperPath)
    {
        var target = Path.Combine(root, InstallName("unacknowledged"));
        IO.CreateDirectory(target);
        var state = TransactionDirectory(target);
        var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = helperPath });
        using var file = UpdateFile.FromFile(Path.Combine(root, "small.zip"));
        await using var handoff = await executor.PrepareAsync(new VerifiedUpdateFile(new UpdateCandidate("2.0"), file));
        var operation = IO.EnumerateDirectories(state).Single();
        // 缺少入口的错误不消耗 handoff，改为不重启后仍能走真正的交接路径。
        await AssertThrowsAsync<InvalidOperationException>(() => handoff.CommitAsync(restart: true));
        var commit = handoff.CommitAsync(restart: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var marker = Path.Combine(operation, "unresponsive.pid");
        while (!File.Exists(marker) && !commit.IsCompleted) await Task.Delay(25, timeout.Token);
        using var child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker, timeout.Token)));
        var result = await commit.WaitAsync(timeout.Token);
        Require(result.Status == UpdateResultStatus.Failed && result.Phase == UpdatePhase.WaitingForExit,
            "Unacknowledged handoff was reported as accepted.");
        Require(child.HasExited, "Unacknowledged helper is still running.");
        Require(!IO.EnumerateDirectories(state).Any(), "Unacknowledged helper input was not cleaned.");
        Require(!IO.EnumerateFileSystemEntries(target).Except([state]).Any(), "Unacknowledged handoff changed application files.");
        Console.WriteLine("Handoff: missing acknowledgement fails, child exits, preparation is cleaned and target remains unchanged.");
    }

    /// <summary>
    /// 验证运行锁不触发清理，准备新更新只回收已结束事务的大文件，保留未完成及无法确认的材料。
    /// </summary>
    private static async Task CheckCompletedCleanupAsync(string root, string helperPath)
    {
        var target = Path.Combine(root, InstallName("cleanup"));
        IO.CreateDirectory(target);
        var state = TransactionDirectory(target);
        var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = helperPath });
        var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        for (var i = 0; i < ids.Length; i++)
        {
            var work = Path.Combine(state, ids[i]);
            IO.CreateDirectory(work);
            if (i != 2) File.WriteAllBytes(Path.Combine(work, "owner.lock"), [1]);
            var resultPath = Path.Combine(work, "result.json");
            if (i < 2 || i == 4)
            {
                var status = i == 0 ? "installed" : i == 1 ? "recoveryRequired" : "invalid";
                File.WriteAllText(resultPath, $$"""{"schemaVersion":2,"operationId":"{{ids[i]}}","planSha256":"unused","targetVersion":"2.0","installation":"{{status}}","restart":"notRequested","warnings":[]} """);
            }
            else if (i == 3) File.WriteAllText(resultPath, "incomplete JSON");
            else if (i == 5)
            {
                File.WriteAllText(resultPath, $$"""{"schemaVersion":2,"operationId":"{{ids[i]}}","planSha256":"unused","targetVersion":"2.0","installation":"installed","restart":"failed","error":"restart diagnostic","warnings":[]}""");
                File.WriteAllText(Path.Combine(work, "helper.log"), "restart diagnostic");
            }
            foreach (var name in new[] { "payload", HelperName, HelperName + ".sig", "helper.sha256" })
                File.WriteAllText(Path.Combine(work, name), "test material");
        }
        using var running = executor.AcquireApplicationLock();
        Require(ids.All(id => File.Exists(Path.Combine(state, id, "payload"))),
            "Acquiring an application lease unexpectedly cleaned transaction files.");
        using var file = UpdateFile.FromFile(Path.Combine(root, "small.zip"));
        await using var handoff = await executor.PrepareAsync(new VerifiedUpdateFile(new UpdateCandidate("2.0"), file));
        foreach (var name in new[] { "payload", HelperName, HelperName + ".sig", "helper.sha256" })
        {
            Require(!File.Exists(Path.Combine(state, ids[0], name)), "Completed transaction retained large files.");
            Require(ids.Skip(1).Take(4).All(id => File.Exists(Path.Combine(state, id, name))), "Cleanup removed unfinished or unverified material.");
        }
        Require(!IO.Exists(Path.Combine(state, ids[0])), "A successful operation retained its directory.");
        var failed = Path.Combine(state, ids[5]);
        Require(File.ReadAllText(Path.Combine(failed, "result.json")).Contains("restart diagnostic", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(failed, "helper.log")) && !File.Exists(Path.Combine(failed, HelperName)),
            "Restart failure diagnostics or helper cleanup are incorrect.");
        var active = IO.EnumerateDirectories(state).Single(path => File.Exists(Path.Combine(path, "prepared.json")));
        await LeavePreparedAsync(root, target, helperPath, file.FilePath);
        var orphan = IO.EnumerateDirectories(state).Single(path =>
            path != active && File.Exists(Path.Combine(path, "prepared.json")));
        await using var next = await executor.PrepareAsync(new VerifiedUpdateFile(new UpdateCandidate("2.0"), file));
        Require(!IO.Exists(orphan) && IO.Exists(active), "Cleanup did not distinguish a dead owner from an active handoff.");
        Console.WriteLine("Cleanup: preparation reclaims completed files; application leases and unfinished transactions preserve their material.");
    }

    /// <summary>
    /// 在独立种子安装中准备并移出已知身份的暂存目录，用作恢复试验的目标。
    /// </summary>
    private static async Task<string> SeedTargetAsync(string root, string target, string helper, UpdateFile archive)
    {
        var seed = Path.Combine(root, InstallName("seed-" + Guid.NewGuid().ToString("N")));
        IO.CreateDirectory(seed);
        var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = seed, HelperPath = helper });
        await using var prepared = await executor.PrepareAsync(new VerifiedUpdateFile(new UpdateCandidate("2.0"), archive));
        var operation = IO.EnumerateDirectories(TransactionDirectory(seed)).Single();
        using var record = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(operation, "prepared.json")));
        IO.Move(Path.Combine(operation, InstallName("staged")), target);
        return record.RootElement.GetProperty("directoryId").GetString()!;
    }

    /// <summary>
    /// 覆盖借用归档变化、无摘要验证器、私有下载清理失败及大文件写入期间的进程退出。
    /// </summary>
    private static async Task CheckArchiveLifetimeAsync(string root, string helper)
    {
        var directory = Path.Combine(root, "lifetime");
        var target = Path.Combine(directory, InstallName("App"));
        IO.CreateDirectory(target);
        var state = TransactionDirectory(target);
        var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = helper });
        var source = Path.Combine(directory, "borrowed.zip");
        File.Copy(Path.Combine(root, "small.zip"), source);
        var bytes = await File.ReadAllBytesAsync(source);
        var candidate = await CreateCandidateAsync(source, new Uri("https://download.test/archive"));
        using (var manager = UpdateManager.Create(new FixedChecker(candidate), fileProvider: new LocalFileProvider(source),
            fileVerifier: new SnapshotVerifier(file =>
            {
                Require(file.FilePath != source, "External input was not fixed before verification.");
                File.WriteAllBytes(source, new byte[bytes.Length]);
            }), executor: executor))
        {
            await using var prepared = await manager.DownloadAndPrepareAsync(candidate);
            var work = IO.EnumerateDirectories(state).Single();
            Require(await File.ReadAllTextAsync(Path.Combine(work, InstallName("staged"), "version.txt")) == "new",
                "Preparation consumed different bytes than the verifier.");
            Require(File.ReadAllBytes(source).All(b => b == 0), "Borrowed input was deleted or rewritten.");
        }
        File.WriteAllBytes(source, bytes);
        var downloads = Path.Combine(directory, "downloads");
        using var http = new HttpClient(new FeedHandler(bytes));
        using var downloader = new UpdateFileDownloader(http, downloads);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        foreach (var arguments in new[] { new[] { "--interrupt-download", downloads, source },
            new[] { "--interrupt-preparation", target, helper, source } })
        {
            using var child = StartApplication(AppContext.BaseDirectory, directory, arguments);
            await WaitForExitAsync(child, timeout.Token);
            Require(child.ExitCode == 0, "The worker did not interrupt its preparation.");
        }
        var oldDownload = IO.EnumerateDirectories(Path.Combine(downloads, "entries")).Single();
        Require(File.Exists(Path.Combine(oldDownload, ".vernext-owner")) &&
            File.Exists(Path.Combine(downloads, "locks", $"{candidate.Artifact!.Sha256!.ToLowerInvariant()}.lock")),
            "The interrupted download did not leave an owned cache entry.");
        var oldOperation = IO.EnumerateDirectories(state).Single();
        Require(!File.Exists(Path.Combine(oldOperation, "plan.json")), "Preparation was interrupted too late.");
        string? inputPath = null;
        FileStream? occupied = null;
        try
        {
            using var manager = UpdateManager.Create(new FixedChecker(candidate), fileProvider: downloader, executor: executor,
                fileVerifier: new SnapshotVerifier(file =>
                {
                    inputPath = file.FilePath;
                    if (OperatingSystem.IsWindows()) occupied = File.OpenRead(inputPath);
                }));
            await using var handoff = await manager.DownloadAndPrepareAsync(candidate);
            var work = IO.EnumerateDirectories(state).Single();
            using var plan = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(work, "plan.json")));
            Require(plan.RootElement.GetProperty("package").GetProperty("path").GetString() == inputPath, "Downloaded archive was copied again.");
            Require(!IO.Exists(oldOperation) && File.Exists(inputPath), "Interrupted preparation was retained or the downloaded cache was lost.");
            if (occupied is not null)
            {
                Require((await downloader.ClearDownloadCacheAsync())!.Errors.Count == 1 && File.Exists(inputPath), "Cleanup failure was not exercised.");
                occupied.Dispose();
            }
            Require((await downloader.ClearDownloadCacheAsync())!.Errors.Count == 0 && !File.Exists(inputPath), "Idle archive was not cleared.");
            Require((await handoff.CancelAsync()).Status == UpdateResultStatus.Cancelled, "Archive cleanup revoked the prepared handoff.");
        }
        finally { occupied?.Dispose(); }
        Console.WriteLine("Lifetimes: verified private bytes, resumed cache, abandoned preparation reclaimed, cache cleared with usable handoff.");
    }

    /// <summary>
    /// 用候选摘要验证实际字节，再模拟验证后发生的外部操作，返回无 SHA-256 的验证证据。
    /// </summary>
    private sealed class SnapshotVerifier(Action<UpdateFile> afterVerification) : IUpdateFileVerifier
    {
        /// <inheritdoc />
        public async Task<VerifiedUpdateFile> VerifyAsync(UpdateCandidate candidate, UpdateFile file,
            IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            await new Sha256Verifier().VerifyAsync(candidate, file, progress, cancellationToken);
            afterVerification(file);
            return new VerifiedUpdateFile(candidate, file);
        }
    }

    /// <summary>
    /// 由真实子进程准备后退出，留下可回收或可恢复、已无活动持有者的操作。
    /// </summary>
    private static async Task LeavePreparedAsync(string root, string target, string helper, string archive)
    {
        using var child = StartApplication(AppContext.BaseDirectory, root, "--leave-prepared", target, helper, archive);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await WaitForExitAsync(child, timeout.Token);
        Require(child.ExitCode == 0, "The preparation worker failed.");
    }

    /// <summary>
    /// 验证终态 journal 在应用持锁时收尾，未完成替换仍阻止进入受保护的业务。
    /// </summary>
    private static async Task CheckTerminalCleanupAsync(string root, string helperPath)
    {
        foreach (var phase in new[] { "committed", "rolledBack", "prepared" })
        {
            var target = Path.Combine(root, InstallName("terminal-" + phase));
            var state = TransactionDirectory(target);
            var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = helperPath });
            using var file = UpdateFile.FromFile(Path.Combine(root, "small.zip"));
            var verified = new VerifiedUpdateFile(new UpdateCandidate("2.0"), file);
            var targetId = await SeedTargetAsync(root, target, helperPath, file);
            await LeavePreparedAsync(root, target, helperPath, file.FilePath);
            var operation = IO.EnumerateDirectories(state).Single();
            using var prepared = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(operation, "prepared.json")));
            using var plan = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(operation, "plan.json")));
            IO.Move(Path.Combine(operation, InstallName("staged")), Path.Combine(root, "finished-" + phase));
            var journalPath = Path.Combine(state, "current.json");
            using (var stream = File.Create(journalPath))
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", 2);
                writer.WriteString("phase", phase);
                if (phase == "rolledBack") writer.WriteString("rollbackInstallation", "unchanged");
                writer.WriteString("planSha256", prepared.RootElement.GetProperty("planSha256").GetString());
                writer.WriteString("oldDirectoryId", targetId);
                writer.WriteString("newDirectoryId", targetId);
                writer.WriteBoolean("files", false);
                writer.WritePropertyName("plan");
                plan.RootElement.WriteTo(writer); // 保留当前父进程，终态清理不能等待它退出。
                writer.WriteEndObject();
            }
            if (phase == "prepared")
            {
                try { using var forbidden = executor.AcquireApplicationLock(); throw new Exception("Unfinished replacement acquired a running lease."); }
                catch (InvalidOperationException) { }
                Require(File.Exists(journalPath) && File.Exists(Path.Combine(operation, HelperName)), "Unfinished transaction lost recovery material.");
                continue;
            }
            if (phase == "rolledBack")
            {
                // 原安装在移动文件前失败。保留其诊断不应使下一次准备误判为恢复失败。
                using var stream = File.Create(Path.Combine(operation, "result.json"));
                using var writer = new Utf8JsonWriter(stream);
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", 2);
                writer.WriteString("operationId", Path.GetFileName(operation));
                writer.WriteString("planSha256", prepared.RootElement.GetProperty("planSha256").GetString());
                writer.WriteString("targetVersion", plan.RootElement.GetProperty("targetVersion").GetString());
                writer.WriteString("installation", "unchanged");
                writer.WriteString("restart", "notRequested");
                writer.WriteString("error", "Original install failure");
                writer.WriteStartArray("warnings");
                writer.WriteStringValue("Cleanup pending");
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            using var running = executor.AcquireApplicationLock();
            await using var next = await executor.PrepareAsync(verified);
            Require(!File.Exists(journalPath) && !File.Exists(Path.Combine(operation, HelperName)), "Held application lease blocked terminal cleanup.");
            if (phase == "rolledBack")
                Require(ReadOperationResult(operation) is { } prior && prior.GetProperty("installation").GetString() == "unchanged" &&
                    prior.GetProperty("error").GetString() == "Original install failure" && prior.GetProperty("warnings")[0].GetString() == "Cleanup pending",
                    "Preparing a new update lost the previous failure diagnostics.");
            Require(await File.ReadAllTextAsync(Path.Combine(target, "version.txt")) == "new", "Terminal cleanup changed installed files.");
        }
        Console.WriteLine("Terminal journals: preparation cleans committed/rolled-back state while holding the application lease; unfinished state is retained.");
    }

    /// <summary>
    /// 验收代码直接读取已知操作的私有结果文件，不为测试保留产品历史查询 API。
    /// </summary>
    /// <param name="operation">本轮隔离测试产生的单次操作目录。</param>
    /// <returns>文件尚未写入时为空，否则为可独立读取的 JSON 快照。</returns>
    private static JsonElement? ReadOperationResult(string operation)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(operation, "result.json"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.Clone();
        }
        catch (FileNotFoundException) { return null; }
    }

    /// <summary>
    /// 通过本机 HTTP 完成准备，再清除缓存；返回的交接对象继续用于实际安装。
    /// </summary>
    private static async Task<IUpdateHandoff> DownloadAndPrepareAsync(IUpdateExecutor executor, string archivePath, string downloads)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = ServeArchiveAsync(listener, archivePath, timeout.Token);
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var source = new JsonUpdateChecker(new Uri($"http://127.0.0.1:{port}/update.json"), client);
            var candidate = (await source.CheckAsync("1.0", cancellationToken: timeout.Token).ConfigureAwait(false)).Update
                ?? throw new InvalidOperationException("The test feed did not return the new version.");
            using var downloader = new UpdateFileDownloader(client, downloads);
            using var updater = UpdateManager.Create(source, fileProvider: downloader, executor: executor);
            var handoff = await updater.DownloadAndPrepareAsync(candidate, cancellationToken: timeout.Token).ConfigureAwait(false);
            await serving.ConfigureAwait(false);
            Require(await updater.GetDownloadCacheInfoAsync() is { InUseBytes: 0 }, "Preparation did not release its cache lease.");
            Require((await updater.ClearDownloadCacheAsync()) is { Errors.Count: 0 } &&
                await updater.GetDownloadCacheInfoAsync() is { TotalBytes: 0 }, "Prepared archive could not be cleared.");
            return handoff;
        }
        finally
        {
            await timeout.CancelAsync().ConfigureAwait(false);
            listener.Stop();
            try { await serving.ConfigureAwait(false); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException) { }
        }
    }

    /// <summary>
    /// 依次响应本机清单与归档两个 GET 请求，提供真实网络读取的验收输入。
    /// </summary>
    private static async Task ServeArchiveAsync(TcpListener listener, string archivePath, CancellationToken cancellationToken)
    {
        var json = Encoding.UTF8.GetBytes($$"""{"version":"2.0","url":"update.zip","sha256":"{{await HashFileAsync(archivePath)}}","size":{{new FileInfo(archivePath).Length}}} """);
        using var feed = new MemoryStream(json);
        await ServeGetAsync(listener, "/update.json", feed, cancellationToken).ConfigureAwait(false);
        await using var archive = File.OpenRead(archivePath);
        await ServeGetAsync(listener, "/update.zip", archive, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 接收一次真实 HTTP 下载，核对请求中的路径和查询串，再返回指定内容。
    /// </summary>
    private static async Task ServeGetAsync(TcpListener listener, string requestTarget, Stream content, CancellationToken cancellationToken)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
        await using var network = connection.GetStream();
        using var reader = new StreamReader(network, Encoding.ASCII, leaveOpen: true);
        Require(await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) == $"GET {requestTarget} HTTP/1.1", "Unexpected probe request URL.");
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false))) { }
        var headers = FormattableString.Invariant($"HTTP/1.1 200 OK\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");
        await network.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken).ConfigureAwait(false);
        await content.CopyToAsync(network, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 验证版本排序、签名与目标绑定、篡改拒绝、响应大小限制和普通 JSON 来源。
    /// </summary>
    private static async Task CheckFeedAsync()
    {
        Require(UpdateVersion.Compare("1.0", "1.0.0.0") == 0, "Missing version parts must mean zero.");
        Require(UpdateVersion.Compare("2.0.0-beta.10", "2.0.0-beta.2") > 0, "Numeric prerelease precedence is wrong.");
        Require(UpdateVersion.Compare("2.0.0", "2.0.0-rc.1") > 0, "Stable must follow prerelease.");
        Require(UpdateVersion.Compare("2.0.0+a", "2.0.0+b") == 0, "Build metadata must not affect ordering.");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var manifest = new UpdateManifest
        {
            AppId = "probe", Channel = "stable", Rid = "win-x64",
            Latest = new UpdatePublication { Version = "2.0", Notes = "new",
                Artifact = new ManifestArtifact { Url = "package.zip", Sha256 = new string('a', 64), Size = 123 } }
        };
        var bytes = UpdateManifestCodec.Sign(manifest, key);
        // 直接使用编解码器时，验签同样只接收公钥。签名前核对密钥曲线。
        await AssertThrowsAsync<CryptographicException>(() => Task.FromResult(UpdateManifestCodec.Verify(bytes, key.ExportPkcs8PrivateKeyPem())));
        using (var otherCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384))
            await AssertThrowsAsync<CryptographicException>(() => Task.FromResult(UpdateManifestCodec.Sign(manifest, otherCurve)));
        var publicKey = key.ExportSubjectPublicKeyInfoPem();
        using var handler = new FeedHandler(bytes);
        using var client = new HttpClient(handler);
        var address = new Uri("http://feed.test/releases/update.json");
        using var source = new JsonUpdateChecker(address, client, publicKey, "probe", "stable", "win-x64");
        var candidate = (await source.CheckAsync("1.0").ConfigureAwait(false)).Update;
        Require(candidate?.Artifact?.DownloadUri?.AbsoluteUri == "http://feed.test/releases/package.zip", "Relative feed URL was not resolved.");
        using (var updater = UpdateManager.Create(source, new UpdateOptions { CurrentVersion = "1.0" }))
            Require((await updater.CheckAsync()).Update?.Version == "2.0", "Default checking should work without initializing an installation.");
        Require((await source.CheckAsync("2.0").ConfigureAwait(false)).Status == UpdateCheckStatus.Current, "Equal version must retain the current release.");
        using var customSource = new JsonUpdateChecker(address, client, publicKey, "probe", "stable", "win-x64",
            versionComparer: Comparer<string>.Create((_, _) => 0));
        Require((await customSource.CheckAsync("custom").ConfigureAwait(false)).Update is null, "Custom version policy was ignored.");
        foreach (var (appId, channel, rid) in new[] { ("other", "stable", "win-x64"), ("probe", "preview", "win-x64"), ("probe", "stable", "linux-x64") })
        {
            using var wrongTarget = new JsonUpdateChecker(address, client, publicKey, appId, channel, rid);
            await AssertThrowsAsync<CryptographicException>(() => wrongTarget.CheckAsync("1.0")).ConfigureAwait(false);
        }
        using (var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        using (var wrongPublisher = new JsonUpdateChecker(address, client, otherKey.ExportSubjectPublicKeyInfoPem(), "probe", "stable", "win-x64"))
            await AssertThrowsAsync<CryptographicException>(() => wrongPublisher.CheckAsync("1.0")).ConfigureAwait(false);

        // 同一显式签名地址仅将已验证的空清单解释为无发布。
        handler.Feed = UpdateManifestCodec.Sign(manifest with { Latest = null }, key);
        Require((await source.CheckAsync("1.0")).Status == UpdateCheckStatus.NoRelease, "The signed empty feed must return NoRelease.");
        handler.Feed = null;
        await AssertThrowsAsync<InvalidDataException>(() => source.CheckAsync("1.0")).ConfigureAwait(false);
        using var unsigned = new JsonUpdateChecker(address, client);
        Require((await unsigned.CheckAsync("1.0")).Status == UpdateCheckStatus.NoRelease, "The ordinary feed accepts HTTP 204.");

        // 保持外层 JSON 合法，仅修改签名覆盖的原始 payload。
        using var envelope = JsonDocument.Parse(bytes);
        var payload = envelope.RootElement.GetProperty("payload").GetBytesFromBase64();
        var signature = envelope.RootElement.GetProperty("signature").GetString();
        handler.Feed = Encoding.UTF8.GetBytes($$"""{"payload":"{{Convert.ToBase64String([.. payload, (byte)' '])}}","signature":"{{signature}}"}""");
        await AssertThrowsAsync<CryptographicException>(() => source.CheckAsync("1.0")).ConfigureAwait(false);
        handler.Feed = new byte[1024 * 1024 + 1];
        await AssertThrowsAsync<InvalidDataException>(() => source.CheckAsync("1.0")).ConfigureAwait(false);
        handler.Feed = Encoding.UTF8.GetBytes($$"""{"version":"2.0","url":"package.zip","sha256":"{{new string('a', 64)}}","size":123}""");
        Require((await unsigned.CheckAsync("1.0")).Update?.Artifact?.DownloadUri == candidate?.Artifact?.DownloadUri,
            "Ordinary and signed feeds must resolve relative URLs identically.");

        const string httpsUrl = "https://cdn.example.test/Editor%20App.zip?token=a%2Bb%2Fc%3D";
        handler.Feed = Encoding.UTF8.GetBytes($$"""{"version":"2.0","url":"{{httpsUrl}}","sha256":"{{new string('a', 64)}}"}""");
        Require((await unsigned.CheckAsync("1.0")).Update?.Artifact?.DownloadUri?.AbsoluteUri == httpsUrl,
            "The ordinary feed did not preserve the HTTPS CDN URL.");

        const string invalidUrl = "file:///update.zip";
        handler.Feed = Encoding.UTF8.GetBytes($$"""{"version":"2.0","url":"{{invalidUrl}}","sha256":"{{new string('a', 64)}}"}""");
        await AssertThrowsAsync<InvalidDataException>(() => unsigned.CheckAsync("1.0"));
        var publication = manifest.Latest!;
        handler.Feed = UpdateManifestCodec.Sign(manifest with { Latest = publication with { Artifact = publication.Artifact with { Url = invalidUrl } } }, key);
        await AssertThrowsAsync<InvalidDataException>(() => source.CheckAsync("1.0"));
        await CheckSignedDownloadAsync(source, handler, manifest, key);
        Console.WriteLine("Feeds: signed and ordinary URLs, real CDN-style download and hash mismatch, target identity, tampering, size bound and empty responses passed.");
    }

    /// <summary>
    /// 从签名清单下载不同主机上的归档，并验证同长度的错误文件无法通过 SHA-256 校验。
    /// </summary>
    private static async Task CheckSignedDownloadAsync(JsonUpdateChecker source, FeedHandler handler, UpdateManifest manifest, ECDsa key)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        const string requestTarget = "/packages/Editor%20App.zip?token=a%2Bb%2Fc%3D&part=1";
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            await WriteEntryAsync(zip, "version.txt", "2.0");
        var bytes = archive.ToArray();
        var url = $"http://127.0.0.1:{port}{requestTarget}";
        handler.Feed = UpdateManifestCodec.Sign(manifest with
        {
            Latest = manifest.Latest! with
            {
                Artifact = new ManifestArtifact { Url = url, Size = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) }
            }
        }, key);
        var candidate = (await source.CheckAsync("1.0", timeout.Token)).Update
            ?? throw new InvalidOperationException("The signed CDN feed did not return an update.");
        Require(candidate.Artifact?.DownloadUri?.AbsoluteUri == url, "The signed CDN URL changed after validation.");

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var downloads = Path.Combine(Path.GetTempPath(), "vernext-signed-download-" + Guid.NewGuid().ToString("N"));
        using var downloader = new UpdateFileDownloader(http, downloads);
        var verifier = new Sha256Verifier();
        var tampered = bytes.ToArray();
        tampered[0] ^= 1;
        foreach (var content in new[] { bytes, tampered })
        {
            await downloader.ClearDownloadCacheAsync();
            using var response = new MemoryStream(content);
            var serving = ServeGetAsync(listener, requestTarget, response, timeout.Token);
            try
            {
                using var file = await downloader.GetFileAsync(candidate, cancellationToken: timeout.Token);
                if (content == bytes)
                    await verifier.VerifyAsync(candidate, file, cancellationToken: timeout.Token);
                else
                    await AssertThrowsAsync<UpdateFileIntegrityException>(() => verifier.VerifyAsync(candidate, file, cancellationToken: timeout.Token));
            }
            finally
            {
                await serving;
            }
        }
        await CleanupAsync(downloads);
    }

    /// <summary>
    /// 返回可替换的响应字节，供清单和下载检查在无外部服务器时运行。
    /// </summary>
    /// <param name="feed">初始模拟响应内容。</param>
    private sealed class FeedHandler(byte[] feed) : HttpMessageHandler
    {
        /// <summary>
        /// 当前响应内容，空值用于 HTTP 204，其余值作为响应正文。
        /// </summary>
        internal byte[]? Feed { get; set; } = feed;
        /// <inheritdoc />
        /// <remarks>每次用当前 Feed 创建独立响应，不访问网络。</remarks>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Feed is { } bytes
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    /// <summary>
    /// 从归档真实长度和 SHA-256 构造版本 2.0 的候选，下载地址可选。
    /// </summary>
    private static async Task<UpdateCandidate> CreateCandidateAsync(string archivePath, Uri? uri = null) =>
        new("2.0", new UpdateArtifact(uri, new FileInfo(archivePath).Length, await HashFileAsync(archivePath).ConfigureAwait(false)));

    /// <summary>
    /// 读取文件并计算十六进制 SHA-256，供候选和完整性断言使用。
    /// </summary>
    private static async Task<string> HashFileAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(false));
    }

    /// <summary>
    /// 为无需实际重启的准备场景写入版本文件，macOS 同时写入有效的 bundle 元数据与可执行入口。
    /// </summary>
    private static async Task WriteTestApplicationAsync(ZipArchive archive)
    {
        await WriteEntryAsync(archive, "version.txt", "new").ConfigureAwait(false);
        if (!OperatingSystem.IsMacOS()) return;
        await WriteEntryAsync(archive, "Contents/Info.plist",
            """<?xml version="1.0"?><plist version="1.0"><dict><key>CFBundleExecutable</key><string>Probe</string></dict></plist>""");
        var executable = archive.CreateEntry("Contents/MacOS/Probe");
        executable.ExternalAttributes = (0x8000 | 0x1ed) << 16;
        await using var writer = new StreamWriter(executable.Open());
        await writer.WriteAsync("#!/bin/sh\nexit 0\n").ConfigureAwait(false);
    }

    /// <summary>
    /// 把指定文本写入测试 ZIP 条目，释放条目流但保留归档供继续写入。
    /// </summary>
    private static async Task WriteEntryAsync(ZipArchive archive, string name, string value)
    {
        await using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        await writer.WriteAsync(value).ConfigureAwait(false);
    }

    /// <summary>
    /// 按当前宿主方式启动隔离应用副本，兼容 dotnet 托管入口与独立可执行文件。
    /// </summary>
    private static Process StartApplication(string directory, string workingDirectory, params string[] arguments)
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("The current process path is unavailable.");
        var usesDotnet = string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo
        {
            FileName = usesDotnet ? processPath : Path.Combine(directory, Path.GetFileName(processPath)),
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = arguments is ["--version"]
        };
        if (usesDotnet)
        {
            start.ArgumentList.Add(Path.Combine(directory, $"{Assembly.GetEntryAssembly()!.GetName().Name}.dll"));
        }
        foreach (var argument in arguments) { start.ArgumentList.Add(argument); }
        return Process.Start(start) ?? throw new InvalidOperationException("The probe application could not start.");
    }

    /// <summary>
    /// 等待本次启动的子进程，取消时结束并等待其进程树退出，避免遗留验收进程。
    /// </summary>
    private static async Task WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 断言异步操作抛出指定异常；正常完成时报告失败，其他异常直接保留。
    /// </summary>
    private static async Task AssertThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try { await action().ConfigureAwait(false); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    /// <summary>
    /// 断言可观察结果，不满足时抛出带诊断信息的异常。
    /// </summary>
    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    /// <summary>
    /// 普通删除本次隔离根目录，短暂等待 helper 收尾；仍失败时输出路径供检查。
    /// </summary>
    private static async Task CleanupAsync(string root)
    {
        // helper 的终态清理可能略晚于新版本可启动。
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try { IO.Delete(root, recursive: true); return; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
        Console.Error.WriteLine($"Probe cleanup is pending: {root}");
    }
}
