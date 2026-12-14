using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Vernext.Server;

/// <summary>
/// 用独立数据目录验证密钥落盘、签名身份和并发租借，测试结束后由探针入口清理。
/// </summary>
internal static class SigningChecks
{
    /// <summary>
    /// 先模拟应用创建回滚和私钥更换，再并发验签两个应用的真实更新响应。
    /// </summary>
    internal static async Task RunAsync(string root)
    {
        using var store = new CatalogStore(root);
        var path = Path.Combine(root, "security", "app-primary.pem");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(root, "vernext.db"), Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER fail_insert BEFORE INSERT ON apps BEGIN SELECT RAISE(ABORT, 'retry'); END;";
            command.ExecuteNonQuery();
            try
            {
                await store.CreateAsync(new("primary", "App", ["stable"]), default);
                throw new InvalidOperationException("Expected application creation to roll back.");
            }
            catch (SqliteException error) when (error.SqliteExtendedErrorCode == SQLitePCL.raw.SQLITE_CONSTRAINT_TRIGGER) { }
            command.CommandText = "DROP TRIGGER fail_insert;";
            command.ExecuteNonQuery();
        }

        var pem = File.ReadAllText(path);
        var primary = await store.CreateAsync(new("primary", "App", ["stable"]), default);
        if (File.ReadAllText(path) != pem) throw new InvalidOperationException("Retry replaced the persisted key.");
        var other = await store.CreateAsync(new("other", "Other", ["stable"]), default);
        using var wrongCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var different = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string[] invalidKeys = [primary.PublicKeyPem, wrongCurve.ExportPkcs8PrivateKeyPem(), different.ExportPkcs8PrivateKeyPem()];
        foreach (var invalid in invalidKeys)
        {
            File.WriteAllText(path, invalid);
            RejectInvalidKey(() => store.ReadUpdate("primary", "stable", "win-x64", id => id));
        }
        File.WriteAllText(path, pem);

        var release = await store.CreateDraftAsync("primary", new("2.0", "Notes", ["win-x64"]), default);
        using var archive = new MemoryStream([0x50, 0x4b, 0x03, 0x04]);
        release = await store.UploadAsync("primary", release.Id, "win-x64", release.Revision, "test.zip", "zip", archive, 1024, default);
        var artifact = release.Artifacts.Single();
        await store.PublishAsync("primary", release.Id, "stable", new(release.Revision, true, [new(artifact.Rid, artifact.Sha256)]), default);

        const int workers = 24, rounds = 32;
        using var start = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Factory.StartNew(() =>
        {
            start.Wait();
            for (var i = 0; i < rounds; i++)
            {
                var app = (worker + i) % 4 == 0 ? other : primary;
                var bytes = store.ReadUpdate(app.AppId, "stable", "win-x64", id => "/archive/" + id);
                var manifest = UpdateManifestCodec.Verify(bytes, app.PublicKeyPem);
                if (manifest.AppId != app.AppId || manifest.Channel != "stable" || manifest.Rid != "win-x64" ||
                    manifest.MinimumSupportedVersion != (app == primary ? "2.0" : null) ||
                    manifest.Latest?.Version != (app == primary ? "2.0" : null) ||
                    manifest.Latest?.Artifact.Url != (app == primary ? "/archive/" + artifact.Id : null))
                    throw new InvalidOperationException("Concurrent signed manifest mismatch.");
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        start.Set();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(90));
        store.Dispose();
        ExpectDisposed(() => store.ReadUpdate("primary", "stable", "win-x64", id => id));

        foreach (var invalid in invalidKeys)
        {
            File.WriteAllText(path, invalid);
            RejectInvalidKey(() => { using var rejected = new CatalogStore(root); });
        }
        File.WriteAllText(path, pem);
        await CheckPoolAsync(pem, primary.PublicKeyPem);
        Console.WriteLine($"Signing: {workers} workers, {workers * rounds} verified responses; identity, capacity and shutdown passed.");
    }

    /// <summary>
    /// 单应用限容为一，借出、导入中和空闲三种状态同时停机，确认等待者不依赖租约归还。
    /// </summary>
    private static async Task CheckPoolAsync(string pem, string publicKey)
    {
        using var creating = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        var imports = 0;
        ECDsa? inFlight = null;
        using var pool = new SigningKeyPool(app =>
        {
            Interlocked.Increment(ref imports);
            var key = ECDsa.Create();
            key.ImportFromPem(pem);
            if (app == "creating")
            {
                inFlight = key;
                creating.Set();
                if (!finish.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Import was not released.");
            }
            return key;
        }, maximumPerApp: 1);

        using var failed = pool.Rent("held", publicKey);
        var discarded = failed.Key;
        failed.Dispose();
        ExpectDisposed(() => discarded.SignData([0], HashAlgorithmName.SHA256));
        using var held = pool.Rent("held", publicKey);
        var borrowed = held.Key;
        using var idle = pool.Rent("idle", publicKey);
        var cached = idle.Key;
        idle.MarkHealthy();
        idle.Dispose();
        using (var reused = pool.Rent("idle", publicKey))
        {
            if (!ReferenceEquals(reused.Key, cached)) throw new InvalidOperationException("Healthy key was not reused.");
            reused.MarkHealthy();
        }

        Task RentUntilShutdownAsync(string app) => Task.Factory.StartNew(() => ExpectDisposed(() => pool.Rent(app, publicKey)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var import = RentUntilShutdownAsync("creating");
        try
        {
            if (!creating.Wait(timeout)) throw new TimeoutException("Key import did not start.");
            var waiters = new[] { "creating", "creating", "held", "held" }.Select(RentUntilShutdownAsync).ToArray();
            if (!SpinWait.SpinUntil(() => pool.GetWaiterCount("creating") == 2 && pool.GetWaiterCount("held") == 2, timeout))
                throw new TimeoutException("Rent callers did not block in both full pools.");

            // 两个池都保持满载。所有等待者必须仅靠关闭通知退出，不能依靠导入完成或归还租约。
            pool.Dispose();
            await Task.WhenAll(waiters).WaitAsync(timeout);
            ExpectDisposed(() => pool.Rent("new", publicKey));
            ExpectDisposed(() => cached.SignData([0], HashAlgorithmName.SHA256));
            _ = borrowed.SignData([0], HashAlgorithmName.SHA256);
            held.MarkHealthy();
            held.Dispose();
            ExpectDisposed(() => borrowed.SignData([0], HashAlgorithmName.SHA256));
        }
        finally { finish.Set(); }
        await import.WaitAsync(timeout);
        ExpectDisposed(() => inFlight!.SignData([0], HashAlgorithmName.SHA256));
        if (imports != 4) throw new InvalidOperationException("Unexpected key creation count.");
    }

    /// <summary>
    /// 确认不匹配的公钥、纯公钥或错误曲线无法用于签名或启动。
    /// </summary>
    private static void RejectInvalidKey(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is CryptographicException or InvalidDataException) { return; }
        throw new InvalidOperationException("An invalid signing key was accepted.");
    }

    /// <summary>
    /// 验证已关闭的池和已销毁的实例均拒绝后续操作。
    /// </summary>
    private static void ExpectDisposed(Action action)
    {
        try { action(); }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("A disposed signing resource was still usable.");
    }
}
