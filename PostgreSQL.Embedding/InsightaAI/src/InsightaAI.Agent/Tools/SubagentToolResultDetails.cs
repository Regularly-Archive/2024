namespace InsightaAI.Agent.Tools;

using System.Text.Json.Serialization;
using InsightaAI.LLM.Models;

/// <summary>
/// delegate / delegate_batch 结果的结构化明细（ToolResult.Details 载荷，#34 S1-P2）。
/// 形状即桌面 extractSubagentRuns 的检测契约：{ results: [...], artifactsDir }——
/// 改字段必须同步 desktop handoff §3 与 packages/shared/src/subagent.ts。
/// 双出口：AgentToolEndEvent.Details（实时）+ Message.Details → messages.jsonl（回放）。
/// 硬约束：不进模型上下文（Message.Details 不在 Content 里，适配器只序列化 Role+Content）。
/// 序列化：所有字段显式 [JsonPropertyName] camelCase——存储通道（JsonlMessageStorage）无
/// naming policy，事件通道（RunJsonlWriter）有 camelCase policy；显式名优先于 policy，两通道同形。
/// </summary>
public sealed record SubagentToolResultDetails
{
    [JsonPropertyName("results")]
    public required IReadOnlyList<SubagentRunDetail> Results { get; init; }

    /// <summary>子会话产物目录（单路委托的顶层便捷字段；batch 由条目各自携带）。</summary>
    [JsonPropertyName("artifactsDir")]
    public string? ArtifactsDir { get; init; }
}

/// <summary>
/// 单条子代理运行明细（字段与桌面 SubagentRunData 对齐，camelCase 序列化）。
/// progress 快照与 end details 共用此类型；快照必填 Status，end details 也显式携带。
/// </summary>
public sealed record SubagentRunDetail
{
    /// <summary>
    /// 显示名（具名定义 = definition.Id；ad-hoc 克隆体 = null → 序列化省略字段，
    /// desktop 卡片回落 Worker N 占位）。end details 与快照同语义。
    /// </summary>
    [JsonPropertyName("agent")]
    public string? Agent { get; init; }

    /// <summary>子代理接受的任务描述（桌面卡片展示，来自 delegate 请求参数）。</summary>
    [JsonPropertyName("task")]
    public string? Task { get; init; }

    /// <summary>
    /// 运行状态（queued/running/done/failed/aborted）。progress 快照必填；
    /// end details 显式携带（桌面透传，不再靠 exitCode 猜）。
    /// </summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    /// <summary>并行时 1-based 槽位号（按请求顺序）；单路省略。</summary>
    [JsonPropertyName("index")]
    public int? Index { get; init; }

    [JsonPropertyName("model")]
    public string? Model { get; init; }

    /// <summary>
    /// 整轮消耗（共享 LLM 归一口径：InputTokens 含 cache，与 SubagentInvocationResult.Usage
    /// 同型）。桌面卡片展示 TotalTokens；拆分值供成本细览。
    /// </summary>
    [JsonPropertyName("usage")]
    public TokenUsage? Usage { get; init; }

    /// <summary>终态 0/非0；运行中不再用 -1 占位（有显式 Status 后 -1 语义废弃，保留仅为兼容旧消费）。</summary>
    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; init; }

    /// <summary>失败原因（卡片直显，免点开子会话）。</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>子会话消息文件绝对路径（创建后即回填，运行中可点开）。</summary>
    [JsonPropertyName("sessionFile")]
    public string? SessionFile { get; init; }

    /// <summary>子会话 id（桌面 childSessionId → session replay 检视入口）。</summary>
    [JsonPropertyName("childSessionId")]
    public string? ChildSessionId { get; init; }

    /// <summary>子会话产物目录（batch 场景条目级携带）。</summary>
    [JsonPropertyName("artifactsDir")]
    public string? ArtifactsDir { get; init; }

    [JsonPropertyName("subagentType")]
    public SubagentType SubagentType { get; init; }
}

/// <summary>子代理运行状态常量（与上游 Percho 五态词汇一致，handoff §3.3）。</summary>
public static class SubagentRunStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Aborted = "aborted";
}

/// <summary>
/// delegate 结果的遥测用量键（ToolResult.Metadata，OTEL wrapper 消费）。
/// delegate_batch 聚合时按本类键求和——跨层（CLI handler ↔ core 聚合）单一事实来源。
/// </summary>
public static class SubagentMetadataKeys
{
    public const string InputTokens = "subagent.inputTokens";
    public const string OutputTokens = "subagent.outputTokens";
    public const string CacheHitTokens = "subagent.cacheHitTokens";
}

public enum SubagentType
{
    Internal,
    External
}
