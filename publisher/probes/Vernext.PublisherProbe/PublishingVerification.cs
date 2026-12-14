using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Vernext.Publisher;
using Vernext.Publisher.Api;

/// <summary>
/// 用 Publisher 实际构建、打包和管理客户端发布桌面示例，供隔离端到端演练消费。
/// </summary>
/// <remarks>不创建发布窗口，不访问个人偏好或 Windows 凭据；不代替发布确认窗口的交互验收。</remarks>
internal static class PublishingVerification
{
    /// <summary>
    /// 构建指定发布配置，上传并发布 2.0.0，记录服务保存的归档身份。
    /// </summary>
    /// <param name="args">服务地址、应用标识、临时令牌文件、示例项目、发布配置和报告路径。</param>
    internal static async Task RunAsync(string[] args)
    {
        if (args is not ["--publish", var service, var appId, var tokenFile, var project, var profile, var reportPath])
            throw new ArgumentException("Usage: --publish <service> <app-id> <token-file> <sample-project> <publish-profile> <report-path>");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        using var http = new HttpClient { BaseAddress = new Uri(service), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await File.ReadAllTextAsync(tokenFile, token)).Trim());
        var api = new ManagementClient(http);
        var apps = await api.ListAppsAsync(token);
        if (apps.Count != 1 || apps.Single().AppId != appId) throw new InvalidOperationException("Unexpected publishing token scope.");

        Action<string> log = Console.WriteLine;
        try
        {
            await PublisherBuild.PublishAsync(project, Path.Combine(Path.GetDirectoryName(reportPath)!, "missing.pubxml"),
                "Release", "win-x64", log, token);
            throw new Exception("A missing publish profile was accepted.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("未找到发布配置", StringComparison.Ordinal)) { }
        var (directory, version, rid, entry) = await PublisherBuild.PublishAsync(project, profile, "Release", "win-x64", log, token);
        if (version != "2.0.0" || rid != "win-x64" || !File.Exists(Path.Combine(directory, entry)))
            throw new InvalidOperationException("Unexpected sample build identity.");
        // 包内同名默认配置与旧安装的本地配置不同，验证保留规则确实生效。
        await File.WriteAllTextAsync(Path.Combine(directory, "settings.txt"), "package default settings", token);
        var session = new PublishingSession();
        var release = await session.UploadAsync(api, appId, version, "Publisher 构建与发布，升级到 2.0.0，保留配置、日志和包外文件。",
            rid, directory, false, log, new Progress<double>(), token);
        var archive = session.Archive ?? throw new InvalidOperationException("Missing local archive.");
        var confirmed = session.Confirmed ?? throw new InvalidOperationException("The uploaded archive was not confirmed.");
        var artifact = release.Artifacts.Single();
        if (artifact.Size != archive.Size || !string.Equals(artifact.Sha256, archive.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Stored archive differs from Publisher output.");
        release = await session.SubmitAsync(confirmed, "stable", false, false, token);
        release = await api.GetReleaseAsync(appId, release.Id, token);
        if (!release.Sealed || !release.Publications.Any(p => p.Channel == "stable" && p.Active))
            throw new InvalidOperationException("Publication did not become visible.");
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
        {
            Passed = true, MissingProfileRejected = true, ServiceAddress = service, ApplicationId = appId, Version = version, RuntimeIdentifier = rid,
            BuildDirectory = directory, ArchivePath = archive.Path, ArchiveSha256 = archive.Sha256, ArchiveSize = archive.Size,
            ReleaseId = release.Id, ArtifactId = artifact.Id, Channel = "stable"
        }, new JsonSerializerOptions { WriteIndented = true }), token);
        Console.WriteLine($"Publisher build, archive, upload and publication passed: {reportPath}");
    }
}
