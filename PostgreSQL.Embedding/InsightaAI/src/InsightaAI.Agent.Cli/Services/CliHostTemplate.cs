using InsightaAI.Agents.Subagents.Invocation;

namespace InsightaAI.Agent.Cli.Services;

/// <summary>
/// CLI wrapper carrying the per-assembly <see cref="AgentCreationOptions"/> through the
/// opaque <see cref="ISubagentHostTemplate"/> slot. Constructed by
/// <see cref="CliSubagentDelegationHandler"/> at assembly time; unwrapped (typed) by
/// <see cref="CliInsightaSubagentAdapter"/> at invocation time.
/// </summary>
public sealed record CliHostTemplate(AgentCreationOptions Template) : ISubagentHostTemplate;
