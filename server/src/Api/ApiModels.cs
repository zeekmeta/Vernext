namespace Vernext.Server;

/// <summary>
/// 标准服务的发布历史响应，附带身份供 SDK 在通信边界验证。
/// </summary>
/// <param name="AppId">应用身份。</param>
/// <param name="Channel">渠道身份。</param>
/// <param name="Rid">平台身份。</param>
/// <param name="Items">本页发布记录。</param>
/// <param name="NextOffset">下一页偏移。</param>
internal sealed record UpdateHistoryResponse(string AppId, string Channel, string Rid, UpdateHistoryItem[] Items, int? NextOffset);

// 管理 HTTP 模型由 Server 所有；生成的客户端不复刻发布规则。
/// <summary>
/// 创建应用所需的固定标识、显示名称与渠道列表。
/// </summary>
/// <param name="AppId">固定应用标识，用于接口和客户端清单身份。</param>
/// <param name="Name">供管理界面展示的应用名称。</param>
/// <param name="Channels">应用提供的渠道名称列表。</param>
internal sealed record CreateAppRequest(string AppId, string Name, string[] Channels);
/// <summary>
/// 可编辑的应用名称和渠道列表，不允许修改应用身份。
/// </summary>
/// <param name="Name">新的显示名称。</param>
/// <param name="Channels">编辑后的渠道列表；已被发布记录使用的渠道必须保留。</param>
/// <param name="ConcurrencyStamp">读取应用时取得的并发令牌。</param>
internal sealed record EditAppRequest(string Name, string[] Channels, string ConcurrencyStamp);
/// <summary>
/// 新版本草稿的版本号、发布说明和本次计划上传的平台。
/// </summary>
/// <param name="Version">可按服务版本规则比较的版本号。</param>
/// <param name="Notes">发布说明。</param>
/// <param name="Rids">本次版本计划交付的目标平台列表。</param>
internal sealed record DraftRequest(string Version, string Notes, string[] Rids);
/// <summary>
/// 编辑草稿的完整可变内容及读取时的修订号，用于检测并发修改。
/// </summary>
/// <param name="Revision">用户读取草稿时的修订号，用于并发检查。</param>
/// <param name="Version">编辑后的版本号。</param>
/// <param name="Notes">编辑后的发布说明。</param>
/// <param name="Rids">编辑后的目标平台列表。</param>
internal sealed record EditDraftRequest(long Revision, string Version, string Notes, string[] Rids);
/// <summary>
/// 发布者确认的单个平台归档身份。
/// </summary>
/// <param name="Rid">目标平台标识。</param>
/// <param name="Sha256">完整归档的十六进制 SHA-256 摘要。</param>
internal sealed record ExpectedArtifactRequest(string Rid, string Sha256);
/// <summary>
/// 确认发布的版本修订号、渠道策略及全部归档。
/// </summary>
/// <param name="Revision">确认发布内容时读到的版本修订号。</param>
/// <param name="IsForced">此渠道发布是否要求低于该版本的用户更新。</param>
/// <param name="ExpectedArtifacts">发布者逐一确认的全部平台及归档摘要。</param>
internal sealed record PublishReleaseRequest(long Revision, bool IsForced, IReadOnlyList<ExpectedArtifactRequest> ExpectedArtifacts);
/// <summary>
/// 修改已有渠道发布的强制更新标记。
/// </summary>
/// <param name="Revision">读取发布状态时的版本修订号。</param>
/// <param name="IsForced">该渠道是否要求低于此版本的用户更新。</param>
internal sealed record UpdateForcedRequest(long Revision, bool IsForced);
/// <summary>
/// 创建发布令牌时填写的可读名称，权限范围由 URL 中的应用决定。
/// </summary>
/// <param name="Name">用于识别令牌用途的显示名称。</param>
internal sealed record TokenRequest(string Name);
/// <summary>
/// 管理员登录输入，仅用于验证，不直接持久化明文密码。
/// </summary>
/// <param name="Username">管理员账号。</param>
/// <param name="Password">本次请求提供的密码，不直接持久化。</param>
internal sealed record CredentialsRequest(string Username, string Password);
/// <summary>
/// 首次初始化的进程令牌及管理员凭据。
/// </summary>
/// <param name="Token">当前服务进程输出的首次初始化令牌。</param>
/// <param name="Username">要创建的管理员账号。</param>
/// <param name="Password">初始管理员密码，保存前派生摘要。</param>
internal sealed record SetupRequest(string Token, string Username, string Password);
/// <summary>
/// 替换管理员账号及密码的输入，保存时重新生成凭据摘要与安全戳。
/// </summary>
/// <param name="Username">保存后的管理员账号。</param>
/// <param name="Password">新密码，保存时使用新随机盐派生摘要。</param>
internal sealed record AdminRequest(string Username, string Password);
/// <summary>
/// 浏览器当前初始化、认证状态及后续写请求需要的 CSRF 令牌。
/// </summary>
/// <param name="Initialized">服务是否已完成首次管理员设置。</param>
/// <param name="Authenticated">当前请求是否拥有有效管理员会话。</param>
/// <param name="Username">已认证管理员的账号；未认证时为空。</param>
/// <param name="CsrfToken">后续浏览器写请求需要携带的防伪令牌。</param>
internal sealed record SessionView(bool Initialized, bool Authenticated, string? Username, string CsrfToken);
/// <summary>
/// 管理界面显示的服务版本、数据目录和实际监听地址。
/// </summary>
/// <param name="Version">正在运行的服务程序集版本。</param>
/// <param name="DataDirectory">服务实际使用的数据根目录。</param>
/// <param name="Addresses">宿主实际监听的地址。</param>
internal sealed record ServiceView(string Version, string DataDirectory, string[] Addresses);
/// <summary>
/// 客户端接入所需的服务地址、应用身份、发布公钥及可选渠道。
/// </summary>
/// <param name="ServiceAddress">客户端应访问的服务根地址。</param>
/// <param name="AppId">客户端需要绑定的应用标识。</param>
/// <param name="PublicKeyPem">用于验证应用清单的 PEM 公钥。</param>
/// <param name="Channels">该应用允许选择的渠道名称。</param>
internal sealed record IntegrationView(string ServiceAddress, string AppId, string PublicKeyPem, string[] Channels);
/// <summary>
/// 发布令牌的可展示元数据，不包含原始令牌或验证摘要。
/// </summary>
/// <param name="Id">令牌记录标识，不是认证密钥。</param>
/// <param name="Name">令牌用途的显示名称。</param>
/// <param name="Revoked">该令牌是否已撤销。</param>
/// <param name="CreatedAt">令牌创建时间。</param>
internal sealed record TokenView(string Id, string Name, bool Revoked, DateTimeOffset CreatedAt);
/// <summary>
/// 仅创建时返回的发布令牌，原始 Token 不再从列表接口提供。
/// </summary>
/// <param name="Id">新令牌的记录标识。</param>
/// <param name="Name">令牌的显示名称。</param>
/// <param name="Token">仅创建时返回一次的原始发布令牌。</param>
internal sealed record CreatedToken(string Id, string Name, string Token);
/// <summary>
/// 一个 RID 的完整归档身份、原文件名、格式、大小及 SHA-256 摘要。
/// </summary>
/// <param name="Id">服务生成的归档标识。</param>
/// <param name="Rid">归档对应的目标平台。</param>
/// <param name="FileName">上传时的原文件名，仅作元数据使用。</param>
/// <param name="Format">完整归档格式，当前为 zip 或 tar.gz。</param>
/// <param name="Size">服务实际接收的字节数。</param>
/// <param name="Sha256">服务计算的完整归档 SHA-256 摘要。</param>
internal sealed record ArtifactView(string Id, string Rid, string FileName, string Format, long Size, string Sha256);
/// <summary>
/// 版本在一个渠道的发布状态和时间，撤回后记录仍保留。
/// </summary>
/// <param name="Channel">该次发布对应的渠道。</param>
/// <param name="Active">该版本在此渠道是否仍参与更新选择。</param>
/// <param name="IsForced">本条有效发布是否贡献强制更新要求。</param>
/// <param name="PublishedAt">首次发布到该渠道的时间。</param>
internal sealed record PublicationView(string Channel, bool Active, bool IsForced, DateTimeOffset PublishedAt);

