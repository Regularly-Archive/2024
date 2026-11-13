namespace InsightaAI.Agents.Subagents.Invocation;

/// <summary>
/// Explicit ownership and session linkage for one subagent invocation.
/// It never implies copying the parent conversation into the child.
/// </summary>
public sealed record SubagentInvocationContext
{
    /// <summary>Host-generated identity for this bounded child invocation.</summary>
    public string? InvocationId { get; init; }
    public string? UserId { get; init; }
    public string? SessionId { get; init; }
    public string? ParentSessionId { get; init; }
    public string? ParentInvocationId { get; init; }

    /// <summary>
    /// Host template for this invocation (opaque to this package; see
    /// <see cref="ISubagentHostTemplate"/>). Carries the parent-assembly state that
    /// singleton adapters no longer hold as instance data.
    /// </summary>
    public ISubagentHostTemplate? HostTemplate { get; init; }
}
