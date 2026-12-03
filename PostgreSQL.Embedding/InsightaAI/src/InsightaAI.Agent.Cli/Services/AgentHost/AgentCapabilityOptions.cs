using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Definitions;

namespace InsightaAI.Agent.Cli.Services.AgentHost;

/// <summary>
/// Capability switches for one Agent (docs/architecture/cli-runtime-foundation-design.md §3.1).
/// Grant semantics — <c>Use*=true</c> means "granted"; defaults grant everything, so the
/// record is only ever constructed to *reduce* capabilities (subagent token trimming).
/// Description-only concern: <c>CustomInstructions</c> stays on AgentCreationOptions;
/// this layer never carries prompt content, and system-prompt overriding is rejected
/// (Layer 1 core-instructions are always present).
/// </summary>
/// <remarks>
/// Memory is two-dimensional (元培, 2026-11-13): <see cref="UseMemory"/> constrains the
/// <b>long-term</b> dimension only (MemoryTool family + memory injection). The in-session
/// dimension (SessionMemoryHook snapshots / auto-extraction) is unaffected by this switch.
/// </remarks>
public sealed record AgentCapabilityOptions
{
    public static AgentCapabilityOptions Full { get; } = new();

    /// <summary>Skill registry + Layer 4A prompt injection.</summary>
    public bool UseSkills { get; init; } = true;

    /// <summary>MCP registry + Layer 4C prompt injection.</summary>
    public bool UseMcp { get; init; } = true;

    /// <summary>Long-term memory only: the MemoryTool family. Session memory is not governed here.</summary>
    public bool UseMemory { get; init; } = true;

    /// <summary>Planning tools: write_todo + Layer 4E injection (goal joins this tier later).</summary>
    public bool UsePlanning { get; init; } = true;

    /// <summary>Project AGENTS.md (Layer 2). AgentFactory applies this only on the default path;
    /// subagent profiles keep their dedicated definition field.</summary>
    public bool UseProjectInstructions { get; init; } = true;

    /// <summary>
    /// Tool names to exclude for the switched-off groups. Tool-exclusion is the single
    /// enforcement mechanism (AgentConfig.ExcludedToolNames → ToolRegistry.Exclude);
    /// prompt injections follow automatically (todo injection reads the registry, skills /
    /// mcp layers enumerate their registries, memory layer sees no tools).
    /// </summary>
    public IReadOnlyList<string> ToExcludedToolNames()
    {
        var excluded = new List<string>();
        if (!UseSkills)
            excluded.AddRange(SkillToolNames);
        if (!UseMcp)
            excluded.AddRange(McpToolNames);
        if (!UseMemory)
            excluded.AddRange(MemoryToolNames);
        if (!UsePlanning)
            excluded.AddRange(Tools.BuiltIn.TodoToolNames.All);
        return excluded;
    }

    /// <summary>
    /// Maps a subagent definition's <i>request</i> semantics (Enable*=true means "I want it")
    /// into grant semantics, and only grants a group when the host pool actually exposes it —
    /// a request for MCP against a pool without MCP tools stays off instead of failing later.
    /// </summary>
    public static AgentCapabilityOptions FromSubagentRequest(
        InsightaSubagentCapabilities requested,
        ToolRegistry hostPool)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(hostPool);

        return new AgentCapabilityOptions
        {
            UseSkills = requested.EnableSkills && SkillToolNames.All(hostPool.HasTool),
            UseMcp = requested.EnableMcp && McpToolNames.All(hostPool.HasTool),
            UseMemory = requested.EnableMemory && MemoryToolNames.All(hostPool.HasTool),
            // Planning stays off for subagents, by design (主规划/子执行分工):
            // 1) todos.json is the PARENT session's planning view — child writes would either
            //    collide with delegate_batch's parallel write_todo (whole-table replace) or be
            //    invisible to the desktop panel (child-session directory);
            // 2) subagent runs are single-invocation, so the cross-turn value of a todo list
            //    never materializes. Execution progress returns via progress events / artifacts
            //    / child-session replay instead. Complex orchestration tracks steps in the
            //    PARENT's todo list, not the child's.
            UsePlanning = false
        };
    }

    private static readonly string[] SkillToolNames = ["activate_skill", "list_skills"];
    private static readonly string[] McpToolNames = ["list_mcp_tools", "activate_mcp_tool", "deactivate_mcp_tool"];
    private static readonly string[] MemoryToolNames =
        ["save_memory", "update_memory", "delete_memory", "search_memory", "get_user_profile"];
}
