using System.Text.Json.Serialization;

namespace Vernext;

/// <summary>
/// 匿名渠道目录；只描述可选渠道，不分发信任公钥或改变安装策略。
/// </summary>
public sealed record UpdateChannels
{
    /// <summary>
    /// 应用允许选择的渠道标识，区分大小写；空数组表示暂未配置渠道。
    /// </summary>
    [JsonPropertyName("channels")]
    public required string[] Channels { get; init; }
}

[JsonSerializable(typeof(UpdateChannels))]
internal partial class UpdateChannelsJsonContext : JsonSerializerContext;
