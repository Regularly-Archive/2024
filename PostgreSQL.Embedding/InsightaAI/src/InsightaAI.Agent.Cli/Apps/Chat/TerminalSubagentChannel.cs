using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Cli.UI;

namespace InsightaAI.Agent.Cli.Apps.Chat;

/// <summary>
/// Terminal implementation of <see cref="ISubagentInteractionChannel"/> for interactive
/// chat sessions (subagent-approval-policy-design.md §3.1, D5=b follow-up). Renders
/// subagent approval requests and ask_user questions on the shared terminal, reusing
/// the exact visuals of <see cref="Apps.Chat.TerminalPermissionHook"/> so the user sees one
/// consistent approval UI regardless of which agent is asking — the subagent identity
/// is a highlighted origin label on the ◆ line. Blocking prompts are wrapped by
/// LiveDisplayGate (via the shared UIs) so the delegate tool's own progress Live
/// releases the terminal while the user answers.
/// </summary>
public sealed class TerminalSubagentChannel : ISubagentInteractionChannel
{
    /// <summary>
    /// Tools this channel gates; null = all tools, mirroring the run-side
    /// <see cref="IpcSubagentChannel"/> default (D4: exemptions are handled inside
    /// SubagentPassthroughHook, not by narrowing the channel).
    /// </summary>
    public IReadOnlyList<string>? ApprovalTargetTools { get; init; }

    /// <inheritdoc />
    public Task<ToolHookResult> RequestApprovalAsync(
        string subagentId, string invocationId, string toolName, string arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return TerminalApprovalUi.PromptForPermissionAsync(toolName, arguments, originLabel: subagentId);
    }

    /// <inheritdoc />
    public async Task<string> AskAsync(
        string subagentId, string invocationId, string question, string[]? choices, bool multipleSelect, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await TerminalAskUi.AskAsync(question, choices, multipleSelect, originLabel: subagentId, ct);
    }
}