/// <summary>
/// 一次渠道发布对平台升级要求的影响，由服务端按有效发布事实计算。
/// </summary>
/// <param name="Channel">目标渠道。</param>
/// <param name="Rid">目标平台。</param>
/// <param name="CurrentMinimumVersion">当前强制边界，空表示没有要求。</param>
/// <param name="OptionalMinimumVersion">将本条发布设为普通更新后的强制边界。</param>
/// <param name="ForcedMinimumVersion">将本条发布设为强制更新后的强制边界。</param>
internal sealed record PublicationImpactView(string Channel, string Rid, string? CurrentMinimumVersion,
    string? OptionalMinimumVersion, string ForcedMinimumVersion);
/// <summary>
/// 供两种管理客户端使用的版本快照，包含修订、封存、平台与发布状态。
/// </summary>
/// <param name="Id">服务端版本标识。</param>
/// <param name="Version">对客户端发布的版本号。</param>
/// <param name="Notes">发布说明。</param>
/// <param name="Rids">计划交付的平台列表。</param>
/// <param name="Revision">并发修改使用的递增修订号。</param>
/// <param name="Sealed">是否曾发布并封存内容；撤回后仍保持封存。</param>
/// <param name="CreatedAt">草稿创建时间。</param>
/// <param name="Artifacts">已保存的各平台归档。</param>
/// <param name="Publications">各渠道的发布或撤回状态。</param>
internal sealed record ReleaseView(string Id, string Version, string Notes, string[] Rids, long Revision, bool Sealed,
    DateTimeOffset CreatedAt, ArtifactView[] Artifacts, PublicationView[] Publications);
