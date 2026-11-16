namespace InsightaAI.LLM.Models;

using System.Text.Json.Serialization;

/// <summary>
/// Token 用量统计。显式 camelCase 命名保证双通道同形（事件通道有 naming policy，
/// 存储通道 JsonlMessageStorage 无 policy——显式名优先于 policy）。
/// </summary>
public sealed record TokenUsage
{
    /// <summary>输入 token 数</summary>
    [JsonPropertyName("inputTokens")]
    public int InputTokens { get; init; }

    /// <summary>输出 token 数</summary>
    [JsonPropertyName("outputTokens")]
    public int OutputTokens { get; init; }

    /// <summary>缓存命中 token 数</summary>
    [JsonPropertyName("cacheHitTokens")]
    public int CacheHitTokens { get; init; }

    /// <summary>总 token 数</summary>
    [JsonPropertyName("totalTokens")]
    public int TotalTokens => InputTokens + OutputTokens;

    /// <summary>预估费用 (美元)</summary>
    [JsonPropertyName("estimatedCost")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? EstimatedCost { get; init; }
}
