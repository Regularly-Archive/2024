using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Tools;

namespace InsightaAI.Agent.Cli.Hooks;

/// <summary>
/// Tool-approval gate for subagents under SubagentApprovalPolicy.Passthrough
/// (subagent-approval-policy-design.md §4.2). Attached by the CLI adapter after
/// agent creation — SecurityPolicyHook (deny_list) is already in the chain and
/// cannot be bypassed: Agent.CheckToolPermissionAsync returns on the first Deny.
/// AllowAlways short-circuits this hook on later calls (EvaluateWhenToolAlwaysAllowed
/// = false), landing in the child session's own permissions.json (D6).
/// </summary>
public sealed class SubagentPassthroughHook : IToolHook
{
    private readonly ISubagentInteractionChannel _channel;
    private readonly string _subagentId;
    private readonly string _invocationId;

    public SubagentPassthroughHook(ISubagentInteractionChannel channel, string subagentId, string invocationId)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _subagentId = subagentId;
        _invocationId = invocationId;
    }

    /// <inheritdoc />
    public IReadOnlyList<string>? TargetTools => _channel.ApprovalTargetTools;

    /// <inheritdoc />
    public bool EvaluateWhenToolAlwaysAllowed => false;

    /// <inheritdoc />
    public Task<ToolHookResult> OnBeforeExecutionAsync(
        string toolName, string arguments, ToolExecutionContext context)
    {
        // Shared exemption guard (ApprovalGateExemptions) — same semantics as IpcPermissionHook.
        if (ApprovalGateExemptions.IsApprovalExempt(toolName))
        {
            return Task.FromResult(ToolHookResult.Allow);
        }

        return _channel.RequestApprovalAsync(_subagentId, _invocationId, toolName, arguments, context.CancellationToken);
    }
}
