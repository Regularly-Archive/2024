using InsightaAI.Agent.Abstractions;

namespace InsightaAI.Agent.Tools;

/// <summary>Host-provided execution boundary for a named Agent delegation.</summary>
public interface IAgentDelegationHandler
{
    Task<ToolResult> DelegateAsync(
        AgentDelegationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Validated arguments and parent context for one delegation request.</summary>
public sealed record AgentDelegationRequest
{
    public required string AgentId { get; init; }
    public required string Task { get; init; }
    public required ToolExecutionContext ParentContext { get; init; }
    public bool NotifyParent { get; init; }
}
