using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Vernext.Files.Internal;

namespace Vernext;

/// <summary>
/// 使用 HTTP 获取完整归档；有预期 SHA-256 时自动复用缓存及续传，使用前仍由验证器校验。
/// </summary>
/// <remarks>可借用带认证和代理配置的客户端；默认创建独立客户端，不复用检查凭据。</remarks>
public sealed class UpdateFileDownloader : IUpdateFileProvider, IDisposable
{
    /// <summary>
    /// 默认单个归档传输上限，单位为字节，防止未声明长度的响应无限写入。
    /// </summary>
    private const long DefaultMaxBytes = 4L * 1024 * 1024 * 1024;
    /// <summary>
    /// 下载请求使用的客户端；认证与代理由该客户端自身配置。
    /// </summary>
    private readonly HttpClient _httpClient;
    /// <summary>
    /// 是否由下载器创建客户端，决定释放下载器时能否一并释放客户端。
    /// </summary>
    private readonly bool _ownsHttpClient;
    /// <summary>
    /// 无摘要候选的临时文件目录；为空时使用系统临时目录。
    /// </summary>
    private readonly string? _directory;
    /// <summary>
    /// 按实际接收字节执行的下载上限，不依赖服务器是否提供长度头。
    /// </summary>
    private readonly long _maxBytes;
    /// <summary>
    /// 拥有下载缓存及其并发保护的具体实现。
    /// </summary>
    private readonly DownloadCache _cache;
    /// <summary>
    /// 标记下载器已释放，阻止发起新的下载。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 创建下载器；未提供客户端时拥有内部创建的客户端。
    /// </summary>
    /// <param name="httpClient">可选借用客户端，由原持有者释放。</param>
    /// <param name="directory">可选下载缓存目录，默认使用按应用路径隔离的当前用户缓存。</param>
    /// <param name="maxBytes">下载上限，默认为 4 GiB，必须大于零。</param>
    /// <param name="maxCacheBytes">闲置缓存预算，默认 4 GiB；零表示使用结束后不保留。</param>
    /// <param name="cacheRetention">未使用缓存的保留时间，默认七天。</param>
    public UpdateFileDownloader(HttpClient? httpClient = null, string? directory = null, long maxBytes = DefaultMaxBytes,
        long maxCacheBytes = DefaultMaxBytes, TimeSpan? cacheRetention = null)
    {
        if (directory is not null) ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _directory = directory is null ? null : Path.GetFullPath(directory);
        _maxBytes = maxBytes;
        _cache = new DownloadCache(directory, maxCacheBytes, cacheRetention ?? TimeSpan.FromDays(7));
        _httpClient = httpClient ?? new HttpClient();
        _ownsHttpClient = httpClient is null;
    }

