using System.Text.Json.Serialization;

namespace Vernext.Sources.Internal;

/// <summary>
/// 普通单版本 JSON 清单的私有传输模型；签名清单使用独立格式。
/// </summary>
/// <param name="Version">候选版本号，由检查器按版本策略比较。</param>
/// <param name="Url">归档的完整 HTTP/HTTPS 地址，或相对于清单地址的 URL。</param>
/// <param name="Sha256">完整归档的 SHA-256 十六进制摘要。</param>
/// <param name="Size">可选归档字节数；提供时必须为正数。</param>
/// <param name="Notes">可选发布说明，供消费应用展示。</param>
internal sealed record UpdateFeed(string Version, string Url, string Sha256, long? Size, string? Notes);

/// <summary>
/// 为普通 JSON 清单生成静态序列化元数据，支持裁剪和 Native AOT。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdateFeed))]
internal partial class UpdateFeedJsonContext : JsonSerializerContext;
