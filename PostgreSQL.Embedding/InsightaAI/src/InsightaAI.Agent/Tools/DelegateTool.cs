using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Tools;

/// <summary>DelegateTool / 子代理委派链的跨层默认值常量（subagent-config-design.md）。宿主经配置注入，此处为兜底默认。</summary>
public static class DelegateToolDefaults
{
    /// <summary>单次 delegate 调用路数上限的硬护栏（配置不允许放开）。</summary>
    public const int MaxDelegations = 10;

    /// <summary>默认并发闸门（实弹验证：4 并发曾触发上游滚动限流）。</summary>
    public const int DefaultMaxConcurrency = 4;

    /// <summary>子代理 MaxToolRounds 缺省 fallback。</summary>
    public const int DefaultSubagentMaxToolRounds = 15;
}

/// <summary>One validated entry of a delegate call. Immutable once parsed.</summary>
public sealed record BatchDelegationItem
{
    /// <summary>
    /// Named subagent definition id; null when omitted — the host then spawns an ad-hoc
    /// worker cloned from the parent agent's own configuration (template + override, tier 1
    /// of dynamic-subagent-designs.md). A non-empty id that misses the catalog is a hard
    /// error, never a silent fallback to cloning.
    /// </summary>
    public string? AgentId { get; init; }
    public required string Task { get; init; }
    public bool NotifyParent { get; init; }
}

/// <summary>Outcome of one delegation inside a delegate call, kept independent on purpose.</summary>
public sealed record DelegationOutcome
{
    /// <summary>Display id echoed in aggregate labels; null for ad-hoc workers (labeled "adhoc").</summary>
    public string? AgentId { get; init; }
    public required bool Succeeded { get; init; }
    public required string Text { get; init; }

    /// <summary>子代理结构化明细（成功路的 ToolResult.Details 透传；#34 S1 桌面卡片数据源）。</summary>
    public SubagentToolResultDetails? Details { get; init; }

    /// <summary>子代理遥测用量键（ToolResult.Metadata 透传，聚合时求和）。</summary>
    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }

    /// <summary>
    /// The child's original ToolResult (success path only). A one-entry call returns this
    /// untouched so single-delegation text/artifact/retention semantics stay byte-identical
    /// to the legacy single delegate tool; multi-entry calls aggregate the extracted fields.
    /// </summary>
    public ToolResult? RawResult { get; init; }

    public static DelegationOutcome Success(string? agentId, ToolResult result) => new()
    {
        AgentId = agentId,
        Succeeded = !result.IsError,
        Text = FirstText(result),
        Details = result.Details as SubagentToolResultDetails,
        Metadata = result.Metadata,
        RawResult = result
    };

    public static DelegationOutcome Failure(string? agentId, string task, string error) => new()
    {
        AgentId = agentId,
        Succeeded = false,
        Text = error,
        Details = new SubagentToolResultDetails
        {
            Results =
            [
                new SubagentRunDetail
                {
                    Agent = agentId,
                    Task = task,
                    Status = SubagentRunStatus.Failed,
                    ExitCode = 1,
                    Error = error
                }
            ]
        }
    };

    private static string FirstText(ToolResult result) =>
        result.Content.OfType<TextBlock>().FirstOrDefault()?.Text ?? string.Empty;
}

/// <summary>
/// The single delegation tool (merged from the former delegate + delegate_batch pair, 2026-11-19):
/// dispatches 1..10 independent delegations through one host handler with a single parent tool
/// call. A single delegation is just a one-entry array — same gate, same ordered progress emitter,
/// same atomicity (own subagent session, static pre-authorization, artifact persistence).
/// Individual failures are reported per item without failing the remaining ones.
/// For a one-entry call the child's original ToolResult is returned untouched (no batch label
/// wrapping), preserving the legacy single-delegate result/artifact semantics byte-for-byte.
/// </summary>
public sealed class DelegateTool : ITool, IToolResultProjector
{
    private readonly int _maxDelegations;

    /// <summary>Configured per-call delegation upper bound (1..MaxDelegationsCap).</summary>
    public int MaxDelegations => _maxDelegations;

    /// <summary>Default concurrency gate (legacy 4), kept for backward-compatible construction.</summary>
    public const int DefaultMaxConcurrency = DelegateToolDefaults.DefaultMaxConcurrency;

