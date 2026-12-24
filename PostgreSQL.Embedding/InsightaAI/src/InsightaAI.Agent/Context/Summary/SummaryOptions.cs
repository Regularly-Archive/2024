using InsightaAI.Agent.Storage.Usage;
using InsightaAI.LLM.Abstractions;

namespace InsightaAI.Agent.Context.Summary;

public sealed record SummaryOptions
{
    public required string Model { get; init; }

    public required Func<string, ILlmClient> ClientFactory { get; init; }

    /// <summary>
    /// 用量记账（usage-statistics-design.md §3.3 v1.1）：注入后每次 LLM 调用（含重试 attempt）
    /// 写一行 source=summary、rounds=1；null = 不记账（单元测试/未装配宿主默认）。
    /// </summary>
    public ITokenUsageStore? UsageStore { get; init; }

    /// <summary>记账归属会话（UsageStore 注入时必配，落库行快照）。</summary>
    public string? SessionId { get; init; }

    /// <summary>记账归属项目（行内快照，无项目为 null）。</summary>
    public string? ProjectId { get; init; }

    public int MaxTokens { get; init; } = 2048;

    public int TargetTokens { get; init; } = 1200;

    public double Temperature { get; init; } = 0.3;

    public int MaxAttempts { get; init; } = 2;

    public int TitleMaxTokens { get; init; } = 256;

    public int TitleMaxAttempts { get; init; } = 2;

    public int TitleMaxCharacters { get; init; } = 40;

    public int TitleFallbackMaxCharacters { get; init; } = 30;
}
