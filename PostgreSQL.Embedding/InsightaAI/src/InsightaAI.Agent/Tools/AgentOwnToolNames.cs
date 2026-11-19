namespace InsightaAI.Agent.Tools;

/// <summary>
/// The default-allow tier ("放行档", docs/architecture/cli-runtime-foundation-design.md §2.1):
/// tools that manage the agent's own session state or perform read-only self-introspection,
/// with no external side effects. They never write outside the session directory, touch the
/// network, or spawn processes (search_memory reads the user's own memory store read-only —
/// same trust domain as the session). Hosts must NOT trim them from non-interactive registries
/// and MUST NOT approval-gate them in any channel/policy — gating a bookkeeping or read-only
/// introspection tool only burns an approval round without protecting anything.
/// The deny_list safety floor (SecurityPolicyHook) still applies to everything.
/// </summary>
public static class AgentOwnToolNames
{
    /// <summary>Environment snapshot for the current session (cwd, platform, model info).</summary>
    public const string WhereAmI = "whereami";

    /// <summary>Read-only recall over the user's own long-term memory (2026-11-19 入档).</summary>
    public const string SearchMemory = "search_memory";

    /// <summary>All default-allow tool names, for trim-list subtraction, approval exemptions and consistency tests.</summary>
    public static readonly IReadOnlyList<string> All = [WhereAmI, SearchMemory, .. BuiltIn.TodoToolNames.All];
}
