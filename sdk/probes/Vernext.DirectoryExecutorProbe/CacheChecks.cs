using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using IO = System.IO.Directory;

namespace Vernext.DirectoryExecutorProbe;

/// <summary>
/// 通过公开 SDK 和隔离 HTTP 服务检查缓存及发布历史。
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// 从公开管理器验证缓存复用、真实 HTTP 续传、跨进程占用、淘汰和历史查询。
    /// </summary>
    private static async Task CheckCacheAsync(string root)
    {
        IO.CreateDirectory(root);
        await using var server = new CacheServer(Enumerable.Repeat((byte)'a', 256 * 1024).ToArray());
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var candidate = CacheCandidate(server);
        var directory = Path.Combine(root, "main");
        using var downloader = new UpdateFileDownloader(http, directory, maxBytes: 300 * 1024);
        using IUpdateManager manager = UpdateManager.Create(new FixedChecker(candidate), fileProvider: downloader, executor: new CapturingExecutor());
        Require(await manager.GetDownloadCacheInfoAsync() is { TotalBytes: 0 } &&
            await manager.ClearDownloadCacheAsync() is { DeletedBytes: 0 } && !IO.Exists(directory), "An empty cache created files.");
        Require(await manager.GetHistoryAsync() is null, "A checker without history must report unsupported.");

        string payload;
        using (var file = await downloader.GetFileAsync(candidate))
        {
            payload = file.FilePath;
            await new Sha256Verifier().VerifyAsync(candidate, file);
            Require(!file.WasCached && await manager.GetDownloadCacheInfoAsync() is { TotalBytes: 262144, InUseBytes: 262144 },
                "A fresh download was not protected by its use lease.");
            Require(await manager.ClearDownloadCacheAsync() is { DeletedBytes: 0, SkippedFiles: 1 }, "Clear deleted an active file.");
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await AssertThrowsAsync<OperationCanceledException>(() => downloader.GetFileAsync(candidate, cancellationToken: cancel.Token));
        }
        var requests = server.Requests;
        using (var file = await downloader.GetFileAsync(CacheCandidate(server, "?token=changed")))
        {
            Require(file.WasCached && server.Requests == requests, "A complete cache was downloaded again after URL rotation.");
            await new Sha256Verifier().VerifyAsync(candidate, file);
        }

        // 同一摘要的坏旧内容只能完整重取一次；刚下载的坏内容不能自行循环。
        await File.WriteAllBytesAsync(payload, new byte[server.Bytes.Length]);
        await using (var handoff = await manager.DownloadAndPrepareAsync(candidate))
            Require(server.Requests == ++requests, "A corrupt complete cache was not fetched exactly once.");
        await File.WriteAllBytesAsync(payload, new byte[17]);
        await using (var handoff = await manager.DownloadAndPrepareAsync(candidate))
            Require(server.Requests == ++requests, "A cache with the wrong length was not replaced.");
        await File.WriteAllBytesAsync(payload, new byte[400 * 1024]);
        await using (var handoff = await manager.DownloadAndPrepareAsync(candidate))
            Require(server.Requests == ++requests, "Oversized old cache prevented a legal update from being fetched.");
        await File.WriteAllBytesAsync(payload, new byte[server.Bytes.Length]);
        server.Corrupt = true;
        await AssertThrowsAsync<UpdateFileIntegrityException>(() => manager.DownloadAndPrepareAsync(candidate));
        Require(server.Requests == ++requests && !File.Exists(payload), "A corrupt replacement retried or survived verification.");
        await AssertThrowsAsync<UpdateFileIntegrityException>(() => manager.DownloadAndPrepareAsync(candidate));
        Require(server.Requests == ++requests, "A fresh bad response was retried.");
        server.Corrupt = false;

        // 清理可以从下载进度、验证和准备中调用，不争用长时间的下载锁。
        var observed = false;
        using (var file = await downloader.GetFileAsync(candidate, new InlineProgress(progress =>
        {
            if (progress.CompletedBytes == 0 || observed) return;
            observed = true;
            Require(manager.ClearDownloadCacheAsync().GetAwaiter().GetResult() is { SkippedFiles: 1 }, "Downloading cache was cleared.");
        }))) { }
        using (var verifying = UpdateManager.Create(new FixedChecker(candidate), fileProvider: downloader,
            fileVerifier: new SnapshotVerifier(_ => Require(manager.ClearDownloadCacheAsync().GetAwaiter().GetResult() is { SkippedFiles: 1 },
                "Verifying cache was cleared.")), executor: new CacheExecutor(manager)))
        await using (var handoff = await verifying.DownloadAndPrepareAsync(candidate)) { }
        Require(observed && await manager.GetDownloadCacheInfoAsync() is { InUseBytes: 0, ReclaimableBytes: 262144 }, "Released cache stayed active.");
        using (var failing = UpdateManager.Create(new FixedChecker(candidate), fileProvider: downloader, executor: new FailingExecutor()))
            await AssertThrowsAsync<IOException>(() => failing.DownloadAndPrepareAsync(candidate));
        Require(File.Exists(payload), "An installation failure invalidated valid cached bytes.");

        await CheckResumeAsync(root, server, http, candidate);
        await CheckCacheProcessesAsync(root, server, http, candidate);
        await CheckCacheEvictionAsync(root, server, http, candidate);
        await CheckFailedEvictionAsync(root, server, http, candidate);
        await CheckHistoryAsync(server, http);
        await CheckCacheLayoutAsync(root, server, downloader, candidate, directory, payload);
        using var local = UpdateManager.Create(new FixedChecker(candidate),
            fileProvider: new LocalFileProvider(Path.Combine(directory, "application.log")), executor: new CapturingExecutor());
        Require(await local.GetDownloadCacheInfoAsync() is null && await local.ClearDownloadCacheAsync() is null,
            "Unsupported cache operations must remain distinct from an empty cache.");
        Console.WriteLine("Cache/history: real HTTP reuse, resume, crash remnants, cross-process exclusion, cleanup, eviction and manager history passed.");
    }

    /// <summary>
    /// 核对锁与条目分开回收、归属冲突和中断后留下的空标记，保护显式目录中的其他文件。
    /// </summary>
    private static async Task CheckCacheLayoutAsync(string root, CacheServer server, UpdateFileDownloader downloader,
        UpdateCandidate candidate, string directory, string payload)
    {
        var entry = Path.GetDirectoryName(payload)!;
        var lockPath = Path.Combine(directory, "locks", $"{candidate.Artifact!.Sha256!.ToLowerInvariant()}.lock");
        var marker = Path.Combine(entry, ".vernext-owner");
        Require(Path.GetDirectoryName(entry) == Path.Combine(directory, "entries") && File.Exists(lockPath) &&
            new FileInfo(marker).Length == 0, "The cache did not separate coordination from owned data.");
        var lockTimestamp = File.GetLastWriteTimeUtc(lockPath);
        var unrelated = Path.Combine(directory, "application.log");
        await File.WriteAllTextAsync(unrelated, "keep");
        Require(await downloader.ClearDownloadCacheAsync() is { DeletedBytes: 262144, Errors.Count: 0 } &&
            File.Exists(unrelated) && File.Exists(lockPath) && !IO.Exists(entry),
            "Clear failed to remove owned data or touched unrelated files or the lock.");

        IO.CreateDirectory(entry);
        await File.WriteAllTextAsync(payload, "foreign content");
        var requests = server.Requests;
        Require(await downloader.GetDownloadCacheInfoAsync() is { TotalBytes: 0 } &&
            await downloader.ClearDownloadCacheAsync() is { DeletedBytes: 0, Errors.Count: 0 },
            "An existing lock proved ownership of a new unmarked directory.");
        await AssertThrowsAsync<IOException>(() => downloader.GetFileAsync(candidate));
        Require(await File.ReadAllTextAsync(payload) == "foreign content" && !File.Exists(marker) &&
            server.Requests == requests, "A download claimed an unknown nonempty directory.");
        await File.WriteAllTextAsync(marker, "foreign");
        Require(await downloader.ClearDownloadCacheAsync() is { DeletedBytes: 0, Errors.Count: 0 } &&
            await File.ReadAllTextAsync(payload) == "foreign content", "A nonempty marker established ownership.");
        await AssertThrowsAsync<IOException>(() => downloader.GetFileAsync(candidate));
        File.Delete(payload);

        // 模拟创建归属标记后立即中断。空标记有效，清理可回收未写入正文的条目。
        using (File.Create(marker)) { }
        Require(await downloader.ClearDownloadCacheAsync() is { DeletedBytes: 0, Errors.Count: 0 } &&
            !IO.Exists(entry), "An empty ownership marker could not be reclaimed.");
        IO.CreateDirectory(entry);
        using (var file = await downloader.GetFileAsync(candidate))
        {
            Require(!file.WasCached && File.GetLastWriteTimeUtc(lockPath) == lockTimestamp &&
                new FileInfo(marker).Length == 0, "An empty entry could not be claimed with the original lock.");
            await new Sha256Verifier().VerifyAsync(candidate, file);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            await CheckCachePermissionsAsync(downloader, directory);
            await CheckLinkedCacheMarkerAsync(root, candidate);
            var outside = Path.Combine(root, "outside");
            IO.CreateDirectory(outside);
            var keep = Path.Combine(outside, "payload");
            await File.WriteAllTextAsync(keep, "keep");
            using (File.Create(Path.Combine(outside, ".vernext-owner"))) { }
            IO.CreateSymbolicLink(Path.Combine(directory, "entries", new string('0', 64)), outside);
            Require(await downloader.ClearDownloadCacheAsync() is { DeletedBytes: 262144, Errors.Count: 1 } &&
                await File.ReadAllTextAsync(keep) == "keep", "A linked entry interrupted other cleanup or touched outside files.");
        }
    }

    /// <summary>
    /// 指向空文件的符号链接不能充当缓存归属标记。
    /// </summary>
    private static async Task CheckLinkedCacheMarkerAsync(string root, UpdateCandidate candidate)
    {
        var directory = Path.Combine(root, "linked-marker");
        using var downloader = new UpdateFileDownloader(directory: directory);
        var entry = IO.CreateDirectory(Path.Combine(directory, "entries", candidate.Artifact!.Sha256!.ToLowerInvariant())).FullName;
        var marker = Path.Combine(entry, ".vernext-owner");
        var outside = Path.Combine(directory, "empty");
        using (File.Create(outside)) { }
        File.CreateSymbolicLink(marker, outside);
        await AssertThrowsAsync<InvalidDataException>(() => downloader.GetFileAsync(candidate));
        Require(await downloader.ClearDownloadCacheAsync() is { Errors.Count: 1 } && File.Exists(outside),
            "A linked ownership marker allowed cache cleanup.");
    }

    /// <summary>
    /// 在已存在的缓存上验证权限错误。具有权限绕过能力的进程跳过此用例。
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task CheckCachePermissionsAsync(UpdateFileDownloader downloader, string directory)
    {
        var mode = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, UnixFileMode.None);
        try
        {
            try { _ = IO.GetDirectories(directory); }
            catch (UnauthorizedAccessException)
            {
                await AssertThrowsAsync<UnauthorizedAccessException>(() => downloader.GetDownloadCacheInfoAsync());
                await AssertThrowsAsync<UnauthorizedAccessException>(() => downloader.ClearDownloadCacheAsync());
                Console.WriteLine("Cache permissions: inaccessible root reported by statistics and cleanup.");
                return;
            }
            Console.WriteLine("Cache permissions: skipped because the test process can traverse mode 000.");
        }
        finally { File.SetUnixFileMode(directory, mode); }
    }

    /// <summary>
    /// 验证断网、取消后续传及服务器返回完整响应和错误范围时的处理。
    /// </summary>
    private static async Task CheckResumeAsync(string root, CacheServer server, HttpClient http, UpdateCandidate candidate)
    {
        foreach (var mode in new[] { "range", "full", "wrong-range", "cancel", "complete-cancel", "corrupt-prefix" })
        {
            using var downloader = new UpdateFileDownloader(http, Path.Combine(root, mode));
            if (mode is "cancel" or "complete-cancel")
            {
                using var cancel = new CancellationTokenSource();
                await AssertThrowsAsync<OperationCanceledException>(() => downloader.GetFileAsync(candidate,
                    new InlineProgress(p => { if (p.CompletedBytes >= (mode == "cancel" ? 65536 : 262144)) cancel.Cancel(); }), cancel.Token));
            }
            else
            {
                server.DropNext = true;
                await AssertThrowsAsync<IOException>(() => downloader.GetFileAsync(candidate));
            }
            var partial = (await downloader.GetDownloadCacheInfoAsync())!.TotalBytes;
            Require(mode == "complete-cancel" ? partial == 262144 : partial is > 0 and < 262144,
                "An interrupted download did not retain the written bytes.");
            if (mode == "corrupt-prefix")
            {
                var path = IO.EnumerateFiles(Path.Combine(root, mode), "payload", SearchOption.AllDirectories).Single();
                using (var damaged = File.OpenWrite(path)) damaged.WriteByte(0);
                var requests = server.Requests;
                using var manager = UpdateManager.Create(new FixedChecker(candidate), fileProvider: downloader, executor: new CapturingExecutor());
                await using var prepared = await manager.DownloadAndPrepareAsync(candidate);
                Require(server.Requests == requests + 2 && server.LastRange is null, "Corrupt resumed bytes did not trigger one complete replacement.");
                continue;
            }
            server.IgnoreRange = mode == "full";
            server.WrongRange = mode == "wrong-range";
            if (server.WrongRange)
            {
                await AssertThrowsAsync<InvalidDataException>(() => downloader.GetFileAsync(candidate));
                Require((await downloader.GetDownloadCacheInfoAsync())!.TotalBytes == partial, "A wrong response range modified the prefix.");
                server.WrongRange = false;
            }
            using (var file = await downloader.GetFileAsync(candidate))
            {
                Require(server.LastRange == $"bytes={partial}-" && server.LastIfRange == "\"archive\"", "Resume headers were not sent.");
                Require(file.WasCached == !server.IgnoreRange, "A full response must replace, rather than append to, a partial file.");
                await new Sha256Verifier().VerifyAsync(candidate, file);
            }
            server.IgnoreRange = false;
        }
    }

    /// <summary>
    /// 验证实际进程中断续传、归档间互不阻塞、同一条目并发清理及清理后重取。
    /// </summary>
    private static async Task CheckCacheProcessesAsync(string root, CacheServer server, HttpClient http, UpdateCandidate candidate)
    {
        var directory = Path.Combine(root, "process");
        var ready = Path.Combine(root, "ready");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using (var child = StartApplication(AppContext.BaseDirectory, root, "--cache-worker", directory, server.Url.AbsoluteUri,
            candidate.Artifact!.Sha256!, "interrupt", ready))
        {
            await WaitForExitAsync(child, timeout.Token);
            Require(child.ExitCode == 0, "The interrupted cache worker failed.");
        }
        using var downloader = new UpdateFileDownloader(http, directory);
        var partial = (await downloader.GetDownloadCacheInfoAsync())!.TotalBytes;
        Require(partial is > 0 and < 262144, "Process exit lost the partial file.");
        using (var file = await downloader.GetFileAsync(candidate))
        {
            Require(server.LastRange == $"bytes={partial}-", "A new process did not resume the previous download.");
            await new Sha256Verifier().VerifyAsync(candidate, file);
        }
        server.Bytes[0] = (byte)'b';
        string idlePath;
        try
        {
            using (var other = await downloader.GetFileAsync(CacheCandidate(server)))
                idlePath = other.FilePath;
        }
        finally { server.Bytes[0] = (byte)'a'; }

        using (var child = StartApplication(AppContext.BaseDirectory, root, "--cache-worker", directory, server.Url.AbsoluteUri,
            candidate.Artifact!.Sha256!, "hold", ready))
        {
            try
            {
                await WaitForCacheSignalAsync(child, ready, timeout.Token);
                Require(await downloader.GetDownloadCacheInfoAsync() is { TotalBytes: 524288, InUseBytes: 262144 } &&
                    await downloader.ClearDownloadCacheAsync() is { DeletedBytes: 262144, SkippedFiles: 1, Errors.Count: 0 } &&
                    !File.Exists(idlePath), "Clear did not skip an active archive and reclaim a different idle archive.");
                var requests = server.Requests;
                using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await AssertThrowsAsync<OperationCanceledException>(() => downloader.GetFileAsync(candidate, cancellationToken: cancel.Token));
                Require(server.Requests == requests, "Same-archive contention started a second download.");
            }
            finally
            {
                await File.WriteAllTextAsync(ready + ".stop", "stop");
                await WaitForExitAsync(child, timeout.Token);
            }
            Require(child.ExitCode == 0, "The holding cache worker failed.");
        }
        var clearReady = Path.Combine(root, "clear-ready");
        using (var child = StartApplication(AppContext.BaseDirectory, root, "--cache-worker", directory, server.Url.AbsoluteUri,
            candidate.Artifact!.Sha256!, "clear", clearReady))
        {
            DownloadCacheClearResult? local = null;
            try
            {
                await WaitForCacheSignalAsync(child, clearReady, timeout.Token);
                await File.WriteAllTextAsync(clearReady + ".stop", "clear", timeout.Token);
                local = await downloader.ClearDownloadCacheAsync(timeout.Token);
            }
            finally { await WaitForExitAsync(child, timeout.Token); }

            Require(child.ExitCode == 0 && local is { Errors.Count: 0 }, "Concurrent cleanup failed.");
            var childBytes = long.Parse(await File.ReadAllTextAsync(clearReady + ".bytes", timeout.Token), CultureInfo.InvariantCulture);
            Require(local!.DeletedBytes + childBytes == 262144 && await downloader.GetDownloadCacheInfoAsync() is { TotalBytes: 0 },
                "Concurrent cleanup counted one archive twice or missed the idle archive.");
        }
        var afterClear = server.Requests;
        using var fresh = await downloader.GetFileAsync(candidate, cancellationToken: timeout.Token);
        Require(!fresh.WasCached && server.Requests == afterClear + 1, "An archive could not be reacquired after concurrent cleanup.");
        await new Sha256Verifier().VerifyAsync(candidate, fresh, cancellationToken: timeout.Token);
    }

    /// <summary>
    /// 等待测试进程进入约定阶段，在异常退出时报告失败。
    /// </summary>
    private static async Task WaitForCacheSignalAsync(Process process, string path, CancellationToken token)
    {
        while (!File.Exists(path))
        {
            Require(!process.HasExited, $"The cache worker exited before signaling {Path.GetFileName(path)}.");
            await Task.Delay(25, token);
        }
    }

    /// <summary>
    /// 缓存子进程通过公开下载器中断写入、参与清理或持有已完成文件。
    /// </summary>
    private static async Task CacheWorkerAsync(string directory, string url, string hash, string mode, string ready)
    {
        using var downloader = new UpdateFileDownloader(directory: directory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (mode == "clear")
        {
            await File.WriteAllTextAsync(ready, "ready");
            while (!File.Exists(ready + ".stop")) await Task.Delay(25, timeout.Token);
            var result = await downloader.ClearDownloadCacheAsync(timeout.Token);
            Require(result is { Errors.Count: 0 }, "The cache worker failed to clear idle entries.");
            await File.WriteAllTextAsync(ready + ".bytes", result!.DeletedBytes.ToString(CultureInfo.InvariantCulture));
            return;
        }
        var candidate = new UpdateCandidate("2.0", new UpdateArtifact(new Uri(url), 262144, hash));
        if (mode == "fresh") await File.WriteAllTextAsync(ready + ".started", "started");
        using var file = await downloader.GetFileAsync(candidate, new InlineProgress(p =>
        {
            if (mode == "interrupt" && p.CompletedBytes >= 65536) Environment.Exit(0);
        }), timeout.Token);
        if (mode == "fresh") Require(!file.WasCached, "A waiting process reused a zero-budget file.");
        await new Sha256Verifier().VerifyAsync(candidate, file);
        await File.WriteAllTextAsync(ready, "ready");
        while (!File.Exists(ready + ".stop")) await Task.Delay(25, timeout.Token);
    }

    /// <summary>
    /// 零预算不阻断合法下载，过期闲置文件自动清除；直建和 DI 使用同一配置。
    /// </summary>
    private static async Task CheckCacheEvictionAsync(string root, CacheServer server, HttpClient http, UpdateCandidate candidate)
    {
        var zeroDirectory = Path.Combine(root, "zero");
        using (var none = new UpdateFileDownloader(http, zeroDirectory, maxCacheBytes: 0))
        {
            var zeroRemnant = CreateMarkedEntry(zeroDirectory, '4');
            using (var file = await none.GetFileAsync(candidate))
                Require(File.Exists(file.FilePath) && !IO.Exists(zeroRemnant.Entry) && File.Exists(zeroRemnant.Lock),
                    "Zero budget blocked a download or missed an empty remnant.");
            Require(await none.GetDownloadCacheInfoAsync() is { TotalBytes: 0 }, "Zero budget retained idle bytes.");

            using var releasing = await none.GetFileAsync(candidate);
            var ready = Path.Combine(root, "zero-ready");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var child = StartApplication(AppContext.BaseDirectory, root, "--cache-worker", zeroDirectory,
                server.Url.AbsoluteUri, candidate.Artifact!.Sha256!, "fresh", ready);
            try
            {
                await WaitForCacheSignalAsync(child, ready + ".started", timeout.Token);
                var beforeRelease = server.Requests;
                releasing.Dispose();
                await WaitForCacheSignalAsync(child, ready, timeout.Token);
                Require(server.Requests == beforeRelease + 1 && await none.GetDownloadCacheInfoAsync() is { InUseBytes: 262144 },
                    "The waiting process did not fetch fresh bytes after the zero-budget release.");
            }
            finally
            {
                await File.WriteAllTextAsync(ready + ".stop", "stop");
                await WaitForExitAsync(child, timeout.Token);
            }
            Require(child.ExitCode == 0, "The zero-budget cache worker failed.");
        }
        var directory = Path.Combine(root, "expiry");
        using var expiring = new UpdateFileDownloader(http, directory, cacheRetention: TimeSpan.FromDays(1));
        string old;
        using (var file = await expiring.GetFileAsync(candidate)) old = file.FilePath;
        File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(old)!, "record.json"), DateTime.UtcNow.AddDays(-2));
        var requests = server.Requests;
        using (var file = await expiring.GetFileAsync(candidate))
            Require(!file.WasCached && server.Requests == requests + 1, "Expired idle content was reused.");

        // 无锁初扫不能为正常条目建锁。缺记录的空残项则须取得新锁后回收。
        var warm = CreateMarkedEntry(directory, '1');
        await File.WriteAllTextAsync(Path.Combine(warm.Entry, "record.json"), "{}");
        using (var file = await expiring.GetFileAsync(candidate))
            Require(file.WasCached && !File.Exists(warm.Lock), "An under-budget cache locked a fresh entry.");
        var empty = CreateMarkedEntry(directory, '2');
        using (var file = await expiring.GetFileAsync(candidate))
            Require(file.WasCached && !IO.Exists(empty.Entry) && File.Exists(empty.Lock) &&
                IO.Exists(warm.Entry) && !File.Exists(warm.Lock), "Expiry did not lock and remove only the empty remnant.");

        var budgetDirectory = Path.Combine(root, "budget");
        using (var budget = new UpdateFileDownloader(http, budgetDirectory, maxCacheBytes: 300 * 1024))
        {
            string first;
            using (var file = await budget.GetFileAsync(candidate)) first = file.FilePath;
            File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(first)!, "record.json"), DateTime.UtcNow.AddMinutes(-1));
            server.Bytes[0] = (byte)'b';
            try
            {
                using (var second = await budget.GetFileAsync(CacheCandidate(server)))
                {
                    Require(File.Exists(first) && await budget.GetDownloadCacheInfoAsync() is { InUseBytes: 262144, TotalBytes: 524288 },
                        "The idle budget counted the active archive.");
                    // 两个归档同时可见时再次触发入口 Trim，闲置量仍只有 256 KiB。
                    var remnant = CreateMarkedEntry(budgetDirectory, '3');
                    requests = server.Requests;
                    using (var hit = await budget.GetFileAsync(candidate))
                        Require(hit.WasCached && server.Requests == requests && !IO.Exists(remnant.Entry) && File.Exists(remnant.Lock),
                            "The busy archive caused false eviction or prevented empty remnant cleanup.");
                    File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(first)!, "record.json"), DateTime.UtcNow.AddMinutes(-1));
                }
                Require(!File.Exists(first) && await budget.GetDownloadCacheInfoAsync() is { TotalBytes: 262144 },
                    "The idle budget did not evict the least recently used archive.");
            }
            finally { server.Bytes[0] = (byte)'a'; }
        }

        foreach (var di in new[] { false, true })
        {
            var options = new UpdateOptions { DownloadDirectory = Path.Combine(root, "options-" + di), MaxCacheBytes = 0 };
            var registrations = new ServiceCollection();
            registrations.AddSingleton<IUpdateChecker>(new FixedChecker(candidate));
            registrations.AddSingleton<IUpdateExecutor>(new CapturingExecutor());
            registrations.AddVernext(options);
            using var services = registrations.BuildServiceProvider();
            using var direct = UpdateManager.Create(new FixedChecker(candidate), options, executor: new CapturingExecutor());
            var manager = di ? services.GetRequiredService<IUpdateManager>() : direct;
            await using var handoff = await manager.DownloadAndPrepareAsync(candidate);
            Require(await manager.GetDownloadCacheInfoAsync() is { TotalBytes: 0 }, "Cache options did not reach the default downloader.");
        }
    }

    /// <summary>
    /// 过期正文无法删除时继续淘汰其他闲置归档；仅残留元数据时不再占用预算。
    /// </summary>
    private static async Task CheckFailedEvictionAsync(string root, CacheServer server, HttpClient http, UpdateCandidate candidate)
    {
        foreach (var blockPayload in new[] { true, false })
        {
            var directory = Path.Combine(root, blockPayload ? "blocked-payload" : "blocked-record");
            using var cache = new UpdateFileDownloader(http, directory, maxCacheBytes: 300 * 1024);
            var expired = CreateMarkedEntry(directory, '1').Entry;
            var fresh = CreateMarkedEntry(directory, '2').Entry;
            foreach (var entry in new[] { expired, fresh })
            {
                await File.WriteAllBytesAsync(Path.Combine(entry, "payload"), server.Bytes);
                await File.WriteAllTextAsync(Path.Combine(entry, "record.json"), "{}");
            }
            File.SetLastWriteTimeUtc(Path.Combine(expired, "record.json"), DateTime.UtcNow.AddDays(-8));
            var payload = Path.Combine(expired, "payload");
            if (!blockPayload) IO.CreateDirectory(Path.Combine(expired, "record.tmp"));
            using var held = blockPayload && OperatingSystem.IsWindows()
                ? new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            var mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(expired);
            try
            {
                if (blockPayload && !OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(expired, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    try
                    {
                        using var probe = File.Create(Path.Combine(expired, "write-test"));
                        Console.WriteLine("Cache eviction: skipped blocked payload because the process can write to mode 500.");
                        continue;
                    }
                    catch (UnauthorizedAccessException) { }
                }
                // 只观察入口清理，当前下载尚未归还，不参与这两个闲置归档的预算。
                using var file = await cache.GetFileAsync(candidate);
                Require(File.Exists(payload) == blockPayload && File.Exists(Path.Combine(expired, ".vernext-owner")) &&
                    File.Exists(Path.Combine(fresh, "payload")) == !blockPayload,
                    "The idle budget did not reflect the bytes left after a failed expiry cleanup.");
            }
            finally
            {
                if (blockPayload && !OperatingSystem.IsWindows()) File.SetUnixFileMode(expired, mode);
            }
        }
    }

    /// <summary>
    /// 模拟只留下零长度归属标记的目录，不预建协调锁。
    /// </summary>
    private static (string Entry, string Lock) CreateMarkedEntry(string directory, char digit)
    {
        var key = new string(digit, 64);
        var entry = IO.CreateDirectory(Path.Combine(directory, "entries", key)).FullName;
        using (File.Create(Path.Combine(entry, ".vernext-owner"))) { }
        return (entry, Path.Combine(directory, "locks", key + ".lock"));
    }

    /// <summary>
    /// 通用历史不要求服务身份；标准服务仍核对身份、分页和真实失败。
    /// </summary>
    private static async Task CheckHistoryAsync(CacheServer server, HttpClient http)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var checker = JsonUpdateChecker.FromService(new UpdateOptions
        {
            ServiceAddress = server.Url, ApplicationId = "probe", Channel = "stable", RuntimeIdentifier = "win-x64",
            PublicKeyPem = key.ExportSubjectPublicKeyInfoPem()
        }, http);
        using IUpdateManager manager = UpdateManager.Create(checker, executor: new CapturingExecutor());
        server.History = """{"appId":"probe","channel":"stable","rid":"win-x64","items":[{"version":"2.0","publishedAt":"2026-11-19T00:00:00Z","notes":"release","packageSize":42}],"nextOffset":1}""";
        Require(await manager.GetHistoryAsync() is { Items.Length: 1, NextOffset: 1 } && server.LastTarget.EndsWith("/history?offset=0", StringComparison.Ordinal),
            "Manager history did not query the service.");
        server.History = """{"appId":"probe","channel":"stable","rid":"win-x64","items":[],"nextOffset":null}""";
        Require(await manager.GetHistoryAsync(1) is { Items.Length: 0, NextOffset: null }, "An empty history became unsupported.");
        server.History = server.History.Replace("probe", "other", StringComparison.Ordinal);
        await AssertThrowsAsync<InvalidDataException>(() => manager.GetHistoryAsync());
        server.History = "error";
        await AssertThrowsAsync<HttpRequestException>(() => manager.GetHistoryAsync());
        server.History = null;
        using var custom = UpdateManager.Create(new HistoryChecker(), executor: new CapturingExecutor());
        Require((await custom.GetHistoryAsync())?.Items.Single() is { Version: "custom", PublishedAt: null, PackageSize: null },
            "A custom history required service-specific fields.");
        using var plain = new JsonUpdateChecker(server.Url, http);
        using var unsupported = UpdateManager.Create(plain, executor: new CapturingExecutor());
        Require(await unsupported.GetHistoryAsync() is null, "A plain latest-only feed pretended to support history.");
    }

    /// <summary>
    /// 创建带可信摘要的公开候选，URL 的查询参数可以变化。
    /// </summary>
    private static UpdateCandidate CacheCandidate(CacheServer server, string suffix = "") => new("2.0",
        new UpdateArtifact(new Uri(server.Url.AbsoluteUri + suffix), server.Bytes.Length, Convert.ToHexString(SHA256.HashData(server.Bytes))));

    /// <summary>
    /// 准备期间通过公开管理器清理缓存，证明使用权覆盖整个消费阶段。
    /// </summary>
    private sealed class CacheExecutor(IUpdateManager manager) : IUpdateExecutor
    {
        /// <inheritdoc />
        public async Task<IUpdateHandoff> PrepareAsync(VerifiedUpdateFile verifiedFile, IProgress<UpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Require(await manager.ClearDownloadCacheAsync(cancellationToken) is { SkippedFiles: 1 }, "Preparing cache was cleared.");
            Require(File.Exists(verifiedFile.File.FilePath), "Preparation lost its archive.");
            return new PreparedHandoff();
        }
    }

    /// <summary>
    /// 自有来源仅返回版本展示数据，不依赖 Vernext Server 的身份字段。
    /// </summary>
    private sealed class HistoryChecker : IUpdateChecker
    {
        /// <inheritdoc />
        public Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.NoRelease));
        /// <inheritdoc />
        public Task<UpdateHistory?> GetHistoryAsync(int offset = 0, CancellationToken cancellationToken = default)
            => Task.FromResult<UpdateHistory?>(new() { Items = [new("custom")] });
    }

    /// <summary>
    /// 最小真实 HTTP 服务，逐次记录续传请求，并可主动断开或返回协议错误。
    /// </summary>
    private sealed class CacheServer : IAsyncDisposable
    {
        /// <summary>
        /// 本机临时端口监听器。
        /// </summary>
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        /// <summary>
        /// 终止等待中的接收与写入。
        /// </summary>
        private readonly CancellationTokenSource _stop = new();
        /// <summary>
        /// 服务循环，释放时等待结束。
        /// </summary>
        private readonly Task _serving;
        /// <summary>
        /// 请求数与响应输入，供公共行为断言使用。
        /// </summary>
        internal int Requests;
        /// <summary>
        /// 下一次响应只发送部分字节。
        /// </summary>
        internal bool DropNext;
        /// <summary>
        /// 模拟忽略 Range 的普通服务器。
        /// </summary>
        internal bool IgnoreRange;
        /// <summary>
        /// 模拟不匹配的 Content-Range。
        /// </summary>
        internal bool WrongRange;
        /// <summary>
        /// 模拟同长度的错误归档。
        /// </summary>
        internal bool Corrupt;
        /// <summary>
        /// 历史接口的 JSON 或 error 状态。
        /// </summary>
        internal string? History;
        /// <summary>
        /// 最近请求中的范围头。
        /// </summary>
        internal string? LastRange;
        /// <summary>
        /// 最近请求中的实体条件头。
        /// </summary>
        internal string? LastIfRange;
        /// <summary>
        /// 最近请求的相对地址。
        /// </summary>
        internal string LastTarget = "";
        /// <summary>
        /// 原始归档内容。
        /// </summary>
        internal byte[] Bytes { get; }
        /// <summary>
        /// 本机服务根地址。
        /// </summary>
        internal Uri Url { get; }

        /// <summary>
        /// 立即监听临时端口，不访问外部网络。
        /// </summary>
        internal CacheServer(byte[] bytes)
        {
            Bytes = bytes;
            _listener.Start();
            Url = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _serving = ServeAsync();
        }

        /// <summary>
        /// 接收短连接 HTTP 请求，按实际请求头生成完整或分段正文。
        /// </summary>
        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    LastTarget = (await reader.ReadLineAsync(_stop.Token))!.Split(' ')[1];
                    LastRange = LastIfRange = null;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_stop.Token)))
                    {
                        if (line.StartsWith("Range: ", StringComparison.OrdinalIgnoreCase)) LastRange = line[7..];
                        if (line.StartsWith("If-Range: ", StringComparison.OrdinalIgnoreCase)) LastIfRange = line[10..];
                    }
                    Interlocked.Increment(ref Requests);
                    var bytes = LastTarget.Contains("/history?", StringComparison.Ordinal)
                        ? Encoding.UTF8.GetBytes(History ?? "{}") : Corrupt ? new byte[Bytes.Length] : Bytes;
                    var offset = LastRange is not null && !IgnoreRange ? int.Parse(LastRange[6..^1], CultureInfo.InvariantCulture) : 0;
                    var status = History == "error" ? "500 Error" : offset >= bytes.Length ? "416 Range" : offset > 0 ? "206 Partial Content" : "200 OK";
                    var range = offset >= bytes.Length ? $"Content-Range: bytes */{bytes.Length}\r\n" : offset > 0
                        ? $"Content-Range: bytes {offset + (WrongRange ? 1 : 0)}-{bytes.Length - 1}/{bytes.Length}\r\n" : "";
                    var count = Math.Max(0, bytes.Length - offset);
                    var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {count}\r\n{range}ETag: \"archive\"\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headers, _stop.Token);
                    if (DropNext) { DropNext = false; count = Math.Min(count, 65536); }
                    if (count > 0) await stream.WriteAsync(bytes.AsMemory(offset, count), _stop.Token);
                }
                catch (Exception error) when (error is IOException or SocketException) { }
            }
        }

        /// <summary>
        /// 关闭本探针的监听器并收尾服务循环。
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try { await _serving; }
            catch (Exception error) when (error is OperationCanceledException or SocketException) { }
            _stop.Dispose();
        }
    }
}
