using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Catalog;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Cli.Services.Inbox;

namespace InsightaAI.Agent.Cli.Services.Subagents;

/// <summary>CLI host bridge from DelegateTool to named local Subagent invocations.</summary>
public sealed class CliSubagentDelegationHandler : IAgentDelegationHandler
{
    private readonly ISubagentCatalog _catalog;
    private readonly SubagentDispatcher _dispatcher;
    private readonly string _userId;
    private readonly ISubagentHostTemplate _hostTemplate;
    private readonly HandoffInbox? _inbox;

    public CliSubagentDelegationHandler(
        ISubagentCatalog catalog,
        SubagentDispatcher dispatcher,
        string userId,
        ISubagentHostTemplate hostTemplate,
        HandoffInbox? inbox = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(hostTemplate);
        _catalog = catalog;
        _dispatcher = dispatcher;
        _userId = userId;
        _hostTemplate = hostTemplate;
        _inbox = inbox;
    }

    public async Task<ToolResult> DelegateAsync(AgentDelegationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? displayAgent = request.AgentId;
        SubagentDefinition definition;

        if (string.IsNullOrWhiteSpace(request.AgentId))
        {
            // 缺省克隆（dynamic-subagent-designs.md 档 1 最简形态）：主代理模板 + 全池工具的
            // 临时定义，不写 catalog。显示名置空 → desktop 卡片回落 Worker N 占位；
            // 内部 id（adhoc-*）保留给 session 布局与 passthrough 审批 source 标记。
            definition = BuildAdHocDefinition();
            displayAgent = null;
        }
        else
        {
            var found = await _catalog.FindAsync(request.AgentId, cancellationToken);
            if (found is null)
            {
                // not-found 是硬错误（绝不静默 fallback 到克隆）：列出可用 id 供模型自纠。
                // 仍是终态：补 failed 明细 + progress 快照，桌面卡片不缺槽。
                var available = await CollectAvailableIdsAsync(cancellationToken);
                var error = $"Subagent '{request.AgentId}' was not found in the local catalog." +
                    (available.Count > 0 ? $" Available: {string.Join(", ", available)}." : string.Empty);
                return await FailedDetailAsync(request, error, request.AgentId, cancellationToken);
            }
            definition = found;
        }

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
            Progress = new ParentToolProgressReporter(
                request.ParentContext.Progress,
                displayAgent,
                request.Task,
                definition.AdapterKey == InsightaSubagentDefinition.Adapter
                    ? SubagentType.Internal
                    : SubagentType.External)
        }, cancellationToken);

        var notification = request.NotifyParent
            ? await PublishNotificationAsync(request, result, invocationId, definition.AdapterKey, cancellationToken)
            : null;

        if (result.Status != SubagentInvocationStatus.Completed)
        {
            // Failed delegations burn real tokens too; keep their cost visible to telemetry.
            return ToolResult.FromError((result.Error ?? $"Subagent '{definition.Id}' ended with status '{result.Status}'.") + notification)
                with
            { Metadata = BuildUsageMetadata(result.Usage), Details = BuildDetails(request, result, definition, displayAgent) };
        }

        var output = result.Output ?? string.Empty;
        if (!string.IsNullOrEmpty(result.SessionReference))
        {
            // Adapters surface an LLM-actionable reference to the persisted child run (absolute
            // path to the session file), so the calling agent can re-read the full run.
            output += $"\n\n[subagent session: {result.SessionReference}]";
        }
        output += notification;

        return ToolResult.FromText(output) with
        {
            Metadata = BuildUsageMetadata(result.Usage),
            Details = BuildDetails(request, result, definition, displayAgent)
        };
    }

    private async Task<string> PublishNotificationAsync(AgentDelegationRequest request, SubagentInvocationResult result,
        string invocationId, string adapterKey, CancellationToken cancellationToken)
    {
        var parentId = request.ParentContext.SessionId;
        if (_inbox == null || !InboxEnvelope.IsKernelId(parentId))
            return "\n\n[Parent Inbox notification unavailable.]";

        try
        {
            var senderId = invocationId;
            if (adapterKey == InsightaSubagentDefinition.Adapter && InboxEnvelope.IsKernelId(result.SessionId))
                senderId = result.SessionId!;
            else if (Guid.TryParse(result.SessionId, out var externalId))
                senderId = externalId.ToString("D");

            var id = await _inbox.NotifyParentAsync(parentId!, senderId, invocationId,
                adapterKey, result.Status.ToString().ToLowerInvariant(), cancellationToken);
            return $"\n\n[Parent Inbox notification queued: {id}]";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return $"\n\n[Parent Inbox notification could not be queued: {error.Message}]";
        }
    }

    /// <summary>not-found / 失败明细 + progress 快照共用出口（终态 failed，桌面卡片不缺槽）。</summary>
    private async Task<ToolResult> FailedDetailAsync(
        AgentDelegationRequest request, string error, string? displayAgent, CancellationToken cancellationToken)
    {
        var details = new SubagentToolResultDetails
        {
            Results =
            [
                new SubagentRunDetail
                {
                    Agent = displayAgent,
                    Task = request.Task,
                    Status = SubagentRunStatus.Failed,
                    ExitCode = 1,
                    Error = error
                }
            ]
        };
        await request.ParentContext.Progress.ReportAsync(new ToolProgressUpdate
        {
            Kind = ToolProgressKind.Status,
            Message = error,
            Details = details
        }, cancellationToken);
        return ToolResult.FromError(error) with { Details = details };
    }

    /// <summary>
    /// Ad-hoc worker：主代理模板的克隆（dynamic-subagent-designs.md 档 1）。Model null →
    /// ResolveModel 跟随 primary；IncludeProjectInstructions 默认 true（带 AGENTS.md）；
    /// Capabilities null → 全组按 host 池过滤。ToolNames 必须显式全池——正向投影对
    /// null 防御成空白名单。MaxToolRounds 省略走子代理默认 15。临时定义不落 catalog。
    /// </summary>
    private InsightaSubagentDefinition BuildAdHocDefinition()
    {
        // 缺省克隆是 CLI 宿主特性：非 CLI 模板（如测试 marker）显式报错，不静默降级。
        var template = (_hostTemplate as CliHostTemplate)?.Template
            ?? throw new InvalidOperationException("Ad-hoc cloning requires a CLI host template.");
        var id = $"adhoc-{Guid.NewGuid().ToString("N")[..8]}";
        return new InsightaSubagentDefinition
        {
            Id = id,
            Name = id,
            ToolNames = [.. template.ToolRegistry.GetRegisteredToolNames()],
        };
    }

    private async Task<List<string>> CollectAvailableIdsAsync(CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        await foreach (var definition in _catalog.ListAsync(cancellationToken))
            ids.Add(definition.Id);
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    /// <summary>
    /// 子代理运行明细（ToolResult.Details，桌面 SubagentRunCard 数据源）。形状契约见
    /// SubagentToolResultDetails；Status 显式携带（done/failed/aborted），桌面不再靠 exitCode 猜。
    /// </summary>
    private static SubagentToolResultDetails BuildDetails(AgentDelegationRequest request, SubagentInvocationResult result, SubagentDefinition subagentDefinition, string? displayAgent)
    {
        var succeeded = result.Status == SubagentInvocationStatus.Completed;
        var status = result.Status switch
        {
            SubagentInvocationStatus.Completed => SubagentRunStatus.Done,
            SubagentInvocationStatus.Cancelled => SubagentRunStatus.Aborted,
            _ => SubagentRunStatus.Failed
        };
        return new SubagentToolResultDetails
        {
            Results =
            [
                new SubagentRunDetail
                {
                    Agent = displayAgent,
                    Task = request.Task,
                    Status = status,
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

    private sealed class ParentToolProgressReporter(
        IToolProgressReporter parentProgress,
        string? agentId,
        string task,
        SubagentType subagentType) : ISubagentProgressReporter
    {
        private string? _sessionFile;
        private string? _childSessionId;
        private string _status = SubagentRunStatus.Running;

        public ValueTask ReportAsync(SubagentProgressUpdate update, CancellationToken cancellationToken = default)
        {
            // Output 流：纯文本透传（终端渲染），不携带 Details
            if (update.Kind == SubagentProgressKind.Output)
            {
                return parentProgress.ReportAsync(new ToolProgressUpdate
                {
                    Kind = ToolProgressKind.Output,
                    Text = update.Text,
                    Stream = update.Stream switch
                    {
                        SubagentOutputStream.Stderr => ToolOutputStream.Stderr,
                        _ => ToolOutputStream.Stdout
                    }
                }, cancellationToken);
            }

            // Started / Status：吸收结构化事实，仅在事实变化时发射快照（状态迁移不节流，
            // 无变化的 round/tool 中间 Status 纯文本透传，避免快照洪泛）
            var factsChanged = update.Kind == SubagentProgressKind.Started;
            if (update.SessionFile is not null && update.SessionFile != _sessionFile)
            { _sessionFile = update.SessionFile; factsChanged = true; }
            if (update.ChildSessionId is not null && update.ChildSessionId != _childSessionId)
            { _childSessionId = update.ChildSessionId; factsChanged = true; }
            if (update.Status is not null && update.Status != _status)
            { _status = update.Status; factsChanged = true; }

            if (!factsChanged)
            {
                return parentProgress.ReportAsync(new ToolProgressUpdate
                {
                    Kind = ToolProgressKind.Status,
                    Message = update.Message
                }, cancellationToken);
            }

            var snapshot = new SubagentToolResultDetails
            {
                Results =
                [
                    new SubagentRunDetail
                    {
                        Agent = agentId,
                        Task = task,
                        Status = _status,
                        SessionFile = _sessionFile,
                        ChildSessionId = _childSessionId,
                        SubagentType = subagentType
                    }
                ]
            };

            return parentProgress.ReportAsync(new ToolProgressUpdate
            {
                Kind = ToolProgressKind.Status,
                Message = update.Message,
                Details = snapshot
            }, cancellationToken);
        }
    }
}
