using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vernext.DirectoryExecutorProbe;

internal static partial class Program
{
    /// <summary>
    /// 验证匿名渠道协议、完整版本关系、发布说明与切换后的签名身份约束。
    /// </summary>
    private static async Task CheckChannelsAsync()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var handler = new ChannelHandler(key);
        using var http = new HttpClient(handler);
        using var source = JsonUpdateChecker.FromService(new UpdateOptions
        {
            ServiceAddress = new Uri("https://channel.test/root/"), ApplicationId = "probe",
            PublicKeyPem = key.ExportSubjectPublicKeyInfoPem(), RuntimeIdentifier = "win-x64"
        }, http);
        Require((await source.GetChannelsAsync()).SequenceEqual(["stable", "preview", "empty"]), "Channel directory was not read.");
        var current = await source.CheckAsync("2.0.0");
        Require(current.Status == UpdateCheckStatus.Current && current.Update is null && current.Latest?.ReleaseNotes == "stable notes",
            "Current release metadata was lost.");
        handler.Minimum = "1.5.0";
        Require((await source.CheckAsync("1.0.0")).IsRequired && !(await source.CheckAsync("1.5.0")).IsRequired,
            "The support floor must survive a later ordinary release without requiring supported clients to upgrade.");
        handler.Minimum = "2.1.0";
        var unavailable = await source.CheckAsync("1.0.0");
        Require(unavailable.IsRequired && unavailable.Latest is not null && unavailable.Update is null,
            "An unsupported release must not become an install target.");
        handler.Minimum = null;
        var newer = await source.CheckAsync("3.0.0-preview.1");
        Require(newer.Status == UpdateCheckStatus.InstalledNewer && newer.Update is null && newer.Latest?.Version == "2.0.0",
            "Switching to an older channel must not enable downgrade.");
        source.SelectChannel("preview");
        var preview = await source.CheckAsync("2.0.0");
        Require(preview.Status == UpdateCheckStatus.UpdateAvailable && preview.Update?.Version == "3.0.0-preview.2", "Channel selection did not change the check identity.");
        using (var explicitSource = new JsonUpdateChecker(new Uri("https://channel.test/root/api/updates/probe/preview/win-x64"),
            http, key.ExportSubjectPublicKeyInfoPem(), "probe", "preview", "win-x64"))
        {
            var explicitResult = await explicitSource.CheckAsync("2.0.0");
            var download = preview.Update?.Artifact?.DownloadUri;
            Require(download == new Uri("https://channel.test/root/api/artifacts/id") &&
                download == explicitResult.Update?.Artifact?.DownloadUri,
                "Service and explicit sources must resolve one download URI under the service path prefix.");
        }
        handler.WrongIdentity = true;
        await AssertThrowsAsync<CryptographicException>(() => source.CheckAsync("2.0.0"));
        handler.WrongIdentity = false;
        source.SelectChannel("empty");
        var empty = await source.CheckAsync("2.0.0");
        Require(empty.Status == UpdateCheckStatus.NoRelease && empty.Latest is null, "An empty channel must remain distinct from the current version.");
        handler.Minimum = "2.1.0";
        Require((await source.CheckAsync("2.0.0")).IsRequired, "Withdrawing all packages must preserve the signed support requirement.");
        // 原始签名字节覆盖旧平铺协议和缺字段响应，不能经当前模型序列化后补齐 latest。
        foreach (var payload in new[]
        {
            """{"appId":"probe","channel":"empty","rid":"win-x64"}""",
            $$$"""{"appId":"probe","channel":"empty","rid":"win-x64","version":"2.0.0","artifact":{"url":"package.zip","size":1,"sha256":"{{{new string('a', 64)}}}"}}""",
            $$$"""{"appId":"probe","channel":"empty","rid":"win-x64","latest":{"version":"2.0.0","artifact":{"path":"package.zip","size":1,"sha256":"{{{new string('a', 64)}}}"} } }""",
            """{"appId":"probe","channel":"empty","rid":"win-x64","latest":[]}"""
        })
        {
            handler.Response = SignChannelPayload(payload, key);
            await AssertThrowsAsync<JsonException>(() => source.CheckAsync("1.0.0"));
        }
        handler.Response = SignChannelPayload("""{"appId":"probe","channel":"empty","rid":"win-x64","latest":null}""", key);
        Require((await source.CheckAsync("1.0.0")).Status == UpdateCheckStatus.NoRelease,
            "An explicit null latest must remain a valid signed empty result.");
        handler.Response = null;
        handler.NoContent = true;
        await AssertThrowsAsync<InvalidDataException>(() => source.CheckAsync("1.0.0"));
        handler.NoContent = false;
        handler.Directory = "{\"channels\":[\"stable\",\"stable\"]}";
        await AssertThrowsAsync<InvalidDataException>(() => source.GetChannelsAsync());
        handler.Directory = "{\"channels\":[]}";
        Require((await source.GetChannelsAsync()).Count == 0 && source.Channel == "empty", "An empty catalog must not replace the selected channel.");
        handler.Directory = new string('x', 65537);
        await AssertThrowsAsync<InvalidDataException>(() => source.GetChannelsAsync());
        Console.WriteLine("Channels: selection, support floor, signed empty result, HTTP 204, missing latest and old manifest rejection passed.");
    }

    /// <summary>
    /// 签署原始测试 JSON，保留缺字段及旧协议形状供实际读取路径验证。
    /// </summary>
    private static byte[] SignChannelPayload(string payload, ECDsa key)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        var signature = key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Encoding.UTF8.GetBytes($$"""{"payload":"{{Convert.ToBase64String(bytes)}}","signature":"{{Convert.ToBase64String(signature)}}"}""");
    }

    private sealed class ChannelHandler(ECDsa key) : HttpMessageHandler
    {
        public string Directory = "{\"channels\":[\"stable\",\"preview\",\"empty\"]}";
        public bool WrongIdentity;
        public string? Minimum;
        /// <summary>
        /// 可选原始签名响应，用于检查当前模型无法表达的无效协议。
        /// </summary>
        public byte[]? Response;
        /// <summary>
        /// 使用未签名的 HTTP 204 响应更新检查。
        /// </summary>
        internal bool NoContent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.Headers.Authorization is null, "Public update requests must not require login credentials.");
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/root/api/updates/probe/channels")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Directory, Encoding.UTF8, "application/json") });
            var empty = path == "/root/api/updates/probe/empty/win-x64";
            var preview = path == "/root/api/updates/probe/preview/win-x64";
            Require(empty || preview || path == "/root/api/updates/probe/stable/win-x64", "Service path was not rooted at the configured address.");
            if (NoContent) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (Response is not null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Response) });
            var manifest = new UpdateManifest
            {
                AppId = "probe", Channel = empty ? "empty" : preview && !WrongIdentity ? "preview" : "stable", Rid = "win-x64",
                MinimumSupportedVersion = Minimum,
                Latest = empty ? null : new UpdatePublication {
                    Version = preview ? "3.0.0-preview.2" : "2.0.0", Notes = preview ? "preview notes" : "stable notes",
                    Artifact = new ManifestArtifact { Url = "../../../artifacts/id", Size = 1, Sha256 = new string('a', 64) } }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(UpdateManifestCodec.Sign(manifest, key)) });
        }
    }
}
