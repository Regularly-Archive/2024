namespace InsightaAI.Agent.Tools;

/// <summary>
/// Shared exemption guard for approval-gate hooks (IpcPermissionHook, SubagentPassthroughHook,
/// TerminalToolPermissionHook defense-in-depth). Single source of truth for "this tool call never
/// needs an approval round-trip" — previously duplicated verbatim in the IPC and passthrough
/// hooks with mirrored comments (see the two hooks' "same guard" notes).
/// </summary>
/// <remarks>
/// Exempting here skips ONLY the "needs approval" decision of the calling gate hook.
/// SecurityPolicyHook (deny_list) is a separate, unconditional hook in the chain and
/// still evaluates every tool call — the structural guarantee lives in the hook chain,
/// not in this predicate. Enforced by ApprovalGateConsistencyTests (allow-tier ∩ deny
/// floor = ∅), so keep that test green when editing either side.
/// </remarks>
public static class ApprovalGateExemptions
{
    /// <summary>
    /// True when the tool needs no approval in any channel or policy:
    /// <list type="bullet">
    /// <item><see cref="AskUserTool"/> — itself the user-question channel (its own
    /// ask.request protocol); approval-gating it would be double-gating. Protocol-redundancy
    /// exemption, NOT the default-allow tier — ask_user availability varies by policy.</item>
    /// <item><see cref="AgentOwnToolNames.All"/> — agent-own state / read-only self-introspection
    /// tools; approving them burns an interaction round without protecting anything.</item>
    /// </list>
    /// </summary>
    public static bool IsApprovalExempt(string toolName) =>
        string.Equals(toolName, AskUserTool.ToolName, StringComparison.Ordinal)
        || AgentOwnToolNames.All.Contains(toolName, StringComparer.Ordinal);
}
