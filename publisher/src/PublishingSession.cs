using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Vernext.Publisher.Api;

namespace Vernext.Publisher;

/// <summary>
/// 本次上传从同一文件句柄计算的本地归档身份。
/// </summary>
/// <param name="Path">完整归档的绝对路径。</param>
/// <param name="Rid">本次上传的平台。</param>
/// <param name="Size">文件字节数。</param>
/// <param name="Sha256">完整归档的 SHA-256 摘要。</param>
internal sealed record LocalArchive(string Path, string Rid, long Size, string Sha256);

/// <summary>
/// 本地归档核对通过后，供确认窗口展示并原样提交的版本快照。
/// </summary>
/// <param name="AppId">本次上传的应用。</param>
/// <param name="ReleaseId">目标版本记录。</param>
/// <param name="Version">与上传时完全一致的版本号。</param>
/// <param name="Revision">核对时的服务端修订号。</param>
/// <param name="ActiveChannels">已发布且仍可修改强制标记的渠道。</param>
/// <param name="ExpectedArtifacts">本次确认的全部平台及其摘要。</param>
internal sealed record ConfirmedUpload(string AppId, string ReleaseId, string Version, long Revision, IReadOnlyList<string> ActiveChannels,
    IReadOnlyDictionary<string, string> ExpectedArtifacts);

/// <summary>
/// 串行处理本次上传、只读复核和发布。上传结果未知时保留本地字节身份及查询目标，
/// 只有服务返回的版本和归档与本次输入一致，才可建立发布确认。
/// </summary>
internal sealed class PublishingSession
{
    /// <summary>
    /// 一次上传绑定的客户端和用户输入，重新连接或切换目标后丢弃。
    /// </summary>
    /// <param name="Api">当前连接的管理客户端。</param>
    /// <param name="AppId">选中的应用。</param>
    /// <param name="Version">上传时指定的版本号。</param>
    private sealed record Target(ManagementClient Api, string AppId, string Version)
    {
        /// <summary>
        /// 确定要上传的草稿后设置，失败时仅供只读核对。
        /// </summary>
        internal string? ReleaseId { get; set; }
    }

    /// <summary>
    /// 最近一次上传目标，用引用区分同一应用上的不同尝试。
    /// </summary>
    private Target? _target;
    /// <summary>
    /// 已打包目录的绝对路径，已有归档直接使用所选文件。
    /// </summary>
    private string? _packedDirectory;
    /// <summary>
    /// 本地实际待发的归档，上传失败时保留供重试。
    /// </summary>
    internal LocalArchive? Archive { get; private set; }
    /// <summary>
    /// 已核对的全部平台，缺包、失败或目标变化时为空。
    /// </summary>
    internal ConfirmedUpload? Confirmed { get; private set; }
    /// <summary>
    /// 可在管理台查看或重新核对的版本。
    /// </summary>
    internal string? ReleaseId => _target?.ReleaseId;

    /// <summary>
    /// 切换连接或应用时清除远端目标，保留可复用的本地包。
    /// </summary>
    internal void ClearTarget()
    {
        _target = null;
        Confirmed = null;
    }

    /// <summary>
    /// 更换输入、版本、平台或重新构建时，同时作废已打包的归档。
    /// </summary>
    internal void ClearInput()
    {
        ClearTarget();
        Archive = null;
        _packedDirectory = null;
    }

    /// <summary>
    /// 先撤销上次发布资格，再核对本次文件并上传。重试沿用已打包的字节，保留已有草稿的说明。
    /// </summary>
    internal async Task<ReleaseView> UploadAsync(ManagementClient api, string appId, string version, string notes,
        string rid, string input, bool isArchive, Action<string> log, IProgress<double> progress, CancellationToken token)
    {
        ClearTarget();
        var target = new Target(api, appId, version);
        _target = target;
        _ = UpdateVersion.Compare(version, version);
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(rid))
            throw new InvalidOperationException("请选择产物并填写目标平台。");
        var path = Path.GetFullPath(input);
        var directory = isArchive ? null : path;
        var cached = directory is not null && directory == _packedDirectory && Archive?.Rid == rid ? Archive : null;
        if (directory is not null)
            path = cached?.Path ?? await PublisherBuild.ArchiveAsync(directory, rid, log, token);

