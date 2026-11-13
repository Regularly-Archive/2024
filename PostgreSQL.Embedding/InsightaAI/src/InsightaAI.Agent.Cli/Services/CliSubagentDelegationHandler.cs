using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Catalog;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Services;

/// <summary>CLI host bridge from DelegateTool to named local Subagent invocations.</summary>
public sealed class CliSubagentDelegationHandler : IAgentDelegationHandler
{
    private readonly ISubagentCatalog _catalog;
    private readonly SubagentDispatcher _dispatcher;
    private readonly string _userId;
    private readonly ISubagentHostTemplate _hostTemplate;

    public CliSubagentDelegationHandler(
        ISubagentCatalog catalog,
        SubagentDispatcher dispatcher,
        string userId,
        ISubagentHostTemplate hostTemplate)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(hostTemplate);
        _catalog = catalog;
        _dispatcher = dispatcher;
        _userId = userId;
        _hostTemplate = hostTemplate;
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
                ParentInvocationId = request.ParentContext.ToolCallId,
                // per-assembly 模板经请求传递（adapter 单例化，基座设计 §3.0）：adapter 不再持实例态
                HostTemplate = _hostTemplate
            },
            Progress = new ParentToolProgressReporter(request.ParentContext.Progress)
        }, cancellationToken);

        if (result.Status != SubagentInvocationStatus.Completed)
        {
            // Failed delegations burn real tokens too; keep their cost visible to telemetry.
            return ToolResult.FromError(result.Error ?? $"Subagent '{definition.Id}' ended with status '{result.Status}'.")
                with { Metadata = BuildUsageMetadata(result.Usage), Details = BuildDetails(request, result, definition) };
        }

        var output = result.Output ?? string.Empty;
        if (!string.IsNullOrEmpty(result.SessionReference))
        {
            // Adapters surface an LLM-actionable reference to the persisted child run (absolute
            // path to the session file), so the calling agent can re-read the full run.
            output += $"\n\n[subagent session: {result.SessionReference}]";
        }

        return ToolResult.FromText(output) with
        {
            Metadata = BuildUsageMetadata(result.Usage),
            Details = BuildDetails(request, result, definition)
        };
    }

    /// <summary>
    /// 子代理运行明细（ToolResult.Details，桌面 SubagentRunCard 数据源）。形状契约见
    /// SubagentToolResultDetails；失败路 exitCode=1 + error 文本进卡片，免点开子会话。
    /// </summary>
    private static SubagentToolResultDetails BuildDetails(AgentDelegationRequest request, SubagentInvocationResult result, SubagentDefinition subagentDefinition)
    {
        var succeeded = result.Status == SubagentInvocationStatus.Completed;
        return new SubagentToolResultDetails
        {
            Results =
            [
                new SubagentRunDetail
                {
                    Agent = subagentDefinition.Id,
                    Task = request.Task,
                    Model = result.Model,
                    Usage = result.Usage,
                    ExitCode = succeeded ? 0 : 1,
                    Error = succeeded ? null : result.Error,
                    SessionFile = result.SessionReference,
                    ChildSessionId = result.SessionId,
                    ArtifactsDir = result.ArtifactsDir,
                    SubagentType = subagentDefinition.AdapterKey == InsightaSubagentDefinition.Adapter
                        ? SubagentType.Internal
                        : SubagentType.External

                }
            ],
            ArtifactsDir = succeeded ? result.ArtifactsDir : null
        };
    }

    /// <summary>
    /// Telemetry-friendly projection of the child run's cost (consumed by
    /// ToolCallHandlerTelemetryWrapper like the mcp.* tags). Null when the run never reported
    /// usage — that absence stays absent instead of reading as a zero.
    /// delegate_batch 聚合时按 SubagentMetadataKeys 求和，键名经此类常量跨层引用。
    /// </summary>
    private static IReadOnlyDictionary<string, object?>? BuildUsageMetadata(TokenUsage? usage) =>
        usage is { } value
            ? new Dictionary<string, object?>
            {
                [SubagentMetadataKeys.InputTokens] = value.InputTokens,
                [SubagentMetadataKeys.OutputTokens] = value.OutputTokens,
                [SubagentMetadataKeys.CacheHitTokens] = value.CacheHitTokens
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
