using InsightaAI.Agent.Hooks;

namespace InsightaAI.Agent.Cli.Services.Subagents;

/// <summary>
/// Parent-agent interaction channel for subagent approvals and asks
/// (subagent-approval-policy-design.md §3.1). Passthrough routes a subagent's
/// tool-approval requests and ask_user questions through the channel the parent
/// agent already owns; the user makes the final decision.
/// v1 ships the Stdio implementation only (run); the terminal implementation for
/// chat is a follow-up (D5=b: nested Live conflict, design §6).
/// </summary>
public interface ISubagentInteractionChannel
{
    /// <summary>
    /// Tools covered by approval; null = all tools. Mirrors the parent channel's
    /// scope so subagents are measured by the same ruler as the parent (D4).
    /// </summary>
    IReadOnlyList<string>? ApprovalTargetTools { get; }

    /// <summary>Requests a tool-approval decision for a subagent invocation.</summary>
    Task<ToolHookResult> RequestApprovalAsync(
        string subagentId, string invocationId, string toolName, string arguments, CancellationToken ct);

    /// <summary>Routes a subagent's ask_user question to the user.</summary>
    Task<string> AskAsync(
        string subagentId, string invocationId, string question, string[]? choices, bool multipleSelect, CancellationToken ct);
}
