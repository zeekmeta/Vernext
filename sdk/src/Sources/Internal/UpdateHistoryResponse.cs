using System.Text.Json.Serialization;

namespace Vernext.Sources.Internal;

/// <summary>
/// 标准服务历史响应；身份字段只在此通信边界核对，不要求其他来源提供。
/// </summary>
/// <param name="AppId">应用身份。</param>
/// <param name="Channel">发布渠道。</param>
/// <param name="Rid">目标平台。</param>
/// <param name="Items">本页发布记录。</param>
/// <param name="NextOffset">下一页偏移。</param>
internal sealed record UpdateHistoryResponse(string AppId, string Channel, string Rid, UpdateHistoryItem[] Items, int? NextOffset);

/// <summary>
/// 为标准历史响应提供静态序列化元数据。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdateHistoryResponse))]
internal partial class UpdateHistoryResponseJsonContext : JsonSerializerContext;
