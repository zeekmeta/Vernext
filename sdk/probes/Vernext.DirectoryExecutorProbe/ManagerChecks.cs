using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Vernext.Directory;
using IO = System.IO.Directory;

namespace Vernext.DirectoryExecutorProbe;

/// <summary>
/// 目录执行器探针中的管理器接入检查，覆盖直接构造、便捷入口与 DI。
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// 验证候选透传、资源归属、取消与失败清理、DI 注册顺序和检查下载凭据隔离。
    /// </summary>
    private static async Task CheckManagerAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "vernext-manager-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var archive = Path.Combine(root, "archive");
            await File.WriteAllTextAsync(archive, "authenticated archive");
            var candidate = await CreateCandidateAsync(archive, new Uri("https://download.test/package"));
            var checker = new FixedChecker(candidate);
            var untouched = Path.Combine(root, "check-only-target");
            using (var checkOnly = UpdateManager.Create(checker, new UpdateOptions { TargetDirectory = untouched }))
            {
                await checkOnly.CheckAsync();
                Require(!System.IO.Directory.Exists(untouched) && !System.IO.Directory.Exists(TransactionDirectory(untouched)),
                    "Checking for updates created a local installation or released the helper.");
            }
            var provider = new CopyFileProvider(archive, root);
            var executor = new CapturingExecutor();
            using (var manager = UpdateManager.Create(checker, fileProvider: provider, executor: executor))
            {
                Require(ReferenceEquals((await manager.CheckAsync()).Update, candidate), "The selected candidate was replaced.");
                Require(manager.CurrentVersion == Assembly.GetEntryAssembly()!
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
                    "Current version must come from the application entry assembly.");
                Require(checker.CurrentVersion == manager.CurrentVersion, "Displayed and checked versions must agree.");
                await using var prepared = await manager.DownloadAndPrepareAsync(candidate);
                Require(executor.Payload == "authenticated archive" && !File.Exists(provider.LastPath),
                    "The executor must consume the file before the manager releases it.");
            }
            Require(checker.Disposed == 0 && provider.Disposed == 0 && executor.Disposed == 0,
                "Create disposed borrowed components.");

            // 自定义检查器可以选择回退版本或非 SemVer 标签，编排不能再次筛选。
            var customCandidate = new UpdateCandidate("company-build");
            var customChecker = new FixedChecker(customCandidate);
            foreach (var currentVersion in new[] { "other-build", "1.2.3-rc.2+customer" })
            using (IUpdateManager manager = new UpdateManager(customChecker, provider,
                new Sha256Verifier(), executor, new UpdateOptions { CurrentVersion = currentVersion }))
            {
                Require(ReferenceEquals((await manager.CheckAsync()).Update, customCandidate), "Manager filtered a custom candidate.");
                Require(manager.CurrentVersion == currentVersion && customChecker.CurrentVersion == currentVersion,
                    "The configured version must be exposed and forwarded without normalization.");
            }

            using (var manager = UpdateManager.Create(checker, fileProvider: provider, executor: executor))
            {
                var bad = new UpdateCandidate("2.0", new UpdateArtifact(sha256: new string('0', 64)));
                var preparations = executor.Prepared;
                await AssertThrowsAsync<UpdateFileIntegrityException>(() => manager.DownloadAndPrepareAsync(bad));
                Require(!File.Exists(provider.LastPath) && executor.Prepared == preparations,
                    "Verification failure leaked a file or reached the executor.");
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                await AssertThrowsAsync<OperationCanceledException>(() => manager.CheckAsync(cancelled.Token));
                await AssertThrowsAsync<OperationCanceledException>(() => manager.DownloadAndPrepareAsync(candidate, cancellationToken: cancelled.Token));
            }
            using (var manager = UpdateManager.Create(checker, fileProvider: provider,
                fileVerifier: new CancelVerifier(), executor: executor))
            {
                await AssertThrowsAsync<OperationCanceledException>(() => manager.DownloadAndPrepareAsync(candidate));
                Require(!File.Exists(provider.LastPath), "Cancelled verification leaked the downloaded file.");
            }
            using (var manager = UpdateManager.Create(checker, fileProvider: provider, executor: new FailingExecutor()))
            {
                await AssertThrowsAsync<IOException>(() => manager.DownloadAndPrepareAsync(candidate));
                Require(!File.Exists(provider.LastPath), "Failed preparation leaked the downloaded file.");
            }
            await CheckThrowingCacheLeaseAsync(archive, candidate);

            foreach (var before in new[] { true, false })
            foreach (var serviceAddress in new Uri?[] { null, new("file:///unused") })
            {
                var registrations = new ServiceCollection();
                // 同一组自定义组件分别放在 AddVernext 前后注册，验证两种顺序均生效。
                void RegisterCustom()
                {
                    registrations.AddSingleton<IUpdateChecker, ContainerChecker>();
                    registrations.AddSingleton<IUpdateFileProvider>(_ => new CopyFileProvider(archive, root));
                    registrations.AddSingleton<IUpdateExecutor, CapturingExecutor>();
                }
                if (before) RegisterCustom();
                registrations.AddVernext(new UpdateOptions { ServiceAddress = serviceAddress, CurrentVersion = "1.2.3-rc.2+customer" });
                if (!before) RegisterCustom();
                registrations.AddSingleton<ManagerConsumer>();
                ContainerChecker ownedChecker;
                CopyFileProvider ownedProvider;
                CapturingExecutor ownedExecutor;
                using (var container = registrations.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }))
                {
                    var manager = container.GetRequiredService<IUpdateManager>();
                    Require(ReferenceEquals(manager, container.GetRequiredService<ManagerConsumer>().Manager),
                        "DI created two managers.");
                    ownedChecker = (ContainerChecker)container.GetRequiredService<IUpdateChecker>();
                    ownedProvider = (CopyFileProvider)container.GetRequiredService<IUpdateFileProvider>();
                    ownedExecutor = (CapturingExecutor)container.GetRequiredService<IUpdateExecutor>();
                    Require(ReferenceEquals((await manager.CheckAsync()).Update, ownedChecker.Candidate), "Custom DI registration was ignored.");
                    Require(manager.CurrentVersion == "1.2.3-rc.2+customer" && ownedChecker.CurrentVersion == manager.CurrentVersion,
                        "The DI manager and checker must use the same configured version.");
                    await using var prepared = await manager.DownloadAndPrepareAsync(candidate);
                    manager.Dispose();
                    Require(ownedChecker.Disposed == 0 && ownedProvider.Disposed == 0 && ownedExecutor.Disposed == 0,
                        "The manager disposed container-owned dependencies.");
                }
                Require(ownedChecker.Disposed == 1 && ownedProvider.Disposed == 1 && ownedExecutor.Disposed == 1,
                    "The container did not release each dependency exactly once.");
            }

            // 独立注册的配置可以由实例或工厂提供；默认检查器必须等容器解析后再读取。
            using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var serviceOptions = new UpdateOptions
            {
                ServiceAddress = new Uri("https://unused.test/updates/"), ApplicationId = "probe",
                PublicKeyPem = signingKey.ExportSubjectPublicKeyInfoPem(), CurrentVersion = "1.2.3-rc.2+customer"
            };
            foreach (var before in new[] { true, false })
            foreach (var useFactory in new[] { true, false })
            {
                var registrations = new ServiceCollection();
                var factoryCalls = 0;
                void RegisterOptions()
                {
                    if (useFactory)
                        registrations.AddSingleton<UpdateOptions>(_ => { factoryCalls++; return serviceOptions; });
                    else
                        registrations.AddSingleton(serviceOptions);
                }
                if (before) RegisterOptions();
                registrations.AddVernext();
                if (!before) RegisterOptions();
                using var container = registrations.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
                Require(factoryCalls == 0, "Registration or container validation eagerly created the options.");
                var manager = container.GetRequiredService<IUpdateManager>();
                Require(container.GetRequiredService<IUpdateChecker>() is JsonUpdateChecker && manager.CurrentVersion == serviceOptions.CurrentVersion,
                    "The default checker and manager must use the final DI options.");
                Require(factoryCalls == (useFactory ? 1 : 0), "The singleton options factory must run only once.");
            }

            // 两个入口共用来源校验；不能因为改用 DI 就接受不完整身份或相互冲突的地址。
            const string explicitP256 = """
                -----BEGIN PUBLIC KEY-----
                MIIBMzCB7AYHKoZIzj0CATCB4AIBATAsBgcqhkjOPQEBAiEA/////wAAAAEAAAAA
                AAAAAAAAAAD///////////////8wRAQg/////wAAAAEAAAAAAAAAAAAAAAD/////
                //////////wEIFrGNdiqOpPns+u9VXaYhrxlHQawzFOw9jvOPD4n0mBLBEEEaxfR
                8uEsQkf4vOblY6RA8ncDfYEt6zOg9KE5RdiYwpZP40Li/hp/m47n60p8D54WK84z
                V2sxXs7LtkBoN79R9QIhAP////8AAAAA//////////+85vqtpxeehPO5ysL8YyVR
                AgEBA0IABHo5Ntr0TcOVU6eBQViTL06p9PvYAhDbUm9xsRgNPoW9r7Ap1j3MpqNg
                sY9vVfhg4BtZd/u6YUysmOy2TGjuITQ=
                -----END PUBLIC KEY-----
                """;
            using var otherCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            var feedAddress = new Uri("https://unused.test/feed.json");
            foreach (var invalid in new[]
            {
                (Source: (Uri?)null, Options: serviceOptions with { ApplicationId = null }),
                (Source: (Uri?)null, Options: serviceOptions with { PublicKeyPem = null }),
                (Source: (Uri?)null, Options: serviceOptions with { PublicKeyPem = "invalid PEM" }),
                (Source: (Uri?)null, Options: serviceOptions with { PublicKeyPem = explicitP256 }),
                (Source: (Uri?)null, Options: serviceOptions with { PublicKeyPem = otherCurve.ExportSubjectPublicKeyInfoPem() }),
                (Source: (Uri?)null, Options: serviceOptions with { PublicKeyPem = signingKey.ExportPkcs8PrivateKeyPem() }),
                (Source: (Uri?)null, Options: new UpdateOptions()),
                (Source: (Uri?)feedAddress, Options: serviceOptions),
                (Source: (Uri?)feedAddress, Options: new UpdateOptions { ApplicationId = "local-name" }),
                (Source: (Uri?)feedAddress, Options: new UpdateOptions { PublicKeyPem = serviceOptions.PublicKeyPem })
            })
            {
                await AssertThrowsAsync<UpdateSourceConfigurationException>(() =>
                {
                    using var manager = invalid.Source is null ? UpdateManager.Create(invalid.Options) : UpdateManager.Create(invalid.Source, invalid.Options);
                    return Task.CompletedTask;
                });
                var registrations = new ServiceCollection();
                if (invalid.Source is null) registrations.AddVernext();
                else registrations.AddVernext(invalid.Source);
                registrations.AddSingleton(invalid.Options);
                using var container = registrations.BuildServiceProvider();
                await AssertThrowsAsync<UpdateSourceConfigurationException>(() => Task.FromResult(container.GetRequiredService<IUpdateManager>()));
            }

            var missing = new ServiceCollection();
            missing.AddVernext();
            using (var container = missing.BuildServiceProvider())
                await AssertThrowsAsync<UpdateSourceConfigurationException>(() => Task.FromResult(container.GetRequiredService<IUpdateManager>()));

            var defaults = new ServiceCollection();
            defaults.AddVernext(new Uri("https://unused.test/update.json"));
            using (var container = defaults.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true }))
            {
                Require(container.GetRequiredService<IUpdateManager>() is UpdateManager, "Default DI manager is missing.");
                Require(ReferenceEquals(container.GetRequiredService<IUpdateExecutor>(), container.GetRequiredService<DirectoryUpdateExecutor>()),
                    "Startup protection and installation must use the same default executor.");
            }

            // DI 不接管实例注册；默认实现借用的客户端也不能被一起释放。
            var instances = new ServiceCollection();
            instances.AddSingleton<IUpdateChecker>(checker);
            instances.AddVernext();
            using (var container = instances.BuildServiceProvider()) _ = await container.GetRequiredService<IUpdateManager>().CheckAsync();
            Require(checker.Disposed == 0, "DI disposed an externally owned instance.");

            var data = await File.ReadAllBytesAsync(archive);
            var feed = Encoding.UTF8.GetBytes($$"""{"version":"2.0","url":"https://download.test/package","sha256":"{{Convert.ToHexString(SHA256.HashData(data))}}","size":{{data.Length}}}""");
            using var checkHandler = new AuthHandler("check.test", "check-token", feed);
            using var downloadHandler = new AuthHandler("download.test", "download-token", data);
            using var checkClient = new HttpClient(checkHandler);
            using var downloadClient = new HttpClient(downloadHandler);
            checkClient.DefaultRequestHeaders.Authorization = new("Bearer", "check-token");
            downloadClient.DefaultRequestHeaders.Authorization = new("Bearer", "download-token");
            using (var httpChecker = new JsonUpdateChecker(new Uri("https://check.test/api/version"), checkClient))
            using (var downloader = new UpdateFileDownloader(downloadClient, root))
            using (var manager = UpdateManager.Create(httpChecker, new UpdateOptions { CurrentVersion = "1.0" }, downloader, executor: executor))
            {
                var selected = (await manager.CheckAsync()).Update ?? throw new InvalidOperationException("Authenticated source returned no candidate.");
                await using var prepared = await manager.DownloadAndPrepareAsync(selected);
            }
            Require(checkHandler.Calls == 1 && downloadHandler.Calls == 1 && checkHandler.Disposed == 0 && downloadHandler.Disposed == 0,
                "HTTP authentication isolation or borrowed client ownership failed.");
            using var response = await checkClient.GetAsync("https://check.test/api/version");
            Console.WriteLine("Manager: manual/DI, deferred configuration, source validation, selection, shared current version, ownership, authentication and failure cleanup passed.");
        }
        finally { await CleanupAsync(root); }
    }

    /// <summary>
    /// 在隔离目标上制造真实的目录清理失败，验证监听器异常不会替换准备失败、取消或已交付的交接对象。
    /// </summary>
    private static async Task CheckDirectoryCleanupDiagnosticsAsync(string root, string helperPath, string? fixturePath)
    {
        var archive = Path.Combine(root, "small.zip");
        var candidate = await CreateCandidateAsync(archive);
        using var file = UpdateFile.FromFile(archive);
        var verified = new VerifiedUpdateFile(candidate, file);
        using var listener = new ThrowingTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            foreach (var cancel in new[] { false, true })
            {
                var target = Path.Combine(root, InstallName(cancel ? "trace-cancel" : "trace-failure"));
                IO.CreateDirectory(target);
                var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = helperPath });
                using var stop = new CancellationTokenSource();
                var original = new IOException("Probe preparation failed before starting the helper.");
                var progress = new InlineProgress(_ =>
                {
                    // 清理会按文件删除操作锁。用同名目录制造跨平台且不依赖权限的删除失败。
                    var work = IO.EnumerateDirectories(TransactionDirectory(target)).Single();
                    IO.CreateDirectory(Path.Combine(work, "operation.lock"));
                    if (!cancel) throw original;
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                });
                var before = listener.Calls;
                var task = executor.PrepareAsync(verified, progress, stop.Token);
                if (cancel)
                {
                    await AssertThrowsAsync<OperationCanceledException>(() => task);
                    Require(task.IsCanceled, "Cleanup diagnostics replaced preparation cancellation.");
                }
                else
                {
                    await AssertThrowsAsync<IOException>(() => task);
                    Require(ReferenceEquals(task.Exception?.InnerException, original), "Cleanup replaced the original preparation error.");
                }
                Require(listener.Calls == before + 1, "The directory cleanup warning did not reach the throwing listener.");
            }

            var install = Path.Combine(root, InstallName("trace-handoff"));
            IO.CreateDirectory(install);
            var provider = new ThrowingCacheProvider(archive);
            using var manager = UpdateManager.Create(new FixedChecker(candidate),
                new UpdateOptions { TargetDirectory = install, HelperPath = helperPath }, fileProvider: provider);
            var previous = listener.Calls;
            await using var handoff = await manager.DownloadAndPrepareAsync(candidate);
            Require(provider.Released == 1 && listener.Calls == previous + 1, "Prepared archive release did not report its failure.");
            // 已退出的 prepare 不再持有操作锁。再次阻止清理，检查实际返回的 handoff 仍能取消。
            var operation = IO.EnumerateDirectories(TransactionDirectory(install)).Single();
            var operationLock = Path.Combine(operation, "operation.lock");
            File.Delete(operationLock);
            IO.CreateDirectory(operationLock);
            Require((await handoff.CancelAsync()).Status == UpdateResultStatus.Cancelled && listener.Calls == previous + 2,
                "Cleanup diagnostics lost the prepared handoff or replaced its cancellation result.");

            if (fixturePath is not null)
            {
                // 只有源码验收持有已签名的探针。让它在准备成功后把事务内的归档副本替换为同名目录。
                var target = Path.Combine(root, InstallName("trace-payload"));
                IO.CreateDirectory(target);
                var cached = Path.Combine(target, "cache.zip");
                File.Copy(archive, cached);
                using var cache = UpdateFile.FromCache(cached, File.OpenRead(cached), reused: true);
                var executor = new DirectoryUpdateExecutor(new UpdateOptions { TargetDirectory = target, HelperPath = fixturePath });
                var before = listener.Calls;
                await using var prepared = await executor.PrepareAsync(new VerifiedUpdateFile(candidate, cache));
                var work = IO.EnumerateDirectories(TransactionDirectory(target)).Single();
                Require(IO.Exists(Path.Combine(work, "payload")) && File.Exists(Path.Combine(work, "prepared.json")) &&
                    listener.Calls == before + 1, "The prepared archive cleanup failure was not exercised.");
                Require((await prepared.CancelAsync()).Status == UpdateResultStatus.Cancelled && !IO.Exists(work),
                    "Prepared archive cleanup lost the handoff.");
                Console.WriteLine("Prepared archive deletion failed without losing the handoff.");
            }
        }
        finally { Trace.Listeners.Remove(listener); }
        Console.WriteLine("Cleanup diagnostics preserved the preparation error, cancellation and usable handoff.");
    }

    /// <summary>
    /// 模拟应用注册的故障监听器，计数用于确认每项测试实际发出了清理诊断。
    /// </summary>
    private sealed class ThrowingTraceListener : TraceListener
    {
        /// <summary>
        /// 已触发异常的诊断写入次数。
        /// </summary>
        internal int Calls { get; private set; }

        /// <inheritdoc />
        public override void Write(string? message)
        {
            Calls++;
            throw new InvalidOperationException("Probe trace listener failed.");
        }

        /// <inheritdoc />
        public override void WriteLine(string? message) => Write(message);
    }

    /// <summary>
    /// 使用会抛异常的自定义缓存租约，检查准备结果、取消、损坏重取及公开释放契约。
    /// </summary>
    private static async Task CheckThrowingCacheLeaseAsync(string archive, UpdateCandidate candidate)
    {
        var checker = new FixedChecker(candidate);
        var corrupt = archive + ".corrupt";
        await File.WriteAllTextAsync(corrupt, "damaged");
        foreach (var retry in new[] { false, true })
        {
            var provider = new ThrowingCacheProvider(archive, retry ? corrupt : null);
            var executor = new CapturingExecutor();
            using var manager = UpdateManager.Create(checker, fileProvider: provider, executor: executor);
            await using (var handoff = await manager.DownloadAndPrepareAsync(candidate))
            {
                Require(ReferenceEquals(handoff, executor.LastHandoff) && executor.LastHandoff.Disposed == 0 &&
                    executor.Prepared == 1 && provider.Released == (retry ? 2 : 1),
                    "Lease failure lost the prepared handoff or interrupted the cache retry.");
            }
            Require(executor.LastHandoff?.Disposed == 1, "The caller must own the returned handoff.");
        }
        Require(!File.Exists(corrupt), "Retry did not discard the damaged cache.");

        var failed = new ThrowingCacheProvider(archive);
        using (var manager = UpdateManager.Create(checker, fileProvider: failed, executor: new FailingExecutor()))
            await AssertThrowsAsync<IOException>(() => manager.DownloadAndPrepareAsync(candidate));
        Require(failed.Released == 1, "Preparation failure leaked the cache lease.");

        var cancelled = new ThrowingCacheProvider(archive);
        using (var manager = UpdateManager.Create(checker, fileProvider: cancelled, fileVerifier: new CancelVerifier()))
        {
            var task = manager.DownloadAndPrepareAsync(candidate);
            await AssertThrowsAsync<OperationCanceledException>(() => task);
            Require(task.IsCanceled && cancelled.Released == 1, "Lease failure replaced cancellation.");
        }

        // 执行器已返回，但管理器仍持有交接对象。取消必须等待异步放弃完成。
        using var stop = new CancellationTokenSource();
        var prepared = new CapturingExecutor();
        var late = new ThrowingCacheProvider(archive, onRelease: () =>
        {
            prepared.LastHandoff!.FailDisposal = true;
            stop.Cancel();
        });
        using (var manager = UpdateManager.Create(checker, fileProvider: late, executor: prepared))
        {
            var task = manager.DownloadAndPrepareAsync(candidate, cancellationToken: stop.Token);
            await AssertThrowsAsync<OperationCanceledException>(() => task);
            Require(task.IsCanceled && late.Released == 1 && prepared.LastHandoff?.Disposed == 1,
                "Late cancellation leaked the unreturned handoff or reported a cleanup failure.");
        }

        var direct = new ThrowingCacheProvider(archive);
        var file = await direct.GetFileAsync(candidate);
        await AssertThrowsAsync<InvalidOperationException>(() => { file.Dispose(); return Task.CompletedTask; });
        file.Dispose();
        Require(direct.Released == 1, "Public Dispose retried a throwing lease.");
        Console.WriteLine("Cache lease: handoff ownership, failure, cancellation, retry and public disposal passed.");
    }

    /// <summary>
    /// 模拟提供旧缓存及新下载的获取器，每次交还租约都抛出非 I/O 异常。
    /// </summary>
    /// <param name="archive">正确的归档。</param>
    /// <param name="corrupt">可选的损坏旧缓存，释放后才允许重取。</param>
    /// <param name="onRelease">模拟收尾期间发生的取消。</param>
    private sealed class ThrowingCacheProvider(string archive, string? corrupt = null, Action? onRelease = null) : IUpdateFileProvider
    {
        /// <summary>
        /// 已尝试交还的租约数。
        /// </summary>
        internal int Released { get; private set; }

        /// <inheritdoc />
        public Task<UpdateFile> GetFileAsync(UpdateCandidate candidate, IProgress<UpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var reused = Released == 0 && corrupt is not null;
            var lease = new ThrowingLease(() => { Released++; onRelease?.Invoke(); });
            return Task.FromResult(UpdateFile.FromCache(reused ? corrupt! : archive, lease, reused));
        }

        /// <summary>
        /// 记录交还时机后抛出异常，让探针区分调用方释放和管理器内部收尾。
        /// </summary>
        /// <param name="release">记录本次释放的动作。</param>
        private sealed class ThrowingLease(Action release) : IDisposable
        {
            /// <inheritdoc />
            public void Dispose()
            {
                release();
                throw new InvalidOperationException("Probe cache lease release failed.");
            }
        }
    }

    /// <summary>
    /// 返回预设候选并记录当前版本和释放次数的检查器。
    /// </summary>
    /// <param name="candidate">原样返回的最终候选，可以为空。</param>
    private sealed class FixedChecker(UpdateCandidate? candidate) : IUpdateChecker, IDisposable
    {
        /// <summary>
        /// 最近一次检查收到的应用版本，用于确认版本取自消费程序。
        /// </summary>
        internal string? CurrentVersion { get; private set; }
        /// <summary>
        /// 释放调用次数，用于验证借用协作者不会被管理器释放。
        /// </summary>
        internal int Disposed { get; private set; }
        /// <inheritdoc />
        /// <remarks>先观察取消，再记录传入版本并原样返回预设候选。</remarks>
        public Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CurrentVersion = currentVersion;
            return Task.FromResult(new UpdateCheckResult(candidate is null ? UpdateCheckStatus.NoRelease : UpdateCheckStatus.UpdateAvailable, candidate));
        }
        /// <inheritdoc />
        /// <remarks>仅记录调用次数，供资源归属断言使用。</remarks>
        public void Dispose() => Disposed++;
    }

    /// <summary>
    /// 由标准容器创建的检查器，用于验证自定义注册及单次释放。
    /// </summary>
    private sealed class ContainerChecker : IUpdateChecker, IDisposable
    {
        /// <summary>
        /// 提供供容器选择的公开无参构造函数。
        /// </summary>
        public ContainerChecker() { }
        /// <summary>
        /// 容器检查器固定选择的候选，版本不按默认 SemVer 规则解释。
        /// </summary>
        internal UpdateCandidate Candidate { get; } = new("selected-by-company");
        internal string? CurrentVersion { get; private set; }
        /// <summary>
        /// 容器释放该检查器的次数。
        /// </summary>
        internal int Disposed { get; private set; }
        /// <inheritdoc />
        /// <remarks>返回预设对象，以验证管理器保留检查器的最终选择。</remarks>
        public Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
        {
            CurrentVersion = currentVersion;
            return Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, Candidate));
        }
        /// <inheritdoc />
        /// <remarks>记录释放次数，验证管理器与容器没有重复释放。</remarks>
        public void Dispose() => Disposed++;
    }

    /// <summary>
    /// 将探针预先创建的归档包装为更新文件，可选择是否转交磁盘文件所有权。
    /// </summary>
    /// <param name="path">探针预先准备的归档路径。</param>
    /// <param name="deleteOnDispose">是否把文件所有权交给返回对象。</param>
    private sealed class LocalFileProvider(string path, bool deleteOnDispose = false) : IUpdateFileProvider
    {
        /// <inheritdoc />
        /// <remarks>返回指定本地文件，不发起网络请求。</remarks>
        public Task<UpdateFile> GetFileAsync(UpdateCandidate candidate, IProgress<UpdateProgress>? progress = null,
            CancellationToken cancellationToken = default) => Task.FromResult(UpdateFile.FromFile(path, deleteOnDispose));
    }

    /// <summary>
    /// 每次获取都复制一份归档，用于检查管理器是否及时释放它拥有的临时文件。
    /// </summary>
    /// <param name="path">需要复制的源归档。</param>
    /// <param name="root">本轮检查拥有的隔离目录。</param>
    private sealed class CopyFileProvider(string path, string root) : IUpdateFileProvider, IDisposable
    {
        /// <summary>
        /// 最近一次复制文件的路径，供操作结束后的清理断言使用。
        /// </summary>
        internal string? LastPath { get; private set; }
        /// <summary>
        /// 提供器被释放的次数，与其返回文件的生命周期分开检查。
        /// </summary>
        internal int Disposed { get; private set; }
        /// <inheritdoc />
        /// <remarks>在隔离目录创建唯一副本，返回释放时删除文件的包装对象。</remarks>
        public Task<UpdateFile> GetFileAsync(UpdateCandidate candidate, IProgress<UpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            LastPath = Path.Combine(root, Guid.NewGuid().ToString("N"));
            File.Copy(path, LastPath);
            return Task.FromResult(UpdateFile.FromFile(LastPath, deleteOnDispose: true));
        }
        /// <inheritdoc />
        /// <remarks>记录协作者释放次数；临时文件由各 UpdateFile 自行释放。</remarks>
        public void Dispose() => Disposed++;
    }

    /// <summary>
    /// 模拟已有可信校验步骤提供摘要证据，验证候选未携带摘要时仍可组合执行器。
    /// </summary>
    /// <param name="hash">模拟上游校验提供的 SHA-256 证据。</param>
    private sealed class EvidenceVerifier(string hash) : IUpdateFileVerifier
    {
        /// <inheritdoc />
        /// <remarks>仅用于探针，直接附上预设摘要，不在此重复读取归档。</remarks>
        public Task<VerifiedUpdateFile> VerifyAsync(UpdateCandidate candidate, UpdateFile file,
            IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new VerifiedUpdateFile(candidate, file, hash));
    }

    /// <summary>
    /// 在校验步骤报告取消，用于检查已下载文件是否释放。
    /// </summary>
    private sealed class CancelVerifier : IUpdateFileVerifier
    {
        /// <inheritdoc />
        /// <remarks>主动抛出取消异常以覆盖校验中断路径。</remarks>
        public Task<VerifiedUpdateFile> VerifyAsync(UpdateCandidate candidate, UpdateFile file,
            IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default) => throw new OperationCanceledException();
    }

    /// <summary>
    /// 读取已验证文件并记录准备、释放次数的执行器，不修改真实安装目录。
    /// </summary>
    private sealed class CapturingExecutor : IUpdateExecutor, IDisposable
    {
        /// <summary>
        /// 提供供容器创建探针执行器的公开无参构造函数。
        /// </summary>
        public CapturingExecutor() { }
        /// <summary>
        /// 最近一次准备读取到的文件内容，验证文件在执行器消费前仍然可用。
        /// </summary>
        internal string? Payload { get; private set; }
        /// <summary>
        /// 已完成读取的准备次数，用于断言校验失败未进入执行器。
        /// </summary>
        internal int Prepared { get; private set; }
        /// <summary>
        /// 最近生成的交接对象，用于核对身份和释放时机。
        /// </summary>
        internal PreparedHandoff? LastHandoff { get; private set; }
        /// <summary>
        /// 执行器被释放的次数，用于检查容器资源归属。
        /// </summary>
        internal int Disposed { get; private set; }
        /// <inheritdoc />
        /// <remarks>读取文本后返回无文件操作的探针交接对象。</remarks>
        public async Task<IUpdateHandoff> PrepareAsync(VerifiedUpdateFile verifiedFile,
            IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Payload = await File.ReadAllTextAsync(verifiedFile.File.FilePath, cancellationToken);
            Prepared++;
            return LastHandoff = new PreparedHandoff();
        }
        /// <inheritdoc />
        /// <remarks>只累计释放次数。</remarks>
        public void Dispose() => Disposed++;
    }

    /// <summary>
    /// 在准备阶段报告 I/O 失败，以检查管理器的临时文件清理。
    /// </summary>
    private sealed class FailingExecutor : IUpdateExecutor
    {
        /// <inheritdoc />
        /// <remarks>主动抛出准备失败异常，不创建交接对象。</remarks>
        public Task<IUpdateHandoff> PrepareAsync(VerifiedUpdateFile verifiedFile,
            IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default) => throw new IOException("Probe preparation failed.");
    }

    /// <summary>
    /// 不启动 helper 的探针交接对象，仅提供编排检查所需的阶段结果。
    /// </summary>
    private sealed class PreparedHandoff : IUpdateHandoff
    {
        /// <summary>
        /// 完成异步释放的次数。
        /// </summary>
        internal int Disposed { get; private set; }
        /// <summary>
        /// 是否在异步放弃准备时模拟清理错误。
        /// </summary>
        internal bool FailDisposal { get; set; }

        /// <inheritdoc />
        public bool CanRestart => true;

        /// <inheritdoc />
        /// <remarks>返回模拟 Started 结果，不修改文件或结束进程。</remarks>
        public Task<UpdateResult> CommitAsync(bool restart, CancellationToken cancellationToken = default) => Task.FromResult(new UpdateResult(UpdateResultStatus.Started, UpdatePhase.WaitingForExit));
        /// <inheritdoc />
        /// <remarks>返回模拟 Cancelled 结果，不执行文件清理。</remarks>
        public Task<UpdateResult> CancelAsync(CancellationToken cancellationToken = default) => Task.FromResult(new UpdateResult(UpdateResultStatus.Cancelled, UpdatePhase.Preparing));
        /// <inheritdoc />
        /// <remarks>模拟需要等待的放弃流程，记录已经完成的释放。</remarks>
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposed++;
            if (FailDisposal) throw new InvalidOperationException("Probe handoff release failed.");
        }
    }

    /// <summary>
    /// 通过构造注入取得管理器的普通消费者，用于检查单例复用。
    /// </summary>
    /// <param name="manager">由容器注入的更新管理器。</param>
    private sealed class ManagerConsumer(IUpdateManager manager)
    {
        /// <summary>
        /// 容器注入的管理器，与直接解析 IUpdateManager 的结果比较身份。
        /// </summary>
        internal IUpdateManager Manager { get; } = manager;
    }

    /// <summary>
    /// 校验请求目标与认证令牌，再返回预设内容的 HTTP 处理器。
    /// </summary>
    /// <param name="host">请求应发送到的主机名。</param>
    /// <param name="token">请求应携带的认证令牌。</param>
    /// <param name="body">通过断言后返回的内容字节。</param>
    private sealed class AuthHandler(string host, string token, byte[] body) : HttpMessageHandler
    {
        /// <summary>
        /// 通过目标与凭据断言的请求次数。
        /// </summary>
        internal int Calls { get; private set; }
        /// <summary>
        /// 处理器被显式释放的次数，用于检查 HTTP 客户端所有权。
        /// </summary>
        internal int Disposed { get; private set; }
        /// <inheritdoc />
        /// <remarks>若主机或令牌不符合预期则立即使验收失败。</remarks>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.RequestUri?.Host == host && request.Headers.Authorization?.Parameter == token, "Credentials reached the wrong endpoint.");
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
        /// <inheritdoc />
        /// <remarks>记录显式释放次数后调用基类释放。</remarks>
        protected override void Dispose(bool disposing) { if (disposing) Disposed++; base.Dispose(disposing); }
    }
}
