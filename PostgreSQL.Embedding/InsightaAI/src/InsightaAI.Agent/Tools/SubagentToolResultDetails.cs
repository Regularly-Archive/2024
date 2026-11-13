namespace InsightaAI.Agent.Tools;

using InsightaAI.LLM.Models;

/// <summary>
/// delegate / delegate_batch 结果的结构化明细（ToolResult.Details 载荷，#34 S1）。
/// 形状即桌面 extractSubagentRuns 的检测契约：{ results: [...], artifactsDir }——
/// 改字段必须同步 packages/shared/src/subagent.ts（SubagentRunData）。仅供 UI 事件
/// 通道（AgentToolEndEvent.Details），不进模型上下文。
/// </summary>
public sealed record SubagentToolResultDetails
{
    public required IReadOnlyList<SubagentRunDetail> Results { get; init; }

    /// <summary>子会话产物目录（单路委托的顶层便捷字段；batch 由条目各自携带）。</summary>
    public string? ArtifactsDir { get; init; }
}

/// <summary>单条子代理运行明细（字段与桌面 SubagentRunData 对齐，camelCase 序列化）。</summary>
public sealed record SubagentRunDetail
{
    public required string Agent { get; init; }

    /// <summary>子代理接受的任务描述（桌面卡片展示，来自 delegate 请求参数）。</summary>
    public string? Task { get; init; }

    public string? Model { get; init; }

    /// <summary>
    /// 整轮消耗（共享 LLM 归一口径：InputTokens 含 cache，与 SubagentInvocationResult.Usage
    /// 同型）。桌面卡片展示 TotalTokens；拆分值供成本细览。
    /// </summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>0 = 成功；非 0 = 失败（桌面据此判 status: done / error）。</summary>
    public int? ExitCode { get; init; }

    /// <summary>失败原因（exitCode 非 0 时展示在卡片上，免点开子会话）。</summary>
    public string? Error { get; init; }

    /// <summary>子会话消息文件绝对路径（模型脚注同源，桌面可打开）。</summary>
    public string? SessionFile { get; init; }

    /// <summary>子会话 id（桌面 childSessionId → session replay 检视入口）。</summary>
    public string? ChildSessionId { get; init; }

    /// <summary>子会话产物目录（batch 场景条目级携带）。</summary>
    public string? ArtifactsDir { get; init; }


    public SubagentType SubagentType { get; init; }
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
