using System.Diagnostics;
using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Catalog;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agents.Subagents.Tests.Tools;

public sealed class DelegateToolBatchTests
{
    [Fact]
    public async Task ExecuteAsync_MultipleDelegations_RunsInParallelAndAggregatesInOrder()
    {
        var (adapter, registry) = CreateFixture("alpha", "beta", "gamma");
        adapter.ReportProgress = false;

        var result = await ExecuteAsync(registry, """
            { "delegations": [
                { "agent_id": "alpha", "task": "Research A" },
                { "agent_id": "beta",  "task": "Research B" },
                { "agent_id": "gamma", "task": "Review C" }
            ] }
            """);

        Assert.False(result.IsError);
        Assert.Equal(3, adapter.PeakConcurrency);
        Assert.Equal(3, adapter.InvocationCount);

        var text = Assert.IsType<TextBlock>(result.Content.Single()).Text;
        var alphaAt = text.IndexOf("[alpha] completed", StringComparison.Ordinal);
        var betaAt = text.IndexOf("[beta] completed", StringComparison.Ordinal);
        var gammaAt = text.IndexOf("[gamma] completed", StringComparison.Ordinal);
        Assert.True(alphaAt >= 0 && betaAt > alphaAt && gammaAt > betaAt,
            $"Aggregate output must list delegations in input order. Actual:\n{text}");
    }