/// <summary>
/// 管理列表中的版本摘要。
/// </summary>
/// <param name="Id">服务端版本标识。</param>
/// <param name="Version">对客户端发布的版本号。</param>
/// <param name="NotesPreview">更新说明的首行，超长时截断并追加省略号。</param>
/// <param name="Rids">按计划顺序排列的目标平台。</param>
/// <param name="Revision">版本的递增修订号。</param>
/// <param name="Sealed">是否曾发布并封存内容。</param>
/// <param name="CreatedAt">草稿创建时间。</param>
/// <param name="Publications">按渠道排列的发布及撤回记录。</param>
internal sealed record ReleaseSummaryView(string Id, string Version, string NotesPreview, string[] Rids, long Revision,
    bool Sealed, DateTimeOffset CreatedAt, PublicationView[] Publications);
/// <summary>
/// 同一读取快照中的版本摘要页及分页信息。
/// </summary>
/// <param name="Items">当前页的版本摘要。</param>
/// <param name="TotalCount">应用下的版本记录总数。</param>
/// <param name="Offset">从零开始的分页偏移。</param>
/// <param name="Limit">本页最多返回的记录数。</param>
/// <param name="HasMore">当前页之后是否还有记录。</param>
internal sealed record ReleasePageView(ReleaseSummaryView[] Items, int TotalCount, int Offset, int Limit, bool HasMore);
/// <summary>
/// 用于应用切换的标识与显示名称。
/// </summary>
/// <param name="AppId">固定应用标识。</param>
/// <param name="Name">应用显示名称。</param>
internal sealed record AppOptionView(string AppId, string Name);
/// <summary>
/// 渠道中某个平台当前选择的有效版本及其标识。
/// </summary>
/// <param name="Rid">当前目标平台。</param>
/// <param name="Version">此渠道和平台选中的版本号。</param>
/// <param name="ReleaseId">选中版本的服务端标识。</param>
internal sealed record ChannelTarget(string Rid, string Version, string ReleaseId);
/// <summary>
/// 渠道名称及按 RID 计算的当前发布目标。
/// </summary>
/// <param name="Name">渠道名称。</param>
/// <param name="Targets">按平台计算的当前有效发布目标。</param>
internal sealed record ChannelView(string Name, ChannelTarget[] Targets);
/// <summary>
/// 应用管理视图，包含公开签名身份、渠道目标和版本总数。
/// </summary>
/// <param name="AppId">固定应用标识。</param>
/// <param name="Name">应用显示名称。</param>
/// <param name="PublicKeyPem">清单发布身份的 PEM 公钥。</param>
/// <param name="Channels">渠道及其当前各平台发布目标。</param>
/// <param name="ReleaseCount">应用下的版本记录总数。</param>
/// <param name="ConcurrencyStamp">应用身份、名称和有序渠道列表的并发令牌。</param>
internal sealed record AppView(string AppId, string Name, string PublicKeyPem, ChannelView[] Channels, int ReleaseCount,
    string ConcurrencyStamp);
/// <summary>
/// 统一问题响应，携带状态码、业务错误码及请求追踪标识。
/// </summary>
/// <param name="Type">问题类型 URI。</param>
/// <param name="Title">该类问题的简短标题。</param>
/// <param name="Status">HTTP 状态码。</param>
/// <param name="Detail">本次失败的可读说明。</param>
/// <param name="Code">供客户端判断的稳定业务错误码。</param>
/// <param name="TraceId">可用于关联服务日志的请求标识。</param>
internal sealed record ApiProblem(string Type, string Title, int Status, string Detail, string Code, string? TraceId);