        // 文件在散列与传输之间保持打开，禁止其他写入者替换这次待发的字节。
        await using var file = File.OpenRead(path);
        var archive = new LocalArchive(path, rid, file.Length, Convert.ToHexString(await SHA256.HashDataAsync(file, token)));
        file.Position = 0;
        RequireCurrent(target);
        if (cached is not null && cached != archive)
            throw new InvalidOperationException("已打包的归档发生变化，请重新编译或识别产物。");
        Archive = archive;
        _packedDirectory = directory;
        ReleaseView draft;
        try
        {
            draft = await api.GetReleaseByVersionAsync(appId, version, token);
        }
        catch (ApiException<ApiProblem> error) when (error.StatusCode == 404 &&
            string.Equals(error.Result?.Code, "release_missing", StringComparison.Ordinal))
        {
            RequireCurrent(target);
            draft = await api.CreateDraftAsync(appId, new DraftRequest { Version = version, Notes = notes, Rids = [rid] }, token);
        }
        RequireCurrent(target);
        if (draft.Sealed) throw new InvalidOperationException("此版本已经发布，请使用新版本号。");
        if (draft.Version != version)
            throw new InvalidOperationException($"已有同优先级草稿 {draft.Version}，请核对完整版本号后上传。");
        if (!draft.Rids.Contains(rid))
        {
            draft = await api.EditDraftAsync(appId, draft.Id, new EditDraftRequest
            {
                Revision = draft.Revision, Version = draft.Version, Notes = draft.Notes, Rids = [.. draft.Rids, rid]
            }, token);
            RequireCurrent(target);
        }
        target.ReleaseId = draft.Id;
        var format = path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ? "tar.gz" : "zip";
        using var body = new ProgressReadStream(file, progress);
        var uploaded = await api.UploadArtifactAsync(appId, draft.Id, rid, draft.Revision, Path.GetFileName(path), format, body, token);
        return Confirm(target, uploaded);
    }

    /// <summary>
    /// 显式重新读取同一草稿，按本地归档身份核对上传结果。
    /// </summary>
    internal async Task<ReleaseView> RecheckAsync(CancellationToken token)
    {
        if (_target is not { ReleaseId: { } id } target) throw new InvalidOperationException("请先上传草稿。");
        Confirmed = null;
        return Confirm(target, await target.Api.GetReleaseAsync(target.AppId, id, token));
    }

    /// <summary>
    /// 仅提交弹窗已核对的修订和摘要。响应丢失后读取一次实际状态，写请求只发送一次。
    /// </summary>
    internal async Task<ReleaseView> SubmitAsync(ConfirmedUpload upload, string channel, bool forced, bool changeForcedOnly,
        CancellationToken token)
    {
        if (_target is not { } target || !ReferenceEquals(Confirmed, upload))
            throw new InvalidOperationException("发布目标已经改变，请重新核对归档。");
        if (changeForcedOnly && !upload.ActiveChannels.Contains(channel))
            throw new InvalidOperationException("当前渠道尚未发布，请先确认发布。");
        Confirmed = null;
        ReleaseView result;
        try
        {
            result = changeForcedOnly
                ? await target.Api.SetForcedAsync(upload.AppId, upload.ReleaseId, channel,
                    new UpdateForcedRequest { Revision = upload.Revision, IsForced = forced }, token)
                : await target.Api.PublishAsync(upload.AppId, upload.ReleaseId, channel, new PublishReleaseRequest
                {
                    Revision = upload.Revision, IsForced = forced,
                    ExpectedArtifacts = upload.ExpectedArtifacts.Select(a => new ExpectedArtifactRequest { Rid = a.Key, Sha256 = a.Value }).ToArray()
                }, token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException
            or ApiException { StatusCode: >= 200 and < 300 or >= 500 })
        {
            // 收到成功响应头后，正文仍可能缺失或读取中断。复核使用独立超时，避免沿用已取消的提交令牌。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            result = await target.Api.GetReleaseAsync(upload.AppId, upload.ReleaseId, timeout.Token);
        }
        if (!result.Sealed || !result.Publications.Any(p => p.Channel == channel && p.Active && p.IsForced == forced) ||
            result.Artifacts.Count != upload.ExpectedArtifacts.Count || result.Artifacts.Any(a =>
                !upload.ExpectedArtifacts.TryGetValue(a.Rid, out var hash) || !string.Equals(hash, a.Sha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("实际发布状态或归档与本次选择不一致，请重新核对。");
        return Confirm(target, result);
    }

    /// <summary>
    /// 校验本地平台的字节身份，全部计划平台到齐后才生成发布快照。
    /// </summary>
    private ReleaseView Confirm(Target target, ReleaseView release)
    {
        RequireCurrent(target);
        var local = Archive ?? throw new InvalidOperationException("请先上传归档。");
        var remote = release.Artifacts.SingleOrDefault(a => a.Rid == local.Rid);
        if (release.Id != target.ReleaseId || release.Version != target.Version || remote?.Size != local.Size ||
            !string.Equals(remote.Sha256, local.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("远端版本或归档与本次待发文件不一致，请检查版本、平台及 SHA-256 后重新上传。");

        var expected = release.Artifacts.ToDictionary(a => a.Rid, a => a.Sha256, StringComparer.Ordinal);
        if (release.Rids.Count == expected.Count && release.Rids.All(expected.ContainsKey))
            Confirmed = new ConfirmedUpload(target.AppId, release.Id, release.Version, release.Revision,
                release.Publications.Where(p => p.Active).Select(p => p.Channel).ToArray(), expected.AsReadOnly());
        return release;
    }

    /// <summary>
    /// 已切换上下文时忽略旧请求的迟到结果。
    /// </summary>
    private void RequireCurrent(Target target)
    {
        if (!ReferenceEquals(_target, target)) throw new InvalidOperationException("本次发布目标已经改变，请重新上传。");
    }
}
