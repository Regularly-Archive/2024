namespace InsightaAI.Agents.Subagents.Definitions;

/// <summary>
/// A subagent executed as an external pi process (<c>pi --mode json</c>). Unlike Insighta-runtime
/// definitions, pi keeps ownership of its own tool system, approvals and permissions; the host
/// only controls coarse CLI-level knobs (model, prompt identity, thinking level, project trust)
/// and never enforces per-tool restrictions on the child process.
/// </summary>
public sealed record PiSubagentDefinition : SubagentDefinition
{
    public const string Adapter = "pi";

    public override string AdapterKey => Adapter;

    /// <summary>
    /// pi model pattern in <c>provider/id</c> form (e.g. <c>zhipu/glm-5.3-flash</c>).
    /// When omitted, pi falls back to its own configured default model.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Identity injected via <c>--append-system-prompt</c>, keeping pi's own coding-agent prompt
    /// (and therefore its tool protocol) intact. Empty by default.
    /// </summary>
    public string Instructions { get; init; } = string.Empty;

    /// <summary>
    /// pi thinking level (<c>off/minimal/low/medium/high/xhigh/max</c>). Null means pi default.
    /// </summary>
    public string? ThinkingLevel { get; init; }

    /// <summary>
    /// Project trust for the pi process. False (default) runs <c>--no-approve</c> so the child
    /// stays on a clean baseline; true runs <c>--approve</c> to load project-local resources.
    /// </summary>
    public bool ApproveProjectTrust { get; init; }
}
