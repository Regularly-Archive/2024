using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Tools;

/// <summary>One validated entry of a batch delegation request.</summary>
public sealed record BatchDelegationItem
{
    public required string AgentId { get; init; }
    public required string Task { get; init; }
}

/// <summary>Outcome of a single delegation inside a batch, kept independent on purpose.</summary>
public sealed record DelegationOutcome
{
    public required string AgentId { get; init; }
    public required bool Succeeded { get; init; }
    public required string Text { get; init; }

    /// <summary>子代理结构化明细（成功路的 ToolResult.Details 透传；#34 S1 桌面卡片数据源）。</summary>
    public SubagentToolResultDetails? Details { get; init; }

    /// <summary>子代理遥测用量键（ToolResult.Metadata 透传，聚合时求和）。</summary>
    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }

    public static DelegationOutcome Success(string agentId, ToolResult result) => new()
    {
        AgentId = agentId,
        Succeeded = !result.IsError,
        Text = FirstText(result),
        Details = result.Details as SubagentToolResultDetails,
        Metadata = result.Metadata
    };

    public static DelegationOutcome Failure(string agentId, string error) => new()
    {
        AgentId = agentId,
        Succeeded = false,
        Text = error
    };

    private static string FirstText(ToolResult result) =>
        result.Content.OfType<TextBlock>().FirstOrDefault()?.Text ?? string.Empty;
}

/// <summary>
/// Batch delegation tool (experimental): dispatches several independent delegations in parallel
/// through the same host handler as <see cref="DelegateTool"/>, with a single parent tool call.
/// Each delegation stays atomic (own subagent session, static pre-authorization, artifact
/// persistence); individual failures are reported per item without failing the remaining ones.
/// </summary>
public sealed class BatchDelegateTool : ITool, IToolResultProjector
{
    /// <summary>
    /// Upper bound for one batch: keeps parallel child sessions and the aggregated preview bounded.
    /// The lower bound is intentionally 1 — a mistaken single-item batch is valid and harmless.
    /// </summary>
    public const int MaxDelegations = 10;

    /// <summary>
    /// 并发闸门：同时运行的子委托上限（默认 4）。批内上限 MaxDelegations=10 约束的是请求体大小，
    /// 不是资源占用——10 路同时起子会话/子进程（pi 外部子代理是 10 个 Node 进程）会压垮
    /// 文件描述符与下游 API 限流；实弹记录中上游滚动窗口在 4 并发曾挂 3，故闸门取 4。
    /// </summary>
    public const int DefaultMaxConcurrency = 4;

    private readonly IAgentDelegationHandler _delegateHandler;
    private readonly SemaphoreSlim _gate;

