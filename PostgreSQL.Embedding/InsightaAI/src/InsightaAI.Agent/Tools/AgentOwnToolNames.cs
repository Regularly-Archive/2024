namespace InsightaAI.Agent.Tools;

/// <summary>
/// Tools that manage the agent's own session state with no external side effects
/// (docs/architecture/cli-runtime-foundation-design.md §2.1 "放行档"). They never touch
/// the filesystem outside the session directory, the network, or processes, so hosts
/// must NOT trim them from non-interactive registries and MUST NOT approval-gate them —
/// gating a bookkeeping tool only burns an approval round without protecting anything.
/// The deny_list safety floor (SecurityPolicyHook) still applies to everything.
/// </summary>
public static class AgentOwnToolNames
{
    /// <summary>Environment snapshot for the current session (cwd, platform, model info).</summary>
    public const string WhereAmI = "whereami";

    /// <summary>All agent-own tool names, for trim-list subtraction and consistency tests.</summary>
    public static readonly IReadOnlyList<string> All = [WhereAmI, .. BuiltIn.TodoToolNames.All];
}
