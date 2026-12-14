using System.Diagnostics;
using System.Security.Cryptography;
using Vernext.Directory.Internal;

namespace Vernext.Directory;

/// <summary>
/// 使用独立原生 helper 准备和安装完整归档；普通目录按文件更新，macOS 完整替换 .app。
/// </summary>
/// <remarks>
/// 准备阶段验证、解压而不安装；提交后 helper 等待发起进程退出，再复核、备份、更新并按本次选择重启。
/// 应用负责正常退出；提交返回已启动不代表安装完成。事务结果由执行器内部处理，应用无需读取历史。
/// </remarks>
public sealed class DirectoryUpdateExecutor : IUpdateExecutor
{
    /// <summary>
    /// 同一执行器的准备、租约与恢复使用同一份已解析的配置。
    /// </summary>
    /// <param name="TargetDirectory">规范化的安装目录。</param>
    /// <param name="WorkingDirectory">由安装目录派生的事务根。</param>
    /// <param name="HelperPath">外置 helper 路径，或使用内嵌资产时为空。</param>
    /// <param name="Restart">可选的包内重启入口及参数。</param>
    /// <param name="PreservePaths">相对安装目录的本地内容保留规则。</param>
    /// <param name="MaxExpandedBytes">归档的展开字节上限。</param>
    /// <param name="MaxArchiveEntries">归档的条目数上限。</param>
    /// <param name="ParentExitTimeout">等待发起进程退出的时限。</param>
    private sealed record Configuration(string TargetDirectory, string WorkingDirectory, string? HelperPath,
        DirectoryRestart? Restart, string[] PreservePaths, long MaxExpandedBytes, int MaxArchiveEntries,
        TimeSpan ParentExitTimeout);
    /// <summary>
    /// 推迟安装目标推导与验证，允许管理器仅执行检查而不解析本地安装位置。
    /// </summary>
    private readonly Lazy<Configuration> _configuration;
    /// <summary>
    /// 是否由调用方指定安装目标，取得当前应用租约时须核实该目标。
    /// </summary>
    private readonly bool _hasExplicitTarget;
    /// <summary>
    /// 获取当前执行器已验证的安装配置，首次访问可能触发目标推导。
    /// </summary>
    private Configuration Options => _configuration.Value;

    /// <summary>
    /// 创建目录执行器；首次目录操作时解析本地安装配置。
    /// </summary>
    /// <param name="options">与默认管理器共用的安装选项；构造时复制集合。</param>
    /// <remarks>只检查更新不会解析安装目录。需要多实例保护时，在业务开始前取得 AcquireApplicationLock 返回的租约。</remarks>
    public DirectoryUpdateExecutor(UpdateOptions? options = null)
    {
        var settings = (options ?? new UpdateOptions()).Snapshot();
        _hasExplicitTarget = settings.TargetDirectory is not null;
        _configuration = new Lazy<Configuration>(() => ResolveConfiguration(settings));
    }

