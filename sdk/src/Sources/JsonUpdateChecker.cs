using System.Security.Cryptography;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Vernext.Sources.Internal;

namespace Vernext;

/// <summary>
/// 读取单个发布版本的 JSON 清单，可独立用于检查更新，无需配置安装或执行器。
/// </summary>
/// <remarks>
/// 签名来源须配置公钥与完整目标身份。普通来源读取 version/url/sha256 清单，信任由部署提供。
/// 可借用客户端；未提供时创建并拥有客户端。响应不超过 1 MiB，签名通过后才解析 payload。
/// </remarks>
public sealed class JsonUpdateChecker : IUpdateChecker, IDisposable
{
    /// <summary>
    /// 仅供读取更新清单的客户端，不自动与文件下载器共享凭据。
    /// </summary>
    private readonly HttpClient _client;
    /// <summary>
    /// 完整清单地址；相对下载地址以此为基准。
    /// </summary>
    private Uri _source;
    /// <summary>
    /// 本地提供的受信发布公钥；非空时只接受签名清单。
    /// </summary>
    private readonly string? _publicKeyPem;
    /// <summary>
    /// 签名清单应匹配的应用标识；普通来源为空。
    /// </summary>
    private readonly string? _applicationId;
    /// <summary>
    /// 与应用标识及 RID 一起校验的预期渠道。
    /// </summary>
    private string? _channel;
    /// <summary>
    /// 标准服务基地址，用于渠道目录、选择及历史查询。
    /// </summary>
    private Uri? _serviceAddress;
    /// <summary>
    /// 与应用标识及渠道一起校验的预期平台 RID。
    /// </summary>
    private readonly string? _runtimeIdentifier;
    /// <summary>
    /// 可选的版本优先级规则；缺省使用 UpdateVersion。
    /// </summary>
    private readonly IComparer<string>? _versionComparer;
    /// <summary>
    /// 记录是否拥有清单客户端，避免释放调用方借出的客户端。
    /// </summary>
    private readonly bool _ownsClient;
    /// <summary>
    /// 标记检查器已释放，阻止后续清单读取。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 创建使用指定客户端和清单地址的更新来源。
    /// </summary>
    /// <param name="source">绝对清单地址；清单中的相对下载地址以此解析。</param>
    /// <param name="httpClient">可选借用客户端；处理器、认证和传输由调用方配置。</param>
    /// <param name="publicKeyPem">签名来源的受信命名 P-256 PUBLIC KEY PEM，须与应用、渠道及 RID 一同配置。</param>
    /// <param name="applicationId">签名来源的预期应用标识。</param>
    /// <param name="channel">签名来源的预期渠道。</param>
    /// <param name="runtimeIdentifier">签名来源的预期 RID。</param>
    /// <param name="versionComparer">可选版本比较器；默认使用 UpdateVersion 的版本顺序。</param>
    /// <exception cref="UpdateSourceConfigurationException">来源地址无效，或签名配置不完整或公钥无效。</exception>
    public JsonUpdateChecker(Uri source, HttpClient? httpClient = null, string? publicKeyPem = null,
        string? applicationId = null, string? channel = null, string? runtimeIdentifier = null,
        IComparer<string>? versionComparer = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsAbsoluteUri || source.Scheme is not ("http" or "https"))
            throw new UpdateSourceConfigurationException("The feed URI must use HTTP or HTTPS.");
        if (publicKeyPem is not null || applicationId is not null || channel is not null || runtimeIdentifier is not null)
        {
            if (string.IsNullOrWhiteSpace(publicKeyPem) || string.IsNullOrWhiteSpace(applicationId) ||
                string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(runtimeIdentifier))
                throw new UpdateSourceConfigurationException("A signed source requires a public key, application, channel and RID.");
            try
            {
                using var key = UpdateManifestCodec.ImportVerificationKey(publicKeyPem);
            }
            catch (Exception error) when (error is ArgumentException or CryptographicException)
            {
                throw new UpdateSourceConfigurationException("The update signing public key must be a named ECDSA P-256 PUBLIC KEY PEM.", error);
            }
        }
        _source = source;
        _publicKeyPem = publicKeyPem;
        _applicationId = applicationId;
        _channel = channel;
        _runtimeIdentifier = runtimeIdentifier;
        _versionComparer = versionComparer;
        _client = httpClient ?? new HttpClient();
        _ownsClient = httpClient is null;
    }

    /// <summary>
    /// 读取清单并保留最新发布及其与当前版本的关系。
    /// </summary>
    /// <param name="currentVersion">当前应用的非空版本标识。</param>
    /// <param name="cancellationToken">用于取消清单和签名读取的令牌。</param>
    /// <returns>完整检查结果；当前版和本机较新时仍保留最新发布。</returns>
    public async Task<UpdateCheckResult> CheckAsync(string currentVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentVersion);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (candidate, minimum) = await ReadOptionalAsync(cancellationToken).ConfigureAwait(false);
        var required = minimum is not null && Compare(currentVersion, minimum) < 0;
        if (candidate is null) return new(UpdateCheckStatus.NoRelease, minimumSupportedVersion: minimum, isRequired: required);
        var comparison = Compare(candidate.Version, currentVersion);
        return new(comparison > 0 ? UpdateCheckStatus.UpdateAvailable : comparison == 0
            ? UpdateCheckStatus.Current : UpdateCheckStatus.InstalledNewer, candidate, minimum, required,
            minimum is null || Compare(candidate.Version, minimum) >= 0);
    }

    /// <summary>
    /// 同一来源的候选和支持要求共用版本规则。
    /// </summary>
    private int Compare(string left, string right) => _versionComparer?.Compare(left, right) ?? UpdateVersion.Compare(left, right);

    /// <summary>
    /// 从标准服务读取一页发布历史；仅含最新版本的显式来源返回空引用。
    /// </summary>
    /// <param name="offset">从零开始的记录偏移。</param>
    /// <param name="cancellationToken">取消本次读取。</param>
    /// <returns>只用于展示的历史记录。</returns>
    public async Task<UpdateHistory?> GetHistoryAsync(int offset = 0, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();
        if (_serviceAddress is not { } root) return null;
        var uri = new Uri(root, $"api/updates/{Uri.EscapeDataString(_applicationId!)}/{Uri.EscapeDataString(_channel!)}/{Uri.EscapeDataString(_runtimeIdentifier!)}/history?offset={offset}");
        var bytes = await ReadBoundedAsync(uri, 1024 * 1024, cancellationToken).ConfigureAwait(false);
        var result = bytes is null ? null : JsonSerializer.Deserialize(bytes, UpdateHistoryResponseJsonContext.Default.UpdateHistoryResponse);
        if (result is null || result.AppId != _applicationId || result.Channel != _channel || result.Rid != _runtimeIdentifier ||
            result.Items is null || result.Items.Length > 10 || result.Items.Any(item => item is null ||
                string.IsNullOrWhiteSpace(item.Version) || item.PublishedAt is null || item.PackageSize is null or <= 0 || item.Notes?.Length > 65536) ||
            result.NextOffset is { } next && next != offset + result.Items.Length)
            throw new InvalidDataException("The release history does not match the requested target or page.");
        if (result.NextOffset is not null && result.Items.Length == 0)
            throw new InvalidDataException("Release history pagination did not advance.");
        return new UpdateHistory { Items = result.Items, NextOffset = result.NextOffset };
    }

    /// <summary>
    /// 当前标准服务渠道；显式清单来源不支持动态渠道目录。
    /// </summary>
    public string? Channel => _serviceAddress is null ? null : _channel;

    /// <summary>
    /// 从标准服务匿名读取应用渠道目录；失败不改变当前渠道。
    /// </summary>
    /// <param name="cancellationToken">取消网络读取。</param>
    /// <returns>服务器配置的渠道标识，不包含公钥。</returns>
    public async Task<IReadOnlyList<string>> GetChannelsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var root = _serviceAddress ?? throw new InvalidOperationException("This feed does not support channels.");
        var bytes = await ReadBoundedAsync(new Uri(root,
            $"api/updates/{Uri.EscapeDataString(_applicationId!)}/channels"), 64 * 1024, cancellationToken).ConfigureAwait(false);
        var catalog = bytes is null ? null : JsonSerializer.Deserialize(bytes, UpdateChannelsJsonContext.Default.UpdateChannels);
        if (catalog?.Channels is null || catalog.Channels.Any(string.IsNullOrWhiteSpace) ||
            catalog.Channels.Distinct(StringComparer.Ordinal).Count() != catalog.Channels.Length)
            throw new InvalidDataException("The channel directory is invalid.");
        return catalog.Channels;
    }

    /// <summary>
    /// 选择后续检查的渠道；调用方须先结束检查和准备，并自行处理用户偏好与旧准备材料。
    /// </summary>
    /// <param name="channel">非空渠道标识；不改变应用、公钥或 RID。</param>
    public void SelectChannel(string channel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        var root = _serviceAddress ?? throw new InvalidOperationException("This feed does not support channels.");
        _source = new Uri(root, $"api/updates/{Uri.EscapeDataString(_applicationId!)}/{Uri.EscapeDataString(channel)}/{Uri.EscapeDataString(_runtimeIdentifier!)}");
        _channel = channel;
    }

    /// <summary>
    /// 读取一个候选，不比较当前版本；配置签名时先验证原始响应字节再解析。
    /// </summary>
    /// <param name="cancellationToken">用于取消清单和签名读取的令牌。</param>
    /// <returns>可选发布及已验证的最低支持版本。</returns>
    /// <exception cref="CryptographicException">签名或目标身份验证失败。</exception>
    /// <exception cref="InvalidDataException">签名来源缺少完整响应或清单内容无效。</exception>
    private async Task<(UpdateCandidate? Candidate, string? Minimum)> ReadOptionalAsync(CancellationToken cancellationToken)
    {
        var source = _source;
        var bytes = await ReadBoundedAsync(source, 1024 * 1024, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            if (_publicKeyPem is not null) throw new InvalidDataException("The signed update response is missing.");
            return (null, null);
        }
        if (_publicKeyPem is not null)
        {
            // 是否要求签名由受信配置决定，不根据响应内容降级到普通 JSON。
            // 签名证明发布身份，应用/渠道/RID 检查再防止拿到同一发布者的其他目标。
            var manifest = UpdateManifestCodec.Verify(bytes, _publicKeyPem);
            if (manifest.AppId != _applicationId || manifest.Channel != _channel || manifest.Rid != _runtimeIdentifier)
                throw new CryptographicException("The manifest does not belong to the configured update target.");
            if (manifest.Latest is not { } latest) return (null, manifest.MinimumSupportedVersion);
            var artifact = latest.Artifact;
            return (new UpdateCandidate(latest.Version,
                new UpdateArtifact(ResolveDownloadUri(source, artifact.Url), artifact.Size, artifact.Sha256), latest.Notes,
                latest.PublishedAt), manifest.MinimumSupportedVersion);
        }

        var feed = JsonSerializer.Deserialize(bytes, UpdateFeedJsonContext.Default.UpdateFeed)
            ?? throw new InvalidDataException("The update feed is empty.");
        if (string.IsNullOrWhiteSpace(feed.Version) || string.IsNullOrWhiteSpace(feed.Url) ||
            string.IsNullOrWhiteSpace(feed.Sha256) || feed.Size is <= 0)
            throw new InvalidDataException("The update feed requires version, url, SHA-256 and a positive size when supplied.");
        return (new UpdateCandidate(feed.Version, new UpdateArtifact(ResolveDownloadUri(source, feed.Url), feed.Size, feed.Sha256), feed.Notes), null);
    }

    /// <summary>
    /// 以发起检查时的清单地址解析归档 URL，得到 HTTP/HTTPS 下载地址。
    /// </summary>
    private static Uri ResolveDownloadUri(Uri source, string url)
    {
        if (!Uri.TryCreate(source, url, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("The download URL must resolve to an HTTP or HTTPS address.");
        return uri;
    }

    /// <summary>
    /// 按实际响应字节读取有大小上限的控制文档；无内容响应由具体来源契约决定是否接受。
    /// </summary>
    /// <param name="uri">需要读取的控制文档地址。</param>
    /// <param name="limit">最大允许字节数，读取时额外探测一个字节判定是否超限。</param>
    /// <param name="token">取消 HTTP 请求和响应内容读取。</param>
    /// <returns>完整响应字节；无内容响应返回 null。</returns>
    private async Task<byte[]?> ReadBoundedAsync(Uri uri, int limit, CancellationToken token)
    {
        // 先读响应头，再按实际字节限制控制文档；无 Content-Length 的分块响应
        // 同样受限。多读一个字节用来区分“恰好到上限”和“仍有未读内容”。
        using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("The update control document exceeds its size limit.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[Math.Min(limit + 1, 8192)];
        while (true)
        {
            var count = (int)Math.Min(buffer.Length, limit + 1 - output.Length);
            var read = await input.ReadAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            if (read == 0) return output.ToArray();
            output.Write(buffer, 0, read);
            if (output.Length > limit) throw new InvalidDataException("The update control document exceeds its size limit.");
        }
    }

    /// <summary>
    /// 释放内部创建的 HTTP 客户端，不释放借用客户端。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsClient) _client.Dispose();
    }

    /// <summary>
    /// 将显式清单地址或官方服务身份组合为同一个 JSON 检查器。
    /// </summary>
    /// <param name="options">包含应用版本、服务身份和签名配置的参数。</param>
    /// <param name="source">显式地址；不能与服务基地址同时指定。</param>
    /// <param name="httpClient">可选借用客户端；省略时拥有内部客户端。</param>
    /// <returns>拥有内部 HTTP 客户端的检查器，由创建方释放。</returns>
    internal static JsonUpdateChecker FromOptions(UpdateOptions options, Uri? source = null, HttpClient? httpClient = null)
    {
        if (source is not null)
        {
            if (options.ServiceAddress is not null)
                throw new UpdateSourceConfigurationException("Specify either a feed URI or a service base address, not both.");
            return new JsonUpdateChecker(source, httpClient, publicKeyPem: options.PublicKeyPem, applicationId: options.ApplicationId,
                channel: options.ApplicationId is null ? null : options.Channel,
                runtimeIdentifier: options.ApplicationId is null ? null : options.RuntimeIdentifier ?? RuntimeInformation.RuntimeIdentifier);
        }
        var address = options.ServiceAddress ?? throw new UpdateSourceConfigurationException("A service address is required.");
        if (!address.IsAbsoluteUri || address.Scheme is not ("http" or "https") || address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new UpdateSourceConfigurationException("The service base address must be an absolute HTTP URL.");
        if (string.IsNullOrWhiteSpace(options.ApplicationId) || string.IsNullOrWhiteSpace(options.PublicKeyPem) ||
            string.IsNullOrWhiteSpace(options.Channel))
            throw new UpdateSourceConfigurationException("The update service requires an application, public key and channel.");
        var rid = options.RuntimeIdentifier ?? RuntimeInformation.RuntimeIdentifier;
        var root = new Uri(address.AbsoluteUri.TrimEnd('/') + "/");
        var uri = new Uri(root, $"api/updates/{Uri.EscapeDataString(options.ApplicationId)}/{Uri.EscapeDataString(options.Channel)}/{Uri.EscapeDataString(rid)}");
        return new JsonUpdateChecker(uri, httpClient, publicKeyPem: options.PublicKeyPem, applicationId: options.ApplicationId,
            channel: options.Channel, runtimeIdentifier: rid) { _serviceAddress = root };
    }

    /// <summary>
    /// 创建支持匿名渠道目录和渠道选择的标准服务来源。
    /// </summary>
    /// <param name="options">服务地址、应用、公钥和初始渠道；不配置用户认证。</param>
    /// <param name="httpClient">可选借用客户端；代理等传输配置由标准 HttpClient 提供。</param>
    /// <returns>由调用方释放的检查器，同一实例的操作须顺序执行。</returns>
    public static JsonUpdateChecker FromService(UpdateOptions options, HttpClient? httpClient = null) => FromOptions(options, httpClient: httpClient);
}