    /// <summary>
    /// 获取候选归档，核对大小限制并转交文件使用权；并发获取同一归档时可取消等待。
    /// </summary>
    /// <param name="candidate">包含下载地址与可选长度的更新候选。</param>
    /// <param name="progress">可选的字节进度接收器；线程调度由接收器负责。</param>
    /// <param name="cancellationToken">用于取消请求和文件写入的令牌。</param>
    /// <returns>由调用方释放的文件对象；缓存文件释放使用权，临时文件释放时删除。</returns>
    /// <remarks>不执行 SHA-256 校验。失败或取消会收尾在途写入，有摘要的部分下载可留作续传。</remarks>
    public async Task<UpdateFile> GetFileAsync(
        UpdateCandidate candidate,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        var artifact = candidate.Artifact
            ?? throw new InvalidOperationException("The candidate has no artifact metadata.");
        var uri = artifact.DownloadUri
            ?? throw new InvalidOperationException("The candidate has no download URI.");
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("The download URI must use HTTP or HTTPS.");
        if (artifact.Length > _maxBytes) throw new InvalidDataException("The update file exceeds the configured file size limit.");

        if (artifact.Sha256 is null)
        {
            return await UpdateFile.CreatePrivateAsync(_directory, async output =>
            {
                using var request = Request(uri, 0, null);
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Expected a complete update response.");
                CheckEncoding(response);
                var length = response.Content.Headers.ContentLength;
                CheckLength(artifact.Length, length);
                await CopyAsync(response, output, 0, artifact.Length ?? length, length, progress, cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        _cache.Trim(cancellationToken);
        var entry = await _cache.AcquireAsync(artifact.Sha256, cancellationToken).ConfigureAwait(false);
        try
        {
            if (entry.Record.Complete && File.Exists(entry.Payload))
            {
                if (new FileInfo(entry.Payload).Length <= _maxBytes)
                {
                    var file = UpdateFile.FromCache(entry.Payload, entry, reused: true);
                    progress?.Report(new UpdateProgress(UpdateProgressStage.Downloading, file.Length, file.Length));
                    return file;
                }
                // 旧缓存超限时不扫描其正文，直接丢弃后完整获取；合法候选的长度已在入口检查。
                File.Delete(entry.Payload);
            }
            var reused = await DownloadAsync(uri, artifact, entry, progress, cancellationToken).ConfigureAwait(false);
            return UpdateFile.FromCache(entry.Payload, entry, reused);
        }
        catch { entry.Dispose(); throw; }
    }

    /// <summary>
    /// 根据实际已落盘长度续传；只有 206 且范围匹配时追加，200 总是覆盖，416 最多回退一次。
    /// </summary>
    private async Task<bool> DownloadAsync(Uri uri, UpdateArtifact artifact, DownloadCache.Entry entry,
        IProgress<UpdateProgress>? progress, CancellationToken token)
    {
        var source = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
        var offset = entry.Record.Source is not null && File.Exists(entry.Payload) ? new FileInfo(entry.Payload).Length : 0;
        if (offset > _maxBytes || artifact.Length is { } expected && offset > expected) offset = 0;
        for (var attempt = 0; ; attempt++)
        {
            using var request = Request(uri, offset, entry.Record.Source == source ? entry.Record.EntityTag : null);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
            {
                if (response.Content.Headers.ContentRange?.Length == offset && (artifact.Length is null || artifact.Length == offset))
                {
                    entry.Save(entry.Record with { Complete = true, Length = offset });
                    return true; // 最后一次写入后进程退出的文件，仍须经过完整内容校验。
                }
                if (attempt == 0) { offset = 0; continue; }
            }
            response.EnsureSuccessStatusCode();
            CheckEncoding(response);
            var remaining = response.Content.Headers.ContentLength;
            long? length;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (offset == 0 || range?.Unit != "bytes" || range.From != offset || range.To is null || range.To < offset ||
                    remaining is { } count && count != range.To - offset + 1)
                    throw new InvalidDataException("The resumed response range does not match the cached prefix.");
                length = range.Length ?? entry.Record.Length;
                remaining = range.To - offset + 1;
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                offset = 0;
                length = remaining;
            }
            else throw new InvalidDataException("Unexpected update response status.");
            CheckLength(artifact.Length, length);
            var total = artifact.Length ?? length;
            var tag = response.Headers.ETag is { IsWeak: false } etag ? etag.ToString() : null;
            var record = new CacheRecord { Source = source, EntityTag = tag, Length = total };
            // 覆盖时先截断旧正文，再发布新响应身份，避免中断后把旧字节当作新响应前缀。
            await using var output = new FileStream(entry.Payload, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            output.SetLength(offset);
            output.Position = offset;
            entry.Save(record);
            progress?.Report(new UpdateProgress(UpdateProgressStage.Downloading, offset, total));
            await CopyAsync(response, output, offset, total, remaining, progress, token).ConfigureAwait(false);
            entry.Save(record with { Complete = true, Length = output.Length });
            return offset != 0;
        }
    }

    /// <summary>
    /// 请求原始归档字节；地址变化时不沿用旧地址的 ETag，最终身份始终由完整摘要确认。
    /// </summary>
    private static HttpRequestMessage Request(Uri uri, long offset, string? tag)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            if (EntityTagHeaderValue.TryParse(tag, out var etag) && !etag.IsWeak)
                request.Headers.IfRange = new RangeConditionHeaderValue(etag);
        }
        return request;
    }

    /// <summary>
    /// 归档字节偏移不能对应另一种 HTTP 内容编码。
    /// </summary>
    private static void CheckEncoding(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Encoded update responses cannot be used as archive bytes.");
    }

    /// <summary>
    /// 在接收正文前检查候选长度和上限；正文读取仍独立计数。
    /// </summary>
    private void CheckLength(long? expected, long? actual)
    {
        if (expected is not null && actual is not null && expected != actual)
            throw new UpdateFileIntegrityException("The response length does not match the candidate.");
        if (actual > _maxBytes) throw new InvalidDataException("The response exceeds the configured file size limit.");
    }

    /// <summary>
    /// 流式写入并核对本段及全文件长度；取消或网络中断由外层持有者保留已写部分。
    /// </summary>
    private async Task CopyAsync(HttpResponseMessage response, Stream output, long offset, long? total, long? remaining,
        IProgress<UpdateProgress>? progress, CancellationToken token)
    {
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        var completed = offset;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            completed += read;
            if (completed > _maxBytes || total is { } expected && completed > expected ||
                remaining is { } segment && completed - offset > segment)
                throw new InvalidDataException("The downloaded update file exceeds the allowed size.");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            progress?.Report(new UpdateProgress(UpdateProgressStage.Downloading, completed, total));
        }
        if (total is { } length && completed != length || remaining is { } count && completed - offset != count)
            throw new IOException("The update response ended before the complete archive was received.");
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<DownloadCacheInfo?> GetDownloadCacheInfoAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult<DownloadCacheInfo?>(_cache.GetInfo(cancellationToken));
    }

    /// <inheritdoc />
    public Task<DownloadCacheClearResult?> ClearDownloadCacheAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult<DownloadCacheClearResult?>(_cache.Clear(cancellationToken));
    }

    /// <summary>
    /// 释放内部创建的客户端；借用客户端和已返回文件仍由各自持有者管理。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttpClient) _httpClient.Dispose();
    }
}
