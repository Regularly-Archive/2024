using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Abstractions;

/// <summary>
/// Tool-execution-scoped emitter that lets a tool publish first-class Agent events into the
/// enclosing event stream (same channel that carries ToolStart/ToolEnd). Supplied by the
/// runtime per tool call; null when the tool runs outside an Agent pipeline.
/// Emission is fire-and-forget: a full or completed channel drops the event rather than
/// blocking tool execution.
/// </summary>
public interface IToolEventEmitter
{
    void Emit(AgentEvent evt);
}

/// <summary>Default emitter used by tools outside an Agent execution pipeline (no-op).</summary>
public sealed class NullToolEventEmitter : IToolEventEmitter
{
    public static NullToolEventEmitter Instance { get; } = new();

    private NullToolEventEmitter() { }

    public void Emit(AgentEvent evt) { }
}
