using System.Diagnostics;
using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Catalog;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agents.Subagents.Tests.Tools;

public sealed class BatchDelegateToolTests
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
    public async Task ExecuteAsync_SingleDelegation_IsAllowed()
    {
        var (adapter, registry) = CreateFixture("alpha");

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "alpha", "task": "T" } ] }""");

        Assert.False(result.IsError);
        Assert.Equal(1, adapter.InvocationCount);
        Assert.Contains("[alpha] completed", Assert.IsType<TextBlock>(result.Content.Single()).Text);
    }

    [Fact]
    public async Task ExecuteAsync_ExceedsMaxDelegations_ReturnsErrorWithoutInvoking()
    {
        var ids = Enumerable.Range(0, BatchDelegateTool.MaxDelegations + 1).Select(i => $"agent{i}");
        var (_, registry) = CreateFixture(ids.ToArray());
        var delegations = string.Join(",", ids.Select(i => $$"""{ "agent_id": "{{i}}", "task": "T" }"""));

        var result = await ExecuteAsync(registry, $$"""{ "delegations": [ {{delegations}} ] }""");

        Assert.True(result.IsError);
        Assert.Contains($"at most {BatchDelegateTool.MaxDelegations}", Assert.IsType<TextBlock>(result.Content.Single()).Text);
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
            new FixedCatalog(), new SubagentDispatcher([new BatchRecordingAdapter()]), "host-user");
        var names = new[] { new DelegateTool(handler).Name, new BatchDelegateTool(handler).Name };

        Assert.Equal(DelegationToolNames.All, names);
        Assert.Equal(2, DelegationToolNames.All.Distinct().Count());
    }

    private static (BatchRecordingAdapter Adapter, ToolRegistry Registry) CreateFixture(params string[] agentIds)
    {
        var definitions = agentIds
            .Select(id => new InsightaSubagentDefinition { Id = id, Name = id })
            .ToArray();
        var adapter = new BatchRecordingAdapter { ExpectedCount = agentIds.Length };
        var registry = new ToolRegistry();
        registry.Register(new BatchDelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(definitions), new SubagentDispatcher([adapter]), "host-user")));
        return (adapter, registry);
    }

    private static Task<ToolResult> ExecuteAsync(
        ToolRegistry registry, string arguments, IToolProgressReporter? progress = null)
    {
        using var document = JsonDocument.Parse(arguments);
        return registry.ExecuteAsync(new ToolCallBlock
        {
            Id = "parent-call",
            Name = "delegate_batch",
            Arguments = document.RootElement.Clone()
        }, new ToolExecutionContext
        {
            AgentId = "cli-agent",
            ToolCallId = "parent-call",
            SessionId = "parent-session",
            Progress = progress ?? NullToolProgressReporter.Instance
        });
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
}
