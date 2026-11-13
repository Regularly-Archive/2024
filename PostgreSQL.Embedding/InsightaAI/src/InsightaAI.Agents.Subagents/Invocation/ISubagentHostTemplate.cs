namespace InsightaAI.Agents.Subagents.Invocation;

/// <summary>
/// Opaque carrier for host-provided, per-invocation state (the CLI wraps its
/// <c>AgentCreationOptions</c>). The Subagents package intentionally knows nothing about
/// the payload — adapters cast it back to their own wrapper type and fail fast on a
/// missing or foreign carrier. Introduced by adapter singletonization (foundation design
/// §3.0): adapters hold only app-lifetime services; per-assembly state rides the request.
/// </summary>
public interface ISubagentHostTemplate
{
}