    private readonly IAgentDelegationHandler _delegateHandler;
    private readonly SemaphoreSlim _gate;

    /// <summary>
    /// Creates the delegate tool backed by a host-supplied invocation handler.
    /// maxDelegations / maxConcurrency come from host configuration (subagent-config-design.md);
    /// defaults keep the legacy 10 / 4 behavior.
    /// </summary>
    public DelegateTool(
        IAgentDelegationHandler delegateHandler,
        int maxConcurrency = DelegateToolDefaults.DefaultMaxConcurrency,
        int maxDelegations = DelegateToolDefaults.MaxDelegations)
    {
        ArgumentNullException.ThrowIfNull(delegateHandler);
        if (maxConcurrency < 1) throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        if (maxDelegations is < 1 or > DelegateToolDefaults.MaxDelegations)
            throw new ArgumentOutOfRangeException(nameof(maxDelegations),
                $"Must be between 1 and {DelegateToolDefaults.MaxDelegations}, got {maxDelegations}.");
        if (maxConcurrency > maxDelegations)
            throw new ArgumentException(
                $"maxConcurrency ({maxConcurrency}) must not exceed maxDelegations ({maxDelegations}).");
        _delegateHandler = delegateHandler;
        _maxDelegations = maxDelegations;
        _gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public string Name => DelegationToolNames.Delegate;

    /// <summary>
    /// Each subagent's final response is a reusable work product. Both the single passthrough
    /// and the aggregate result keep PreferPersistence so full output survives context projection.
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
        Name = DelegationToolNames.Delegate,
        Description = "Delegate tasks to other agents. Pass a single entry for one delegation, " +
            "or multiple independent entries to run them in parallel with one call. " +
            "Use multiple entries only when the tasks do not depend on each other; otherwise make " +
            "separate sequential calls. Each entry is an atomic delegation with its own subagent " +
            $"session. Accepts 1 to {MaxDelegations} entries. Omit agent_id to spawn an ad-hoc " +
            "worker cloned from this agent's own configuration; a misspelled agent_id is an error, " +
            "not a silent clone.",
        Schema = JsonSerializer.Deserialize<JsonElement>($@"{{
            ""type"": ""object"",
            ""properties"": {{
                ""delegations"": {{
                    ""type"": ""array"",
                    ""description"": ""The delegations to run: one entry for a single task, multiple independent entries run in parallel"",
                    ""minItems"": 1,
                    ""maxItems"": {MaxDelegations},
                    ""items"": {{
                        ""type"": ""object"",
                        ""properties"": {{
                            ""agent_id"": {{
                                ""type"": ""string"",
                                ""description"": ""ID of a named subagent definition. Omit to spawn an ad-hoc worker cloned from this agent's own configuration (same model, tools and project instructions). Named definitions are usually leaner and better-fitted - prefer them when one matches the task.""
                            }},
                            ""task"": {{
                                ""type"": ""string"",
                                ""description"": ""The task description for the agent""
                            }},
                            ""notify_parent"": {{
                                ""type"": ""boolean"",
                                ""description"": ""Also queue a passive completion notification for this parent session. Defaults to false.""
                            }}
                        }},
                        ""required"": [""task""]
                    }}
                }}
            }},
            ""required"": [""delegations""]
        }}"),
    };

    public async Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
    {
        BatchProgressEmitter? emitter = null;
        try
        {
            var arguments = new ToolArgumentReader(Definition.Schema, args);
            var delegations = ReadDelegations(arguments);

            emitter = new BatchProgressEmitter(context.Progress, delegations);
            await emitter.EmitInitialAsync(context.CancellationToken);

            var outcomes = await Task.WhenAll(
                delegations.Select((item, slot) => InvokeGatedAsync(item, slot, context, emitter)));

            // 单条委托：透传子代理原始 ToolResult（无批式标签包装），与旧单条 delegate 的
            // 文本/artifact/IsError 语义字节级一致；异常失败路无原始结果，按旧语义 FromError。
            if (outcomes.Length == 1)
                return outcomes[0].RawResult ?? ToolResult.FromError(outcomes[0].Text);

            return Aggregate(outcomes);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // best-effort 终态快照：非终态槽标 aborted（token 已取消，emitter 内部用 None）
            if (emitter is not null)
                await emitter.MarkAbortedAsync();
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.FromError($"Delegation failed: {ex.Message}");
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

            if (string.IsNullOrWhiteSpace(task))
                throw new ArgumentException($"Parameter 'delegations[{index}].task' is required.");

            var notifyParent = false;
            if (element.TryGetProperty("notify_parent", out var notify))
            {
                if (notify.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new ArgumentException($"Parameter 'delegations[{index}].notify_parent' must be a boolean.");
                notifyParent = notify.GetBoolean();
            }

            items.Add(new BatchDelegationItem { AgentId = agentId, Task = task!, NotifyParent = notifyParent });
        }

        return items;
    }

    /// <summary>
    /// 并发闸门包装：超闸门的委托排队等待（queued 态可见），获取后标记 running。
    /// </summary>
    private async Task<DelegationOutcome> InvokeGatedAsync(
        BatchDelegationItem item, int slot, ToolExecutionContext context, BatchProgressEmitter emitter)
    {
        await _gate.WaitAsync(context.CancellationToken);
        try
        {
            await emitter.MarkRunningAsync(slot, context.CancellationToken);
            return await InvokeOneAsync(item, slot, context, emitter);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DelegationOutcome> InvokeOneAsync(
        BatchDelegationItem item, int slot, ToolExecutionContext context, BatchProgressEmitter emitter)
    {
        var childContext = context with
        {
            Progress = emitter.ForSlot(slot, item.AgentId)
        };

        try
        {
            var result = await _delegateHandler.DelegateAsync(new AgentDelegationRequest
            {
                AgentId = item.AgentId,
                Task = item.Task,
                NotifyParent = item.NotifyParent,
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
            await emitter.MarkFailedAsync(slot, ex.Message, CancellationToken.None);
            return DelegationOutcome.Failure(item.AgentId, item.Task, ex.Message);
        }
    }

    /// <summary>
    /// Aggregates outcomes in input order with per-agent labels. Partial failure keeps IsError
    /// false (the tool call itself succeeded; failed items are labeled and summarized) while a
    /// batch where every delegation failed is reported as an error.
    /// 同时聚合结构化明细（#34 S1）：每路 Details.Results 拼接为 runs 数组（桌面按条目渲染
    /// SubagentRunCard，条目自带 artifactsDir），遥测用量三项求和（失败路也计入）。
    /// </summary>
    private static ToolResult Aggregate(IReadOnlyList<DelegationOutcome> outcomes)
    {
        var sections = new List<string>(outcomes.Count);
        var failed = 0;
        for (var i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            if (!outcome.Succeeded)
                failed++;

            var status = outcome.Succeeded ? "completed" : "failed";
            var label = outcome.AgentId ?? "adhoc";
            sections.Add($"[{label}] {status}\n{outcome.Text}".TrimEnd());
        }

        var text = string.Join("\n\n", sections);
        if (failed > 0 && failed < outcomes.Count)
            text += $"\n\nNote: {failed} of {outcomes.Count} delegations failed.";

        var baseResult = failed == outcomes.Count
            ? ToolResult.FromError(text)
            : ToolResult.FromText(text);

        // —— 结构化明细合并（ToolResult.Details，桌面事件通道）——
        // Index = 1-based 槽位号（按请求顺序），消费端按位置匹配不做 agent 名模糊匹配。
        var runs = outcomes
            .Select((o, i) => (Outcome: o, Slot: i + 1))
            .Where(x => x.Outcome.Details is not null)
            .SelectMany(x => x.Outcome.Details!.Results.Select(r => r with { Index = x.Slot }))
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
    /// Batch full-snapshot emitter (#34 S1-P2, handoff §3.4): holds a request-ordered slot array,
    /// merges each route's single-slot snapshot into a full ordered snapshot on every state
    /// transition. Lock guarantees "state update + emit" atomicity and ordering across parallel
    /// routes. Pure-text updates pass through with an "[agent_id] " prefix (terminal attribution);
    /// structured snapshots carry no prefix (the agent field inside Details identifies the route).
    /// </summary>
    private sealed class BatchProgressEmitter(IToolProgressReporter inner, IReadOnlyList<BatchDelegationItem> items)
    {
        private readonly IToolProgressReporter _inner = inner;
        private readonly SubagentRunDetail[] _slots = items.Select((item, i) => new SubagentRunDetail
        {
            Agent = item.AgentId,
            Task = item.Task,
            Status = SubagentRunStatus.Queued,
            Index = i + 1
        }).ToArray();

        private readonly object _lock = new();

        /// <summary>Per-route wrapper: merges single-slot snapshots, prefixes pure text.</summary>
        public IToolProgressReporter ForSlot(int slot, string? agentId) => new SlotReporter(this, slot, agentId);

        /// <summary>建槽即发全量 queued 快照（闸门排队可见）。</summary>
        public ValueTask EmitInitialAsync(CancellationToken ct = default)
        {
            lock (_lock) { return EmitLocked(null, ct); }
        }

        /// <summary>闸门获取 → running（仅 queued 态迁移，不覆盖已回填的 session 事实）。</summary>
        public ValueTask MarkRunningAsync(int slot, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (_slots[slot].Status == SubagentRunStatus.Queued)
                    _slots[slot] = _slots[slot] with { Status = SubagentRunStatus.Running };
                return EmitLocked(null, ct);
            }
        }

        /// <summary>异常失败路终态（与 DelegationOutcome.Failure 的 end details 同形）。</summary>
        public ValueTask MarkFailedAsync(int slot, string error, CancellationToken ct = default)
        {
            lock (_lock)
            {
                _slots[slot] = _slots[slot] with
                {
                    Status = SubagentRunStatus.Failed,
                    ExitCode = 1,
                    Error = error
                };
                return EmitLocked(null, ct);
            }
        }

        /// <summary>取消路径 best-effort：所有非终态槽标 aborted（token 已取消，用 None 发射）。</summary>
        public ValueTask MarkAbortedAsync()
        {
            lock (_lock)
            {
                for (var i = 0; i < _slots.Length; i++)
                {
                    var status = _slots[i].Status;
                    if (status is SubagentRunStatus.Queued or SubagentRunStatus.Running)
                        _slots[i] = _slots[i] with { Status = SubagentRunStatus.Aborted };
                }
                return EmitLocked(null, CancellationToken.None);
            }
        }

        private ValueTask MergeSlot(int slot, SubagentRunDetail run, string? message, CancellationToken ct)
        {
            lock (_lock)
            {
                _slots[slot] = run with { Index = slot + 1 };
                return EmitLocked(message, ct);
            }
        }

        private ValueTask EmitLocked(string? message, CancellationToken ct)
        {
            var snapshot = new SubagentToolResultDetails { Results = _slots.ToArray() };
            return _inner.ReportAsync(new ToolProgressUpdate
            {
                Kind = ToolProgressKind.Status,
                Message = message,
                Details = snapshot
            }, ct);
        }

        private sealed class SlotReporter(BatchProgressEmitter emitter, int slot, string? agentId) : IToolProgressReporter
        {
            public ValueTask ReportAsync(ToolProgressUpdate update, CancellationToken cancellationToken = default)
            {
                if (update.Details is SubagentToolResultDetails { Results.Count: > 0 } single)
                {
                    // 单槽快照 → 合并为全量定序快照；Message 加前缀供终端归属（ad-hoc 槽无显示名，不加前缀）
                    var message = string.IsNullOrEmpty(update.Message) ? null
                        : string.IsNullOrEmpty(agentId) ? update.Message
                        : $"[{agentId}] {update.Message}";
                    return emitter.MergeSlot(slot, single.Results[0], message, cancellationToken);
                }

                // 纯文本：前缀透传（Output 行 / 无事实变化的 Status）；ad-hoc 槽无显示名，原样透传
                if (!string.IsNullOrEmpty(agentId))
                {
                    if (update.Kind == ToolProgressKind.Output && !string.IsNullOrEmpty(update.Text))
                        update = update with { Text = $"[{agentId}] {update.Text}" };
                    else if (update.Kind == ToolProgressKind.Status && !string.IsNullOrEmpty(update.Message))
                        update = update with { Message = $"[{agentId}] {update.Message}" };
                }

                return emitter._inner.ReportAsync(update, cancellationToken);
            }
        }
    }
}