    [Fact]
    public async Task ExecuteAsync_SingleDelegation_ReturnsChildResultWithoutBatchLabels()
    {
        var (adapter, registry) = CreateFixture("alpha");

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "alpha", "task": "T" } ] }""");

        Assert.False(result.IsError);
        Assert.Equal(1, adapter.InvocationCount);
        // 单条透传契约（2026-11-19 合并）：子代理原始结果，无批式标签包装。
        var text = Assert.IsType<TextBlock>(result.Content.Single()).Text;
        Assert.Contains("alpha output", text);
        Assert.DoesNotContain("[alpha] completed", text);
    }

    [Fact]
    public async Task ExecuteAsync_ExceedsMaxDelegations_ReturnsErrorWithoutInvoking()
    {
        var ids = Enumerable.Range(0, DelegateToolDefaults.MaxDelegations + 1).Select(i => $"agent{i}");
        var (_, registry) = CreateFixture(ids.ToArray());
        var delegations = string.Join(",", ids.Select(i => $$"""{ "agent_id": "{{i}}", "task": "T" }"""));

        var result = await ExecuteAsync(registry, $$"""{ "delegations": [ {{delegations}} ] }""");

        Assert.True(result.IsError);
        Assert.Contains($"at most {DelegateToolDefaults.MaxDelegations}", Assert.IsType<TextBlock>(result.Content.Single()).Text);
    }

    [Fact]
    public async Task ExecuteAsync_MissingTaskField_ReturnsError()
    {
        var (_, registry) = CreateFixture("alpha");

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "alpha" } ] }""");

        Assert.True(result.IsError);
        Assert.Contains("delegations[0].task", Assert.IsType<TextBlock>(result.Content.Single()).Text);
    }

    [Fact]
    public async Task ExecuteAsync_PartialFailure_LabelsFailedItemAndKeepsSucceeded()
    {
        var (adapter, registry) = CreateFixture("alpha", "bad", "gamma");
        adapter.FailIds.Add("bad");

        var result = await ExecuteAsync(registry, """
            { "delegations": [
                { "agent_id": "alpha", "task": "T1" },
                { "agent_id": "bad",   "task": "T2" },
                { "agent_id": "gamma", "task": "T3" }
            ] }
            """);

        // The tool call itself succeeded; failed items are labeled instead of failing the batch.
        Assert.False(result.IsError);
        var text = Assert.IsType<TextBlock>(result.Content.Single()).Text;
        Assert.Contains("[bad] failed", text);
        Assert.Contains("boom", text);
        Assert.Contains("[alpha] completed", text);
        Assert.Contains("[gamma] completed", text);
        Assert.Contains("Note: 1 of 3 delegations failed.", text);
    }

    [Fact]
    public async Task ExecuteAsync_AllDelegationsFailed_ReturnsError()
    {
        var (adapter, registry) = CreateFixture("alpha", "beta");
        adapter.FailIds.AddRange(["alpha", "beta"]);

        var result = await ExecuteAsync(registry, """
            { "delegations": [
                { "agent_id": "alpha", "task": "T1" },
                { "agent_id": "beta",  "task": "T2" }
            ] }
            """);

        Assert.True(result.IsError);
        Assert.Contains("[alpha] failed", Assert.IsType<TextBlock>(result.Content.Single()).Text);
    }

    [Fact]
    public async Task ExecuteAsync_PrefixesSubagentProgressWithAgentId()
    {
        var (adapter, registry) = CreateFixture("alpha", "beta");
        adapter.ReportProgress = true;
        var progress = new RecordingProgress();

        await ExecuteAsync(registry, """
            { "delegations": [
                { "agent_id": "alpha", "task": "T1" },
                { "agent_id": "beta",  "task": "T2" }
            ] }
            """, progress);

        var texts = progress.Updates
            .Where(update => update.Kind == ToolProgressKind.Output)
            .Select(update => update.Text)
            .ToList();
        Assert.Equal(2, texts.Count);
        Assert.Contains(texts, text => text == "[alpha] alpha working");
        Assert.Contains(texts, text => text == "[beta] beta working");
    }

    [Fact]
    public void DelegationToolNames_CoverRegisteredToolNames()
    {
        // Depth-1 exclusion lists are built from DelegationToolNames.All; this guards against a
        // delegation-family tool drifting away from the constant (the escape tests cannot catch).
        var handler = new CliSubagentDelegationHandler(
            new FixedCatalog(), new SubagentDispatcher([new BatchRecordingAdapter()]), "host-user", new BareHostTemplate());
        var names = new[] { new DelegateTool(handler).Name };

        Assert.Equal(DelegationToolNames.All, names);
        Assert.Single(DelegationToolNames.All.Distinct());
    }

    // ─── ad-hoc 缺省克隆（2026-11-19）：agent_id 省略 = 工具层传 null，宿主决定克隆语义 ───

    [Fact]
    public async Task ExecuteAsync_OmittedAgentId_HandlerReceivesNullAgentId()
    {
        var handler = new RecordingAgentIdHandler();
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(handler));

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "task": "T" } ] }""");

        Assert.False(result.IsError);
        var request = Assert.Single(handler.Requests);
        Assert.Null(request.AgentId);
        Assert.Equal("T", request.Task);
    }

    [Fact]
    public async Task ExecuteAsync_OmittedAgentId_ProgressTextWithoutPrefix()
    {
        var handler = new RecordingAgentIdHandler(reportOutput: true);
        var progress = new RecordingProgress();
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(handler));

        await ExecuteAsync(registry, """{ "delegations": [ { "task": "T" } ] }""", progress);

        var texts = progress.Updates
            .Where(update => update.Kind == ToolProgressKind.Output)
            .Select(update => update.Text)
            .ToList();
        // ad-hoc 槽无显示名：SlotReporter 不加 [agentId] 前缀（desktop 侧回落 Worker N）
        Assert.Contains("working", texts);
        Assert.DoesNotContain(texts, text => text is not null && text.StartsWith('['));
    }

    [Fact]
    public async Task ExecuteAsync_UnknownId_ListsAvailableIds()
    {
        var (_, registry) = CreateFixture("alpha", "beta");

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "nope", "task": "T" } ] }""");

        // miss 是硬错误，绝不静默 fallback 到克隆；错误列可用 id 供模型自纠。
        Assert.True(result.IsError);
        var text = Assert.IsType<TextBlock>(result.Content.Single()).Text;
        Assert.Contains("was not found", text);
        Assert.Contains("Available: alpha, beta", text);
    }

    [Fact]
    public async Task ExecuteAsync_OmittedAgentId_NonCliTemplate_ReportsCleanError()
    {
        var (_, registry) = CreateFixture("alpha");

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "task": "T" } ] }""");

        Assert.True(result.IsError);
        Assert.Contains("Ad-hoc cloning requires a CLI host template", Assert.IsType<TextBlock>(result.Content.Single()).Text);
    }

    [Fact]
    public async Task ExecuteAsync_GateLimitsConcurrencyToConfiguredCeiling()
    {
        // 闸门约束的是资源占用，不是请求体大小：10 路同时起子会话/子进程会压垮
        // 文件描述符与下游 API 限流。这里把闸门压到 2，用 5 路批验证峰值不越界，
        // 同时保证全部 5 路最终都执行完（闸门只排队，不丢弃）。
        var ids = Enumerable.Range(0, 5).Select(i => $"agent{i}").ToArray();
        var definitions = ids.Select(id => new InsightaSubagentDefinition { Id = id, Name = id }).ToArray();
        var adapter = new GateRecordingAdapter();
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(
            new CliSubagentDelegationHandler(new FixedCatalog(definitions), new SubagentDispatcher([adapter]), "host-user", new BareHostTemplate()),
            maxConcurrency: 2));

        var delegations = string.Join(",", ids.Select(id => $$"""{ "agent_id": "{{id}}", "task": "T" }"""));
        var result = await ExecuteAsync(registry, $$"""{ "delegations": [ {{delegations}} ] }""");

        Assert.False(result.IsError);
        Assert.Equal(5, adapter.InvocationCount);
        Assert.True(adapter.PeakConcurrency <= 2,
            $"Gate must cap concurrency at 2, observed peak {adapter.PeakConcurrency}.");
    }

    [Fact]
    public void Constructor_RejectsNonPositiveConcurrency()
    {
        var handler = new CliSubagentDelegationHandler(
            new FixedCatalog(), new SubagentDispatcher([]), "host-user", new BareHostTemplate());

        Assert.Throws<ArgumentOutOfRangeException>(() => new DelegateTool(handler, maxConcurrency: 0));
    }

    private static (BatchRecordingAdapter Adapter, ToolRegistry Registry) CreateFixture(params string[] agentIds)
    {
        var definitions = agentIds
            .Select(id => new InsightaSubagentDefinition { Id = id, Name = id })
            .ToArray();
        var adapter = new BatchRecordingAdapter { ExpectedCount = agentIds.Length };
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(definitions), new SubagentDispatcher([adapter]), "host-user", new BareHostTemplate())));
        return (adapter, registry);
    }

    private static Task<ToolResult> ExecuteAsync(
        ToolRegistry registry, string arguments, IToolProgressReporter? progress = null)
    {
        using var document = JsonDocument.Parse(arguments);
        return registry.ExecuteAsync(new ToolCallBlock
        {
            Id = "parent-call",
            Name = "delegate",
            Arguments = document.RootElement.Clone()
        }, new ToolExecutionContext
        {
            AgentId = "cli-agent",
            ToolCallId = "parent-call",
            SessionId = "parent-session",
            Progress = progress ?? NullToolProgressReporter.Instance
        });
    }

    /// <summary>
    /// Gate fixture: records live concurrency without waiting for siblings. Deliberately unlike
    /// <see cref="BatchRecordingAdapter"/> — that one blocks until every sibling arrives, which
    /// would deadlock once a gate caps concurrency below the batch size.
    /// </summary>
    private sealed class GateRecordingAdapter : ISubagentAdapter
    {
        private int _live;
        private int _peak;
        private int _invocations;
        private readonly object _gate = new();

        public int PeakConcurrency => _peak;
        public int InvocationCount => _invocations;

        public bool CanInvoke(SubagentDefinition definition) => definition is InsightaSubagentDefinition;

        public async Task<SubagentInvocationResult> InvokeAsync(
            SubagentInvocationRequest request, CancellationToken cancellationToken = default)
        {
            int live;
            lock (_gate)
            {
                _invocations++;
                live = ++_live;
                if (live > _peak)
                    _peak = live;
            }

            try
            {
                // Long enough for siblings to overlap if the gate allows it.
                await Task.Delay(50, cancellationToken);
            }
            finally
            {
                lock (_gate)
                    _live--;
            }

            return new SubagentInvocationResult
            {
                InvocationId = $"{request.Definition.Id}-call",
                Status = SubagentInvocationStatus.Completed,
                Output = $"{request.Definition.Id} completed"
            };
        }
    }

    private sealed class FixedCatalog(params SubagentDefinition[] definitions) : ISubagentCatalog
    {
        public ValueTask<SubagentDefinition?> FindAsync(string id, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(definitions.FirstOrDefault(definition => definition.Id == id));

        public async IAsyncEnumerable<SubagentDefinition> ListAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var definition in definitions)
                yield return definition;
            await Task.CompletedTask;
        }
    }

    /// <summary>
    /// Deterministic concurrency fixture: every invocation waits until all expected siblings have
    /// arrived, so PeakConcurrency equals the batch size only if executions actually overlap.
    /// </summary>
    private sealed class BatchRecordingAdapter : ISubagentAdapter
    {
        private int _arrived;
        private int _peak;
        private readonly object _gate = new();

        public int ExpectedCount { get; set; } = 1;
        public List<string> FailIds { get; } = [];
        public bool ReportProgress { get; set; }
        public List<SubagentInvocationRequest> Requests { get; } = [];

        public int PeakConcurrency => _peak;
        public int InvocationCount => Requests.Count;

        public bool CanInvoke(SubagentDefinition definition) => definition is InsightaSubagentDefinition;

        public async Task<SubagentInvocationResult> InvokeAsync(
            SubagentInvocationRequest request, CancellationToken cancellationToken = default)
        {
            int arrived;
            lock (_gate)
            {
                Requests.Add(request);
                arrived = ++_arrived;
                if (arrived > _peak)
                    _peak = arrived;
            }

            var stopwatch = Stopwatch.StartNew();
            while (Volatile.Read(ref _arrived) < ExpectedCount && stopwatch.ElapsedMilliseconds < 5_000)
                await Task.Delay(5, cancellationToken);

            if (ReportProgress && request.Progress is not null)
            {
                await request.Progress.ReportAsync(new SubagentProgressUpdate
                {
                    Kind = SubagentProgressKind.Output,
                    Text = $"{request.Definition.Id} working"
                }, cancellationToken);
            }

            var failed = FailIds.Contains(request.Definition.Id);
            return new SubagentInvocationResult
            {
                InvocationId = "child-call",
                Status = failed ? SubagentInvocationStatus.Failed : SubagentInvocationStatus.Completed,
                Output = failed ? null : $"{request.Definition.Id} output",
                Error = failed ? "boom" : null
            };
        }
    }

    private sealed class RecordingProgress : IToolProgressReporter
    {
        public List<ToolProgressUpdate> Updates { get; } = [];

        public ValueTask ReportAsync(ToolProgressUpdate update, CancellationToken cancellationToken = default)
        {
            lock (Updates)
                Updates.Add(update);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>工具层 stub：记录请求的 agent_id，可选发一条 output——验证缺省传递与前缀豁免。</summary>
    private sealed class RecordingAgentIdHandler(bool reportOutput = false) : IAgentDelegationHandler
    {
        public List<AgentDelegationRequest> Requests { get; } = [];

        public async Task<ToolResult> DelegateAsync(
            AgentDelegationRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (reportOutput && request.ParentContext.Progress is not null)
            {
                await request.ParentContext.Progress.ReportAsync(new ToolProgressUpdate
                {
                    Kind = ToolProgressKind.Output,
                    Text = "working"
                }, cancellationToken);
            }
            return ToolResult.FromText("done");
        }
    }
}