    /// <summary>
    /// 固定安装目录、工作目录和可选重启入口，验证资源限制与本地路径。
    /// </summary>
    private static Configuration ResolveConfiguration(UpdateOptions options)
    {
        if (options.MaxArchiveEntries is < 1 or > 100_000 || options.MaxExpandedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid archive resource limits.");
        if (options.ParentExitTimeout <= TimeSpan.Zero || options.ParentExitTimeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(options), "Parent exit timeout must be between zero and five minutes.");

        var target = options.TargetDirectory ?? FindApplicationDirectory()
            ?? throw new InvalidOperationException("Specify the complete macOS app bundle.");
        var install = NormalizeInstallationDirectory(target);
        var work = DirectoryFiles.WorkingDirectory(install);
        DirectoryFiles.RejectLink(work);
        var helper = options.HelperPath is { } path ? Path.GetFullPath(path)
            : OperatingSystem.IsWindows() ? null : Path.Combine(AppContext.BaseDirectory, DirectoryFiles.HelperName);

        var preservePaths = options.PreservePaths.Select(path =>
        {
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.IndexOfAny(['\\', ':', '\0', '*', '?']) >= 0 ||
                path.TrimEnd('/').Split('/').Any(p => p.Length == 0 || p is "." or ".."))
                throw new ArgumentException("Preserve paths must be relative paths without wildcards.", nameof(options));
            return path.TrimEnd('/');
        }).ToArray();
        if (OperatingSystem.IsMacOS() && preservePaths.Length != 0)
            throw new ArgumentException("Preserve paths cannot be used inside a macOS app bundle.", nameof(options));
        DirectoryRestart? restart = null;
        if ((options.RestartEntryPoint ?? InferRestartEntryPoint(target)) is { } entry)
        {
            if (string.IsNullOrWhiteSpace(entry) || Path.IsPathRooted(entry) || entry.IndexOfAny(['\\', ':', '\0']) >= 0 ||
                entry.Split('/').Any(p => p.Length == 0 || p is "." or ".."))
                throw new ArgumentException("Restart entry point must be a relative archive path.", nameof(options));
            var arguments = options.RestartArguments.ToArray();
            if (arguments.Any(s => s is null || s.Contains('\0')))
                throw new ArgumentException("Invalid restart argument.", nameof(options));
            restart = new DirectoryRestart(entry, arguments);
        }
        return new Configuration(install, work, helper, restart, preservePaths,
            options.MaxExpandedBytes, options.MaxArchiveEntries, options.ParentExitTimeout);
    }

