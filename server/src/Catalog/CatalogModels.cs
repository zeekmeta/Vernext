namespace Vernext.Server;

// SQLite 查询映射使用这些具体读模型；归档内容仍由文件系统保存。
/// <summary>
/// 应用持久化的身份、名称与有序渠道，供接入和并发校验使用。
/// </summary>
/// <param name="AppId">固定应用标识。</param>
/// <param name="Name">应用显示名称。</param>
/// <param name="PublicKeyPem">应用清单签名公钥。</param>
/// <param name="Channels">按保存顺序排列的渠道名称。</param>
internal sealed record AppCatalog(string AppId, string Name, string PublicKeyPem, string[] Channels);
/// <summary>
/// 目录内的版本读取模型，组合草稿元数据、归档和各渠道发布。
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
internal sealed record ReleaseRecord(string Id, string Version, string Notes, string[] Rids, long Revision,
    bool Sealed, DateTimeOffset CreatedAt, ArtifactView[] Artifacts, PublicationView[] Publications);
/// <summary>
/// 持久化管理员身份、随机盐、密码摘要及会话安全戳，不包含明文密码。
/// </summary>
/// <param name="Username">唯一管理员账号。</param>
/// <param name="Salt">派生密码摘要时使用的随机盐。</param>
/// <param name="PasswordHash">PBKDF2 派生的密码摘要。</param>
/// <param name="Stamp">凭据变更时更新的会话安全戳。</param>
internal sealed record Administrator(string Username, byte[] Salt, byte[] PasswordHash, string Stamp);
