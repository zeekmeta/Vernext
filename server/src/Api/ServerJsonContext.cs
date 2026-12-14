using System.Text.Json.Serialization;

namespace Vernext.Server;

/// <summary>
/// 为管理 API 生成静态 JSON 元数据，支持 Minimal API 的 Native AOT 序列化。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CreateAppRequest))]
[JsonSerializable(typeof(EditAppRequest))]
[JsonSerializable(typeof(DraftRequest))]
[JsonSerializable(typeof(EditDraftRequest))]
[JsonSerializable(typeof(PublishReleaseRequest))]
[JsonSerializable(typeof(ExpectedArtifactRequest))]
[JsonSerializable(typeof(UpdateForcedRequest))]
[JsonSerializable(typeof(PublicationImpactView[]))]
[JsonSerializable(typeof(TokenRequest))]
[JsonSerializable(typeof(CredentialsRequest))]
[JsonSerializable(typeof(SetupRequest))]
[JsonSerializable(typeof(AdminRequest))]
[JsonSerializable(typeof(SessionView))]
[JsonSerializable(typeof(ServiceView))]
[JsonSerializable(typeof(IntegrationView))]
[JsonSerializable(typeof(UpdateChannels))]
[JsonSerializable(typeof(UpdateHistoryResponse))]
[JsonSerializable(typeof(TokenView[]))]
[JsonSerializable(typeof(CreatedToken))]
[JsonSerializable(typeof(ArtifactView))]
[JsonSerializable(typeof(ReleaseView))]
[JsonSerializable(typeof(ReleasePageView))]
[JsonSerializable(typeof(AppOptionView[]))]
[JsonSerializable(typeof(AppView))]
[JsonSerializable(typeof(AppView[]))]
[JsonSerializable(typeof(ApiProblem))]
[JsonSerializable(typeof(byte[]))] // OpenAPI 的归档上传请求需要此类型元数据。
internal sealed partial class ServerJsonContext : JsonSerializerContext;
