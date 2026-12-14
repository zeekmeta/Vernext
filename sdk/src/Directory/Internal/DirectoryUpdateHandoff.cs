using System.Diagnostics;

namespace Vernext.Directory.Internal;

/// <summary>
/// 持有一次准备结果，将安装责任从当前应用交给独立 helper。
/// </summary>
/// <param name="work">已准备更新的事务工作目录。</param>
/// <param name="helperHash">准备时已验签 helper 的摘要，提交前复核其一致性。</param>
/// <param name="canRestart">准备计划是否包含已验证的本地重启入口。</param>
/// <param name="owner">从准备开始持有，直到 helper 确认接管或本次操作放弃。</param>
/// <remarks>
/// 提交与放弃只能有一个胜者。Started 仅表示 helper 已接受计划并等待应用退出，
/// 不代表文件已替换；提交后 Dispose 不得删除仍被 helper 使用的事务材料。
/// </remarks>
internal sealed class DirectoryUpdateHandoff(string work, string helperHash, bool canRestart, FileStream owner) : IUpdateHandoff
{
    /// <inheritdoc />
    public bool CanRestart { get; } = canRestart;

    /// <summary>
    /// 一次性交接状态：0 待提交，1 已占用提交权，2 已放弃或启动失败；通过原子交换协调。
    /// </summary>
    private int _state;

    /// <inheritdoc />
    public async Task<UpdateResult> CommitAsync(bool restart, CancellationToken cancellationToken = default)
    {
        // 选项不满足时不消耗准备结果，调用方仍可选择不重启；不得改写已绑定哈希的计划。
        if (restart && !CanRestart)
            throw new InvalidOperationException("No restart entry was configured when the update was prepared.");
        // 先占用提交权再做异步工作，避免双击提交或与 Dispose 并发时启动两个安装进程。
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            return new UpdateResult(UpdateResultStatus.Failed, UpdatePhase.None, "The handoff was already used.");
        try { return await StartAsync(restart, cancellationToken).ConfigureAwait(false); }
        finally { owner.Dispose(); }
    }

    /// <summary>
    /// 启动已准备的 helper，确认其取得事务操作锁后移交所有权。
    /// </summary>
    private async Task<UpdateResult> StartAsync(bool restart, CancellationToken cancellationToken)
    {
        Process process;
        try
        {
            var helper = Path.Combine(work, DirectoryFiles.HelperName);
            await DirectoryHelper.VerifyAsync(helper, helperHash, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var start = StartInfo(helper, work, "apply", "--plan", Path.Combine(work, "plan.json"));
            if (!restart) start.ArgumentList.Add("--no-restart");
            process = Process.Start(start)
                ?? throw new IOException("The native update helper could not start.");
        }
        catch
        {
            Interlocked.Exchange(ref _state, 2);
            await DirectoryFiles.DeletePreparedAsync(work).ConfigureAwait(false);
            throw;
        }

        // 启动后不接受迟到取消；确认交接前的超时由这里收尾，不能将进程存在当作已接受。
        using (process)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (process.HasExited)
                {
                    // 锁冲突或拒绝接管时，磁盘上可能仍是本次 helper 明确拒绝的旧结果。
                    if (process.ExitCode is 0 or 1 or 2 or 3 && File.Exists(Path.Combine(work, "result.json")))
                        return DirectoryFiles.ReadResult(work);
                    return new UpdateResult(process.ExitCode == 4 ? UpdateResultStatus.Busy : UpdateResultStatus.Failed,
                        UpdatePhase.Applying, $"Helper exited with code {process.ExitCode}. Diagnostic directory: {work}");
                }
                if (File.Exists(Path.Combine(work, "started.json")))
                    return new UpdateResult(UpdateResultStatus.Started, UpdatePhase.WaitingForExit);
                await Task.Delay(25).ConfigureAwait(false);
            }

            // 默认 helper 在父进程退出前不会修改目标。当前调用仍存活，故可结束本次
            // 未确认的子进程；必须等到退出后才能删除其输入，结束失败则保留事务文件。
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            Interlocked.Exchange(ref _state, 2);
            await DirectoryFiles.DeletePreparedAsync(work).ConfigureAwait(false);
            return new UpdateResult(UpdateResultStatus.Failed, UpdatePhase.WaitingForExit,
                "The helper did not acknowledge the handoff within ten seconds and was stopped. The application can keep running.");
        }
    }

    /// <inheritdoc />
    public async Task<UpdateResult> CancelAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _state, 2, 0) != 0)
            return new UpdateResult(UpdateResultStatus.Failed, UpdatePhase.None, "The handoff was already used.");
        try { await DirectoryFiles.DeletePreparedAsync(work).ConfigureAwait(false); }
        finally { owner.Dispose(); }
        return new UpdateResult(UpdateResultStatus.Cancelled, UpdatePhase.Preparing);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _state, 2, 0) != 0) return;
        try { await DirectoryFiles.DeletePreparedAsync(work).ConfigureAwait(false); }
        finally { owner.Dispose(); }
    }

    /// <summary>
    /// 以操作目录作为工作目录直接启动 helper，参数逐项传递，不经过命令解释器。
    /// </summary>
    internal static ProcessStartInfo StartInfo(string helper, string work, params string[] args)
    {
        var start = new ProcessStartInfo(helper) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return start;
    }
}
