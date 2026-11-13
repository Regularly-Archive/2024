using InsightaAI.LLM.Models;

namespace InsightaAI.Agents.Subagents.Invocation;

public enum SubagentInvocationStatus
{
    Completed,
    Failed,
    Cancelled
}

/// <summary>Host-neutral result of one subagent invocation.</summary>
public sealed record SubagentInvocationResult
{
    public required string InvocationId { get; init; }
    public required SubagentInvocationStatus Status { get; init; }
    public string? SessionId { get; init; }

    /// <summary>
    /// LLM-actionable reference to the persisted child run (absolute path to the session file).
    /// Unlike <see cref="SessionId"/> this is always something the calling agent can open and
    /// re-read; adapters without a persisted run leave it null.
    /// </summary>
    public string? SessionReference { get; init; }

    /// <summary>
    /// Model identifier the child run actually executed with (e.g. "glm-5.3-flash"), for the
    /// desktop run card and telemetry. Adapters that cannot know it leave it unset.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Absolute path of the child run's tool-result artifact directory. Adapters without a
    /// persisted layout leave it unset.
    /// </summary>
    public string? ArtifactsDir { get; init; }

    /// <summary>
    /// Token consumption of the whole invocation, accumulated across all rounds in the shared
    /// LLM normalization (InputTokens includes cache per the AnthropicAdapter convention).
    /// Null means no round ever reported usage — a non-null zero is a real zero, which keeps
    /// "not reported" and "actually zero" distinguishable for cost accounting.
    /// </summary>
    public TokenUsage? Usage { get; init; }

    public string? Output { get; init; }
    public string? Error { get; init; }
}
