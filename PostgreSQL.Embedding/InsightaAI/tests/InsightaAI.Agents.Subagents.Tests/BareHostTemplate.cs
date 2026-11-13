using InsightaAI.Agents.Subagents.Invocation;

namespace InsightaAI.Agents.Subagents.Tests;

/// <summary>
/// Bare marker for handler-level tests: the fake adapters behind the dispatcher never
/// unwrap the template, so the marker alone satisfies the CliSubagentDelegationHandler
/// contract without constructing a real AgentCreationOptions (which requires members).
/// </summary>
public sealed class BareHostTemplate : ISubagentHostTemplate;
