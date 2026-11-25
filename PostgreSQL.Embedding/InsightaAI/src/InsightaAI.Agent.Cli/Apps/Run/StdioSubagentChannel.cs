using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Hooks;

namespace InsightaAI.Agent.Cli.Run;

/// <summary>
/// Stdio passthrough channel (subagent-approval-policy-design.md §3.1): wraps the
/// parent run's shared <see cref="IpcPermissionHook"/> / <see cref="IpcAskChannel"/>
/// instances. Sharing is safe — pending decisions are id-keyed and the JSONL writer
/// holds a write lock — so stdin routing and CancelAll cover subagent requests with
/// zero changes. Frames are tagged source="subagent:&lt;definitionId&gt;" + invocationId.
/// </summary>
/// <remarks>
/// The cancellation token is not consumed here: the underlying IPC primitives are
/// timeout-based and fail closed via CancelAll on host EOF/cancellation, exactly like
/// the parent path. The parameter exists for future channel implementations (terminal).
/// </remarks>
public sealed class StdioSubagentChannel : ISubagentInteractionChannel
{
    private readonly IpcPermissionHook _permission;
    private readonly IpcAskChannel _ask;

    public StdioSubagentChannel(IpcPermissionHook permission, IpcAskChannel ask)
    {
        _permission = permission ?? throw new ArgumentNullException(nameof(permission));
        _ask = ask ?? throw new ArgumentNullException(nameof(ask));
    }

    /// <inheritdoc />
    public IReadOnlyList<string>? ApprovalTargetTools => null; // run's parent approval covers all tools

    /// <inheritdoc />
    public Task<ToolHookResult> RequestApprovalAsync(
        string subagentId, string invocationId, string toolName, string arguments, CancellationToken ct)
        => _permission.RequestAsync(toolName, arguments, $"subagent:{subagentId}", invocationId);

    /// <inheritdoc />
    public Task<string> AskAsync(
        string subagentId, string invocationId, string question, string[]? choices, bool multipleSelect, CancellationToken ct)
        => _ask.AskAsync(question, choices, multipleSelect, $"subagent:{subagentId}", invocationId);
}