    /// <summary>Creates a BatchDelegateTool backed by the same host handler as DelegateTool.</summary>
    public BatchDelegateTool(IAgentDelegationHandler delegateHandler, int maxConcurrency = DefaultMaxConcurrency)
    {
        ArgumentNullException.ThrowIfNull(delegateHandler);
        if (maxConcurrency < 1) throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        _delegateHandler = delegateHandler;
        _gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public string Name => DelegationToolNames.Batch;

    /// <summary>
    /// Like DelegateTool, each subagent's final response is a reusable work product. The aggregate
    /// result keeps PreferPersistence so the full batch output survives context projection.
    /// </summary>
    public ToolResultRetentionPolicy RetentionPolicy { get; } = new()
    {
        HasSideEffects = true,
        PreferPersistence = true,
        MinimumLevel = ToolResultRetentionLevel.Placeholder
    };

    /// <summary>桌面子代理卡片正文取自事件预览——声明 4000 字符带宽（#34 S1-1）。</summary>
    public int? EventPreviewLength => 4000;

    public ToolDefinition Definition => new()
    {
        Name = DelegationToolNames.Batch,
        Description = "Delegate multiple independent tasks to agents in parallel with one call. " +
            $"Use this only when the tasks do not depend on each other; otherwise use {DelegationToolNames.Delegate}. " +
            $"Each entry is an atomic delegation with its own subagent session. Accepts 1 to {MaxDelegations} entries.",
        Schema = JsonSerializer.Deserialize<JsonElement>(@"{
            ""type"": ""object"",
            ""properties"": {
                ""delegations"": {
                    ""type"": ""array"",
                    ""description"": ""The delegations to run in parallel"",
                    ""items"": {
                        ""type"": ""object"",
                        ""properties"": {
                            ""agent_id"": {
                                ""type"": ""string"",
                                ""description"": ""The ID of the agent to delegate to""
                            },
                            ""task"": {
                                ""type"": ""string"",
                                ""description"": ""The task description for the agent""
                            }
                        },
                        ""required"": [""agent_id"", ""task""]
                    }
                }
            },
            ""required"": [""delegations""]
        }")
    };

    public async Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
    {
        try
        {
            var arguments = new ToolArgumentReader(Definition.Schema, args);
            var delegations = ReadDelegations(arguments);

            var outcomes = await Task.WhenAll(delegations.Select(item => InvokeGatedAsync(item, context)));

            return Aggregate(delegations.Select(d => d.AgentId), outcomes);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.FromError($"Batch delegation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses and validates the delegations array. Validation is all-or-nothing: an invalid batch
    /// is rejected before any child session is created.
    /// </summary>
    private IReadOnlyList<BatchDelegationItem> ReadDelegations(ToolArgumentReader arguments)
    {
        var array = arguments.GetArray("delegations");
        if (array.Length == 0)
            throw new ArgumentException("Parameter 'delegations' must contain at least one entry.");
        if (array.Length > MaxDelegations)
            throw new ArgumentException(
                $"Parameter 'delegations' must contain at most {MaxDelegations} entries, got {array.Length}.");

        var items = new List<BatchDelegationItem>(array.Length);
        foreach (var (element, index) in array.Select((element, index) => (element, index)))
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"Parameter 'delegations[{index}]' must be an object with 'agent_id' and 'task'.");

            var agentId = element.TryGetProperty("agent_id", out var idProperty) && idProperty.ValueKind == JsonValueKind.String
                ? idProperty.GetString()?.Trim()
                : null;
            var task = element.TryGetProperty("task", out var taskProperty) && taskProperty.ValueKind == JsonValueKind.String
                ? taskProperty.GetString()?.Trim()
                : null;

            if (string.IsNullOrWhiteSpace(agentId))
                throw new ArgumentException($"Parameter 'delegations[{index}].agent_id' is required.");
            if (string.IsNullOrWhiteSpace(task))
                throw new ArgumentException($"Parameter 'delegations[{index}].task' is required.");

            items.Add(new BatchDelegationItem { AgentId = agentId, Task = task });
        }

        return items;
    }

    /// <summary>
    /// 并发闸门包装：超闸门的委托排队等待，失败隔离语义不变。
    /// </summary>
    private async Task<DelegationOutcome> InvokeGatedAsync(BatchDelegationItem item, ToolExecutionContext context)
    {
        await _gate.WaitAsync(context.CancellationToken);
        try
        {
            return await InvokeOneAsync(item, context);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DelegationOutcome> InvokeOneAsync(BatchDelegationItem item, ToolExecutionContext context)
    {
        var childContext = context with
        {
            Progress = new PrefixedProgressReporter(item.AgentId, context.Progress)
        };

        try
        {
            var result = await _delegateHandler.DelegateAsync(new AgentDelegationRequest
            {
                AgentId = item.AgentId,
                Task = item.Task,
                ParentContext = childContext
            }, context.CancellationToken);

            return DelegationOutcome.Success(item.AgentId, result);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return DelegationOutcome.Failure(item.AgentId, ex.Message);
        }
    }

    /// <summary>
    /// Aggregates outcomes in input order with per-agent labels. Partial failure keeps IsError
    /// false (the tool call itself succeeded; failed items are labeled and summarized) while a
    /// batch where every delegation failed is reported as an error.
    /// 同时聚合结构化明细（#34 S1）：每路 Details.Results 拼接为 runs 数组（桌面按条目渲染
    /// SubagentRunCard，条目自带 artifactsDir），遥测用量三项求和（失败路也计入）。
    /// </summary>
    private static ToolResult Aggregate(IEnumerable<string> agentIds, IReadOnlyList<DelegationOutcome> outcomes)
    {
        var sections = new List<string>(outcomes.Count);
        var failed = 0;
        for (var i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            if (!outcome.Succeeded)
                failed++;

            var status = outcome.Succeeded ? "completed" : "failed";
            sections.Add($"[{outcome.AgentId}] {status}\n{outcome.Text}".TrimEnd());
        }

        var text = string.Join("\n\n", sections);
        if (failed > 0 && failed < outcomes.Count)
            text += $"\n\nNote: {failed} of {outcomes.Count} delegations failed.";

        var baseResult = failed == outcomes.Count
            ? ToolResult.FromError(text)
            : ToolResult.FromText(text);

        // —— 结构化明细合并（ToolResult.Details，桌面事件通道）——
        var runs = outcomes
            .Select(o => o.Details)
            .Where(d => d is not null)
            .SelectMany(d => d!.Results)
            .ToList();
        var details = runs.Count > 0
            ? new SubagentToolResultDetails { Results = runs }
            : null;

        // —— 遥测用量求和（ToolResult.Metadata，OTEL 通道）——
        int sumInput = 0, sumOutput = 0, sumCache = 0;
        var hasUsage = false;
        foreach (var outcome in outcomes)
        {
            if (outcome.Metadata is null)
                continue;
            if (outcome.Metadata.TryGetValue(SubagentMetadataKeys.InputTokens, out var inValue) && inValue is int inCount)
            {
                sumInput += inCount;
                hasUsage = true;
            }
            if (outcome.Metadata.TryGetValue(SubagentMetadataKeys.OutputTokens, out var outValue) && outValue is int outCount)
                sumOutput += outCount;
            if (outcome.Metadata.TryGetValue(SubagentMetadataKeys.CacheHitTokens, out var cacheValue) && cacheValue is int cacheCount)
                sumCache += cacheCount;
        }

        var metadata = new Dictionary<string, object?>();
        if (hasUsage)
        {
            metadata[SubagentMetadataKeys.InputTokens] = sumInput;
            metadata[SubagentMetadataKeys.OutputTokens] = sumOutput;
            metadata[SubagentMetadataKeys.CacheHitTokens] = sumCache;
        }

        return (details is not null, metadata.Count > 0) switch
        {
            (true, true) => baseResult with { Details = details, Metadata = metadata },
            (true, false) => baseResult with { Details = details },
            (false, true) => baseResult with { Metadata = metadata },
            _ => baseResult
        };
    }

    public ToolResultProjection CreatePreview(ToolResult result, ToolResultProjectionContext context) =>
        DefaultToolResultProjector.Instance.CreatePreview(result, context);

    public ToolResultProjection CreatePlaceholder(ToolResultProjectionContext context) =>
        DefaultToolResultProjector.Instance.CreatePlaceholder(context);

    /// <summary>
    /// Wraps the parent progress reporter so parallel subagent updates remain attributable:
    /// output lines and status messages carry an "[agent_id] " prefix.
    /// </summary>
    private sealed class PrefixedProgressReporter(string agentId, IToolProgressReporter inner) : IToolProgressReporter
    {
        public ValueTask ReportAsync(ToolProgressUpdate update, CancellationToken cancellationToken = default)
        {
            if (update.Kind == ToolProgressKind.Output && !string.IsNullOrEmpty(update.Text))
                update = update with { Text = $"[{agentId}] {update.Text}" };
            else if (update.Kind == ToolProgressKind.Status && !string.IsNullOrEmpty(update.Message))
                update = update with { Message = $"[{agentId}] {update.Message}" };

            return inner.ReportAsync(update, cancellationToken);
        }
    }
}
