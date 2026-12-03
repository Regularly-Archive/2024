using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Hooks;

namespace InsightaAI.Agent.Cli.Apps.Run;

/// <summary>
/// Stdio passthrough channel (subagent-approval-policy-design.md §3.1): wraps the
/// parent run's shared <see cref="IpcPermissionHook"/> / <see cref="IpcAskChannel"/>
/// instances. Sharing is safe — pending decisions are id-keyed and the JSONL writer
/// holds a write lock — so stdin routing and CancelAll cover subagent requests with
/// zero changes. Frames are tagged source="subagent:&lt;definitionId&gt;" + invocationId.
/// </summary>
/// <remarks>
/// <paramref name="runToken"/> is the parent run's cancellation source (#51): a cancelled
/// run fails closed suspended subagent approvals immediately instead of parking them for
/// the full timeout. The ct parameters from callers stay unconsumed — run-level scope
/// comes from the single token captured at construction.
/// </remarks>
public sealed class StdioSubagentChannel : ISubagentInteractionChannel
{
    private readonly IpcPermissionHook _permission;
    private readonly IpcAskChannel _ask;
    private readonly CancellationToken _runToken;

    public StdioSubagentChannel(IpcPermissionHook permission, IpcAskChannel ask, CancellationToken runToken = default)
    {
        _permission = permission ?? throw new ArgumentNullException(nameof(permission));
        _ask = ask ?? throw new ArgumentNullException(nameof(ask));
        _runToken = runToken;
    }

    /// <inheritdoc />
    public IReadOnlyList<string>? ApprovalTargetTools => null; // run's parent approval covers all tools

    /// <inheritdoc />
    public Task<ToolHookResult> RequestApprovalAsync(
        string subagentId, string invocationId, string toolName, string arguments, CancellationToken ct)
        => _permission.RequestAsync(toolName, arguments, $"subagent:{subagentId}", invocationId, _runToken);

    /// <inheritdoc />
    public Task<string> AskAsync(
        string subagentId, string invocationId, string question, string[]? choices, bool multipleSelect, CancellationToken ct)
        => _ask.AskAsync(question, choices, multipleSelect, $"subagent:{subagentId}", invocationId, _runToken);
}