    /// <summary>
    /// 取得当前应用安装的共享租约，安装目标须与当前应用所在目录一致。
    /// </summary>
    /// <returns>当前应用的租约。macOS 应用位于 .app 外且未指定目标时返回 null，此时仍可检查更新。</returns>
    /// <exception cref="ArgumentException">显式目标与当前应用安装不同。</exception>
    /// <remarks>调用方在业务开始前取得租约并持有到进程退出。目录访问、锁冲突和未完成事务仍报告错误。</remarks>
    public IDisposable? AcquireCurrentApplicationLock()
    {
        var current = FindApplicationDirectory();
        if (current is null && !_hasExplicitTarget) return null;
        if (current is null || (_hasExplicitTarget && !string.Equals(Options.TargetDirectory,
                NormalizeInstallationDirectory(current), DirectoryFiles.Comparison)))
            throw new ArgumentException("The update target must be the current application installation.", nameof(UpdateOptions.TargetDirectory));
        return AcquireApplicationLock();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 验证 helper 发布签名并复制到操作目录，由 helper 校验并解压归档，此时不修改安装目录。
    /// 先尝试恢复遗留事务，恢复不能完成时拒绝准备。返回的交接对象仅可使用一次；提交启动 helper 后，
    /// 取消和释放均不会撤回事务。准备阶段报告不确定进度，方法成功返回才表示准备完成。
    /// </remarks>
    public async Task<IUpdateHandoff> PrepareAsync(VerifiedUpdateFile verifiedFile,
        IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verifiedFile);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Directory updates support Windows, Linux and macOS.");
        // 同一目标先收尾旧事务，再接受新计划，否则两份计划会争用同一安装与备份状态。
        DirectoryFiles.RejectLink(Options.TargetDirectory);
        DirectoryFiles.RejectLink(Options.WorkingDirectory);
        await RecoverPendingAsync(cancellationToken).ConfigureAwait(false);
        DirectoryFiles.RejectLink(Options.TargetDirectory);
        if (!System.IO.Directory.Exists(Options.TargetDirectory))
            throw new DirectoryNotFoundException("The installation is missing; recover the pending transaction first.");
        if (ReadJournal() is not null)
            throw new InvalidOperationException("An unfinished directory transaction must be recovered before preparing another update.");
        await CleanupCompletedOperationsAsync().ConfigureAwait(false);
        DirectoryFiles.CreatePrivateDirectory(Options.WorkingDirectory);
        var id = Guid.NewGuid().ToString("N");
        var work = DirectoryFiles.OperationPath(Options.WorkingDirectory, id);
        DirectoryFiles.CreatePrivateDirectory(work);
        var owner = DirectoryFiles.Own(work);
        UpdateFile? snapshot = null;
        try
        {
            var helper = Path.Combine(work, DirectoryFiles.HelperName);
            var helperHash = await DirectoryHelper.StageAsync(Options.HelperPath, helper, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(work, "helper.sha256"), helperHash, cancellationToken).ConfigureAwait(false);
            progress?.Report(new UpdateProgress(UpdateProgressStage.Preparing, 0, null));
            snapshot = await verifiedFile.File.StableAsync(cancellationToken).ConfigureAwait(false);
            var payload = snapshot.FilePath;
            // 自定义下载目录可能就在安装树内。此时仅从已经验证的快照复制一次，准备后立即释放。
            var copied = false;
            if (DirectoryFiles.Canonical(payload).StartsWith(Options.TargetDirectory + Path.DirectorySeparatorChar, DirectoryFiles.Comparison))
            {
                payload = Path.Combine(work, "payload");
                await using var input = File.OpenRead(snapshot.FilePath);
                await using var output = new FileStream(payload, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                copied = true;
            }
            var bytes = snapshot.Length;
            if (bytes <= 0 || bytes != verifiedFile.Length) throw new InvalidDataException("The verified archive length changed.");
            // 默认验证器已核对摘要；其他验证方式只需在同一份受控快照上补算 native 协议使用的摘要。
            var hash = verifiedFile.Sha256;
            if (hash is null)
            {
                using var input = File.OpenRead(payload);
                hash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
            }

            var plan = new DirectoryPlan(DirectoryProtocol.SchemaVersion, id, Options.TargetDirectory, verifiedFile.Candidate.Version,
                new DirectoryPackage(payload, bytes, hash, ReadArchiveFormat(payload),
                    Options.MaxExpandedBytes, Options.MaxArchiveEntries),
                DirectoryNative.CurrentProcess(), checked((int)Math.Ceiling(Options.ParentExitTimeout.TotalSeconds)),
                Options.Restart, Options.PreservePaths);
            DirectoryFiles.WritePlan(Path.Combine(work, "plan.json"), plan);
            // 复制后复验实际将执行的文件；旁边的摘要只绑定此次副本，信任根仍是发布公钥。
            await DirectoryHelper.VerifyAsync(helper, helperHash, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var start = DirectoryUpdateHandoff.StartInfo(helper, work, "prepare", "--plan", Path.Combine(work, "plan.json"));
            start.RedirectStandardError = true;
            using (var process = Process.Start(start) ?? throw new IOException("The native preparation helper could not start."))
            {
                var errors = process.StandardError.ReadToEndAsync();
                try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    // prepare 尚未修改安装目录，可以结束本次子进程；等它退出后再由外层清理。
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    await errors.ConfigureAwait(false);
                    throw;
                }
                var error = await errors.ConfigureAwait(false);
                if (process.ExitCode != 0) throw new InvalidDataException($"Archive preparation failed: {error.Trim()}");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (copied)
            {
                try { File.Delete(payload); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { UpdateFile.ReportCleanupFailure(payload, error); }
            }
            return new DirectoryUpdateHandoff(work, helperHash, Options.Restart is not null, owner);
        }
        catch
        {
            try { await DirectoryFiles.DeletePreparedAsync(work).ConfigureAwait(false); }
            finally { owner.Dispose(); }
            throw;
        }
        finally
        {
            if (!ReferenceEquals(snapshot, verifiedFile.File)) snapshot?.ReleaseAfterPreparation();
        }
    }

    /// <summary>
    /// 取得运行实例的共享安装租约，防止参与协调的更新器替换当前目录。
    /// </summary>
    /// <returns>由调用方持有的租约。</returns>
    /// <remarks>
    /// 多实例保护要求每个实例在业务开始前取得租约并持有到退出；未完成的文件替换会阻止取得租约。
    /// 本方法不运行恢复或清理，不会终止进程，也不能阻止未参与协调的程序访问文件。
    /// </remarks>
    public IDisposable AcquireApplicationLock()
    {
        DirectoryFiles.RejectLink(Options.TargetDirectory);
        if (!OperatingSystem.IsMacOS() && !System.IO.Directory.Exists(Options.TargetDirectory))
            throw new DirectoryNotFoundException("The installation directory is missing.");
        DirectoryFiles.CreatePrivateDirectory(Options.WorkingDirectory);
        var lease = DirectoryNative.Lock(Path.Combine(Options.WorkingDirectory, "install.lock"), exclusive: false);
        try
        {
            // 持有共享锁后再检查目录是否处于未完成替换，避免把混合版本交给业务运行。
            if (ReadJournal() is { Phase: not ("committed" or "rolledBack") })
                throw new InvalidOperationException("Recover the unfinished directory update before starting the application.");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>
    /// 清理不再被 journal 引用且未被 helper 使用的归档与可执行副本，保留诊断记录。
    /// </summary>
    private async Task CleanupCompletedOperationsAsync()
    {
        DirectoryFiles.RejectLink(Options.WorkingDirectory);
        if (!System.IO.Directory.Exists(Options.WorkingDirectory)) return;
        foreach (var directory in System.IO.Directory.EnumerateDirectories(Options.WorkingDirectory))
        {
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "N", out _) || id != id.ToLowerInvariant()) continue;
            try
            {
                var work = DirectoryFiles.OperationPath(Options.WorkingDirectory, id);
                using var owner = DirectoryFiles.Reclaim(work);
                using var operation = DirectoryNative.Lock(Path.Combine(work, "operation.lock"), exclusive: true);
                DirectoryFiles.RejectLink(Path.Combine(work, "backup"));
                if (ReadJournal()?.Plan.OperationId == id || Path.Exists(Path.Combine(work, "backup"))) continue;
                if (File.Exists(Path.Combine(work, "result.json")))
                {
                    var outcome = DirectoryFiles.ReadJson(Path.Combine(work, "result.json"), DirectoryJsonContext.Default.DirectoryOutcome);
                    var result = DirectoryFiles.ReadResult(work, outcome);
                    if (result.Status == UpdateResultStatus.NeedsRecovery) continue;
                    if (result.Status is not (UpdateResultStatus.Completed or UpdateResultStatus.Unchanged) || outcome.Restart is "failed" or "requested" ||
                        outcome.Error is not null || outcome.Warnings is not { Length: 0 })
                    {
                        // 旧应用已退出，保留 helper 最后写出的错误和日志。
                        foreach (var name in new[] { "payload", DirectoryFiles.HelperName, DirectoryFiles.HelperName + ".sig",
                            "helper.sha256", "prepared.json", "plan.json", "files.json", "started.json" })
                            File.Delete(Path.Combine(work, name));
                        await DirectoryFiles.DeletePreparedAsync(Path.Combine(work, OperatingSystem.IsMacOS() ? "staged.app" : "staged"), operation: false).ConfigureAwait(false);
                        continue;
                    }
                }
                else if (File.Exists(Path.Combine(work, "files.json"))) continue;
                await DirectoryFiles.DeletePreparedAsync(work).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { }
        }
    }

    /// <summary>
    /// 准备新更新前使用事务保留的匹配 helper 收尾旧事务，失败或被占用时阻止新操作。
    /// </summary>
    /// <param name="cancellationToken">仅在启动恢复进程之前生效；启动后等待其完成。</param>
    /// <remarks>没有遗留事务时不启动进程；恢复前验证发布签名，恢复不重复重启应用。</remarks>
    private async Task RecoverPendingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = ReadJournal();
        if (journal is null) return;
        var work = DirectoryFiles.OperationPath(Options.WorkingDirectory, journal.Plan.OperationId);
        var helper = Path.Combine(work, DirectoryFiles.HelperName);
        DirectoryFiles.RejectLink(helper);
        DirectoryFiles.RejectLink(Path.Combine(work, "helper.sha256"));
        var expectedHash = await File.ReadAllTextAsync(Path.Combine(work, "helper.sha256"), cancellationToken).ConfigureAwait(false);
        await DirectoryHelper.VerifyAsync(helper, expectedHash, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // 恢复可能已经开始移动文件，启动后必须等待它收尾，不能用调用方取消中断恢复。
        using var process = Process.Start(DirectoryUpdateHandoff.StartInfo(helper, work, "recover", "--install", Options.TargetDirectory))
            ?? throw new IOException("The native recovery process could not start.");
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode is not (0 or 1 or 2 or 3) || !File.Exists(Path.Combine(work, "result.json")))
            throw new IOException($"Recovery exited with code {process.ExitCode}. See {Path.Combine(work, "helper.log")}.");
        var result = DirectoryFiles.ReadResult(work);
        // rolledBack 的 unchanged 可能仍带有原安装错误。是否已完成清理由 PrepareAsync 复查 journal。
        if (result.Status is UpdateResultStatus.NeedsRecovery or UpdateResultStatus.Busy ||
            result.Status == UpdateResultStatus.Failed && journal.Phase != "rolledBack")
            throw new IOException($"The installation still requires recovery. See {Path.Combine(work, "helper.log")}.");
    }

    /// <summary>
    /// 从已校验的归档文件头区分 ZIP 和 tar.gz，归档结构由 helper 完整验证。
    /// </summary>
    private static string ReadArchiveFormat(string payload)
    {
        using var stream = File.OpenRead(payload);
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        if (header[0] == 0x1f && header[1] == 0x8b) return "tar.gz";
        if (header[0] == 0x50 && header[1] == 0x4b && header[2] is 3 or 5 or 7 && header[3] is 4 or 6 or 8) return "zip";
        throw new InvalidDataException("The archive is neither ZIP nor gzip.");
    }

    /// <summary>
    /// 读取本安装的当前事务，允许并发收尾导致文件消失；协议或目标不符时拒绝恢复。
    /// </summary>
    private DirectoryJournal? ReadJournal()
    {
        var path = Path.Combine(Options.WorkingDirectory, "current.json");
        DirectoryJournal journal;
        // helper 完成后会删除 journal；直接读取并处理不存在，避免 Exists 与 Open 之间的竞态。
        try { journal = DirectoryFiles.ReadJson(path, DirectoryJsonContext.Default.DirectoryJournal); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (journal.SchemaVersion != DirectoryProtocol.SchemaVersion ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.Plan.InstallDirectory)),
                Options.TargetDirectory, DirectoryFiles.Comparison))
            throw new InvalidDataException("The pending journal does not belong to this installation or protocol.");
        return journal;
    }

    /// <summary>
    /// 规范化安装目标，保留对安装根重解析点和文件系统根的校验。
    /// </summary>
    private static string NormalizeInstallationDirectory(string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target, nameof(UpdateOptions.TargetDirectory));
        var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        DirectoryFiles.RejectLink(fullTarget);
        var parent = Path.GetDirectoryName(fullTarget)
            ?? throw new ArgumentException("The update target cannot be a filesystem root.", nameof(UpdateOptions.TargetDirectory));
        return Path.Combine(DirectoryFiles.Canonical(parent), Path.GetFileName(fullTarget));
    }

    /// <summary>
    /// 返回应用基目录。macOS 使用包含应用基目录的完整 .app，未找到时返回 null。
    /// </summary>
    private static string? FindApplicationDirectory()
    {
        if (!OperatingSystem.IsMacOS()) return AppContext.BaseDirectory;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (directory.Name.EndsWith(".app", StringComparison.Ordinal)) return directory.FullName;
        return null;
    }

    /// <summary>
    /// 将安装目录内的独立应用入口转换为归档相对路径。
    /// </summary>
    private static string? InferRestartEntryPoint(string target)
    {
        var process = Environment.ProcessPath;
        if (process is null || string.Equals(Path.GetFileNameWithoutExtension(process), "dotnet", StringComparison.OrdinalIgnoreCase))
            return null;

        var entry = Path.GetRelativePath(target, process).Replace(Path.DirectorySeparatorChar, '/');
        return Path.IsPathRooted(entry) || entry is "." or ".." || entry.StartsWith("../", StringComparison.Ordinal)
            ? null : entry;
    }
}
