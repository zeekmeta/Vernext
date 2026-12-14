using System.Security.Cryptography;

namespace Vernext.Server;

/// <summary>
/// 按已提交的应用隔离签名实例。读盘和签名都在锁外进行，达到上限时仅等待同一应用归还实例。
/// </summary>
/// <param name="readKey">从指定应用的私钥文件导入一个独立实例。</param>
/// <param name="maximumPerApp">每应用的实例总数上限，默认按处理器数量确定。</param>
internal sealed class SigningKeyPool(Func<string, ECDsa> readKey, int? maximumPerApp = null) : IDisposable
{
    /// <summary>
    /// 由字典自身的锁保护应用池的登记和关闭。
    /// </summary>
    private readonly Dictionary<string, AppPool> _apps = new(StringComparer.Ordinal);
    /// <summary>
    /// 每应用同时保留的实例数上限。
    /// </summary>
    private readonly int _maximum = maximumPerApp switch
    {
        null => Math.Max(4, Environment.ProcessorCount * 2),
        > 0 => maximumPerApp.Value,
        _ => throw new ArgumentOutOfRangeException(nameof(maximumPerApp))
    };
    /// <summary>
    /// 关闭时向各应用的等待者、创建者和归还者同时发布停机状态。
    /// </summary>
    private volatile bool _closed;

    /// <summary>
    /// 在应用和渠道已经确认存在后独占租借。公钥来自本次检查的数据库快照。
    /// </summary>
    internal Lease Rent(string appId, string publicKey)
    {
        AppPool app;
        lock (_apps)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_apps.TryGetValue(appId, out app!)) _apps.Add(appId, app = new AppPool(publicKey));
            if (app.PublicKey != publicKey)
                throw new InvalidDataException($"Application signing identity changed: {appId}.");
        }

        lock (app)
        {
            while (!_closed && app.Idle.Count == 0 && app.Count == _maximum)
            {
                app.Waiters++;
                try { Monitor.Wait(app); }
                finally { app.Waiters--; }
            }
            ObjectDisposedException.ThrowIf(_closed, this);
            if (app.Idle.TryPop(out var cached)) return new Lease(this, app, cached);
            // 在离开锁读取文件之前就保留容量，避免多个创建者同时突破上限。
            app.Count++;
        }

        ECDsa? key = null;
        try
        {
            key = readKey(appId);
            ValidatePrivateKey(key);
            if (key.ExportSubjectPublicKeyInfoPem() != publicKey)
                throw new InvalidDataException($"Application signing identity mismatch: {appId}.");
            ObjectDisposedException.ThrowIf(_closed, this);
            return new Lease(this, app, key);
        }
        catch
        {
            Return(app, key, healthy: false);
            throw;
        }
    }

    /// <summary>
    /// 在同一监视器内读取等待数，确保计入的租借者已通过 Wait 释放锁。
    /// </summary>
    internal int GetWaiterCount(string appId)
    {
        lock (_apps)
        {
            if (!_apps.TryGetValue(appId, out var app)) return 0;
            lock (app) return app.Waiters;
        }
    }

    /// <summary>
    /// 确认导入的是命名 P-256 私钥，实际签名并核对公私钥配对，防止只导入公钥。
    /// </summary>
    internal static void ValidatePrivateKey(ECDsa key)
    {
        var curve = key.ExportParameters(false).Curve;
        if (!curve.IsNamed || curve.Oid?.Value != "1.2.840.10045.3.1.7")
            throw new InvalidDataException("The application signing key must use named ECDSA P-256.");

        // 直接证明私钥可用，避免把私钥标量导出到托管内存。
        var signature = key.SignData("Vernext"u8, HashAlgorithmName.SHA256);
        if (!key.VerifyData("Vernext"u8, signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("The application signing key failed signature verification.");
    }

    /// <summary>
    /// 仅复用成功签名的实例。创建失败、签名失败和停机均归还容量并唤醒等待者。
    /// </summary>
    private void Return(AppPool app, ECDsa? key, bool healthy)
    {
        lock (app)
        {
            if (!_closed && healthy && key is not null) app.Idle.Push(key);
            else
            {
                key?.Dispose();
                app.Count--;
            }
            if (app.Waiters > 0) Monitor.Pulse(app);
        }
    }

    /// <summary>
    /// 停止租借并释放空闲实例。正在使用的实例由租约结束时释放。
    /// </summary>
    public void Dispose()
    {
        lock (_apps)
        {
            if (_closed) return;
            _closed = true;
            foreach (var app in _apps.Values)
                lock (app)
                {
                    while (app.Idle.TryPop(out var key))
                    {
                        key.Dispose();
                        app.Count--;
                    }
                    Monitor.PulseAll(app);
                }
            _apps.Clear();
        }
    }

    /// <summary>
    /// 一种应用签名身份的实例和容量，由本对象的监视器保护。
    /// </summary>
    /// <param name="publicKey">首次租借时登记的应用公钥。</param>
    internal sealed class AppPool(string publicKey)
    {
        /// <summary>
        /// 当前池的签名身份。
        /// </summary>
        internal string PublicKey { get; } = publicKey;
        /// <summary>
        /// 等待下一次签名的健康实例。
        /// </summary>
        internal Stack<ECDsa> Idle { get; } = new();
        /// <summary>
        /// 创建中、借出和空闲实例的总数。
        /// </summary>
        internal int Count;
        /// <summary>
        /// 等待本应用释放容量或归还空闲实例的租借者数量。
        /// </summary>
        internal int Waiters;
    }

    /// <summary>
    /// 单个调用方独占的租约。签名成功后标记健康，异常离开时默认销毁实例。
    /// </summary>
    /// <param name="owner">负责回收实例的池。</param>
    /// <param name="app">本实例占用容量的应用。</param>
    /// <param name="key">本次独占的实例。</param>
    internal sealed class Lease(SigningKeyPool owner, AppPool app, ECDsa key) : IDisposable
    {
        /// <summary>
        /// 归还时原子清空，避免重复归还同一实例。
        /// </summary>
        private ECDsa? _key = key;
        /// <summary>
        /// 本次签名是否成功。
        /// </summary>
        private bool _healthy;

        /// <summary>
        /// 有效租约独占的签名实例。
        /// </summary>
        internal ECDsa Key => _key ?? throw new ObjectDisposedException(nameof(Lease));

        /// <summary>
        /// 仅在签名成功后允许复用。
        /// </summary>
        internal void MarkHealthy() => _healthy = true;

        /// <summary>
        /// 将实例和签名结果一次性交还所属池。
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _key, null) is { } current) owner.Return(app, current, _healthy);
        }
    }
}
