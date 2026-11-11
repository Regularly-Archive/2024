using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Catalog;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Services;

/// <summary>CLI host bridge from DelegateTool to named local Subagent invocations.</summary>
public sealed class CliSubagentDelegationHandler : IAgentDelegationHandler
{
    private readonly ISubagentCatalog _catalog;
    private readonly SubagentDispatcher _dispatcher;
    private readonly string _userId;

    public CliSubagentDelegationHandler(ISubagentCatalog catalog, SubagentDispatcher dispatcher, string userId)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        _catalog = catalog;
        _dispatcher = dispatcher;
        _userId = userId;
    }

    public async Task<ToolResult> DelegateAsync(AgentDelegationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var definition = await _catalog.FindAsync(request.AgentId, cancellationToken);
        if (definition == null)
            return ToolResult.FromError($"Subagent '{request.AgentId}' was not found in the local catalog.");

        var invocationId = Guid.NewGuid().ToString("N");
        var result = await _dispatcher.InvokeAsync(new SubagentInvocationRequest
        {
            Definition = definition,
            Input = request.Task,
            Context = new SubagentInvocationContext
            {
                InvocationId = invocationId,
                UserId = _userId,
                ParentSessionId = request.ParentContext.SessionId,
                ParentInvocationId = request.ParentContext.ToolCallId
            },
            Progress = new ParentToolProgressReporter(request.ParentContext.Progress)
        }, cancellationToken);

        if (result.Status != SubagentInvocationStatus.Completed)
        {
            // Failed delegations burn real tokens too; keep their cost visible to telemetry.
            return ToolResult.FromError(result.Error ?? $"Subagent '{definition.Id}' ended with status '{result.Status}'.")
                with { Metadata = BuildUsageMetadata(result.Usage) };
        }

        var output = result.Output ?? string.Empty;
        if (!string.IsNullOrEmpty(result.SessionReference))
        {
            // Adapters surface an LLM-actionable reference to the persisted child run (absolute
            // path to the session file), so the calling agent can re-read the full run.
            output += $"\n\n[subagent session: {result.SessionReference}]";
        }

        return ToolResult.FromText(output) with { Metadata = BuildUsageMetadata(result.Usage) };
    }

    /// <summary>
    /// Telemetry-friendly projection of the child run's cost (consumed by
    /// ToolCallHandlerTelemetryWrapper like the mcp.* tags). Null when the run never reported
    /// usage — that absence stays absent instead of reading as a zero.
    /// </summary>
    private static IReadOnlyDictionary<string, object?>? BuildUsageMetadata(TokenUsage? usage) =>
        usage is { } value
            ? new Dictionary<string, object?>
            {
                ["subagent.inputTokens"] = value.InputTokens,
                ["subagent.outputTokens"] = value.OutputTokens,
                ["subagent.cacheHitTokens"] = value.CacheHitTokens
            }
            : null;

     private sealed class ParentToolProgressReporter(IToolProgressReporter parentProgress) : ISubagentProgressReporter
    {
        public ValueTask ReportAsync(SubagentProgressUpdate update, CancellationToken cancellationToken = default)
        {
            var progress = update.Kind == SubagentProgressKind.Output
                ? new ToolProgressUpdate
                {
                    Kind = ToolProgressKind.Output,
                    Text = update.Text,
                    Stream = update.Stream switch
                    {
                        SubagentOutputStream.Stderr => ToolOutputStream.Stderr,
                        _ => ToolOutputStream.Stdout
                    }
                }
                : new ToolProgressUpdate
                {
                    Kind = ToolProgressKind.Status,
                    Message = update.Message
                };
            return parentProgress.ReportAsync(progress, cancellationToken);
        }
    }
}
