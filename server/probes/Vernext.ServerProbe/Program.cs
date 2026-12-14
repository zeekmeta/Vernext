using Vernext;

// 使用公开 SDK 入口校验发布归档、历史分页或指定的版本策略。
if (args.Length is not (5 or 6 or 9))
{
    Console.Error.WriteLine("Usage: Vernext.ServerProbe <base-url> <app-id> <channel> <rid> <public-key-pem-file> [--parallel-check | expected-history-csv | current latest-or-- minimum-or-- required]");
    return 2;
}

var root = new Uri(args[0].TrimEnd('/') + "/");
var options = new UpdateOptions
{
    ServiceAddress = root,
    ApplicationId = args[1],
    Channel = args[2],
    RuntimeIdentifier = args[3],
    PublicKeyPem = await File.ReadAllTextAsync(args[4]),
    CurrentVersion = args.Length == 9 ? args[5] : "1.0.0"
};
var manifestUri = new Uri(root, $"api/updates/{Uri.EscapeDataString(args[1])}/{Uri.EscapeDataString(args[2])}/{Uri.EscapeDataString(args[3])}");
if (args.Length == 6 && args[5] == "--parallel-check")
{
    // 在固定发布状态下请求实际服务，每个响应都用预先取得的独立公钥验签并核对完整清单。
    using var http = new HttpClient();
    var expected = UpdateManifestCodec.Verify(await http.GetByteArrayAsync(manifestUri), options.PublicKeyPem);
    if (expected.AppId != args[1] || expected.Channel != args[2] || expected.Rid != args[3] || expected.Latest is null)
        throw new InvalidOperationException("Unexpected reference manifest.");
    await Parallel.ForEachAsync(Enumerable.Range(0, 512), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (_, token) =>
    {
        var response = await http.GetByteArrayAsync(manifestUri, token);
        if (UpdateManifestCodec.Verify(response, options.PublicKeyPem) != expected)
            throw new InvalidOperationException("Concurrent checks returned different manifests.");
    });
    Console.WriteLine("Verified 512 signed HTTP responses with up to 32 concurrent requests.");
    return 0;
}
using var downloader = new UpdateFileDownloader(directory: Path.Combine(Path.GetTempPath(), "vernext-server-probe-" + Guid.NewGuid().ToString("N")));
using var updater = UpdateManager.Create(options, fileProvider: downloader);

if (args.Length == 6)
{
    var expected = args[5].Split(',');
    var offset = 0;
    while (true)
    {
        var page = await updater.GetHistoryAsync(offset)
            ?? throw new InvalidOperationException("The standard service did not return a history page.");
        if (page.Items.Length == 0 || !page.Items.Select(item => item.Version).SequenceEqual(expected.Skip(offset).Take(page.Items.Length)))
            throw new InvalidOperationException($"Unexpected history items at offset {offset}.");
        offset += page.Items.Length;
        if (page.NextOffset is null) break;
        if (page.NextOffset != offset || offset >= expected.Length)
            throw new InvalidOperationException($"Unexpected history continuation at offset {offset}.");
    }
    if (offset != expected.Length) throw new InvalidOperationException("The SDK history ended early.");
    Console.WriteLine($"Verified all {offset} history items through the SDK.");
    return 0;
}

var result = await updater.CheckAsync();
var history = await updater.GetHistoryAsync()
    ?? throw new InvalidOperationException("The standard service did not provide history through the manager.");
if (args.Length == 9)
{
    var latest = args[6] == "-" ? null : args[6];
    var minimum = args[7] == "-" ? null : args[7];
    if (result.Latest?.Version != latest || result.MinimumSupportedVersion != minimum || result.IsRequired != bool.Parse(args[8]))
        throw new InvalidOperationException($"Unexpected check: latest={result.Latest?.Version}; minimum={result.MinimumSupportedVersion}; required={result.IsRequired}");
    Console.WriteLine($"Verified: latest={latest}; minimum={minimum}; required={result.IsRequired}");
    return 0;
}
var candidate = result.Update;
if (candidate is null)
{
    Console.WriteLine("No update.");
    return 1;
}

if (candidate.Artifact is not { DownloadUri: not null } artifact)
{
    Console.Error.WriteLine($"Candidate {candidate.Version} has no downloadable artifact.");
    return 2;
}

using var explicitUpdater = UpdateManager.Create(manifestUri, options with { ServiceAddress = null });
if (await explicitUpdater.GetHistoryAsync() is not null)
    throw new InvalidOperationException("An explicit latest-only source unexpectedly provided history.");
var explicitCandidate = (await explicitUpdater.CheckAsync()).Update
    ?? throw new InvalidOperationException("The explicit manifest did not return an update.");
if (explicitCandidate.Version != candidate.Version || explicitCandidate.Artifact is not { } explicitArtifact ||
    explicitArtifact.DownloadUri != artifact.DownloadUri || explicitArtifact.Length != artifact.Length ||
    explicitArtifact.Sha256 != artifact.Sha256)
    throw new InvalidOperationException("The service and explicit manifest returned different update artifacts.");

var verifier = new Sha256Verifier();
foreach (var selected in new[] { candidate, explicitCandidate })
{
    using var file = await downloader.GetFileAsync(selected);
    await verifier.VerifyAsync(selected, file);
}
if (await updater.GetDownloadCacheInfoAsync() is not { InUseBytes: 0 } ||
    await updater.ClearDownloadCacheAsync() is not { Errors.Count: 0 } ||
    await updater.GetDownloadCacheInfoAsync() is not { TotalBytes: 0 })
    throw new InvalidOperationException("The manager could not inspect and clear the downloaded archive.");
Console.WriteLine($"Verified both signed sources: {candidate.Version}; {artifact.Length} bytes; SHA-256 matched; history={history.Items.Length}; cache cleared.");
return 0;
