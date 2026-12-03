using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.Agent.Cli.Services.Subagents;

namespace InsightaAI.Agent.Cli.Services.AgentHost;

/// <summary>
/// CLI wrapper carrying the per-assembly <see cref="AgentCreationOptions"/> through the
/// opaque <see cref="ISubagentHostTemplate"/> slot. Constructed by
/// <see cref="CliSubagentDelegationHandler"/> at assembly time; unwrapped (typed) by
/// <see cref="CliInsightaSubagentAdapter"/> at invocation time.
/// <see cref="Channel"/> optionally carries the parent's interaction channel for
/// SubagentApprovalPolicy.Passthrough (subagent-approval-policy-design.md §3.2);
/// null means no channel — the adapter degrades to Silent with a warning.
/// </summary>
public sealed record CliHostTemplate(
    AgentCreationOptions Template,
    ISubagentInteractionChannel? Channel = null) : ISubagentHostTemplate;
