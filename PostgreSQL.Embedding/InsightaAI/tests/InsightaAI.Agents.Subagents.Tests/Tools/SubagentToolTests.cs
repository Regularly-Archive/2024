using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Catalog;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.LLM.Models;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.Tests.Shared;

namespace InsightaAI.Agents.Subagents.Tests.Tools;

public sealed class DelegateToolTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(null, true)]
    [InlineData(true, false)]
    public async Task ExecuteAsync_ParentNotificationIsOptInAndDoesNotChangeTheDelegationResult(
        bool? notifyParent, bool parentExists)
    {
        if (!HandoffInbox.IsSupported)
            return;

        var root = Directory.CreateTempSubdirectory("insighta-notify-");
        try
        {
            var storage = TestSessionStorage.CreateManager(Path.Combine(root.FullName, "sessions"));
            var parentId = parentExists ? (await storage.CreateSessionAsync("model", "provider")).Id : "0123456789ab";
            var inbox = new HandoffInbox(storage, Path.Combine(root.FullName, "inbox"));
            var definition = new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" };
            var adapter = new RecordingAdapter(useHostInvocationId: true);
            var tool = new DelegateTool(new CliSubagentDelegationHandler(
                new FixedCatalog(definition), new SubagentDispatcher([adapter]), "host-user",
                new BareHostTemplate(), inbox));
            var delegation = new Dictionary<string, object> { ["agent_id"] = "reviewer", ["task"] = "Review" };
            if (notifyParent is { } requested)
                delegation["notify_parent"] = requested;
            var args = new Dictionary<string, object> { ["delegations"] = JsonSerializer.SerializeToElement(new[] { delegation }) };
            var context = new ToolExecutionContext
            {
                AgentId = "parent",
                ToolCallId = "parent-call",
                SessionId = parentId
            };
            var result = await tool.ExecuteAsync(args, context);

            Assert.False(result.IsError);
            var output = Assert.IsType<TextBlock>(Assert.Single(result.Content)).Text;
            if (!parentExists)
            {
                Assert.StartsWith("reviewed", output);
                Assert.Contains("notification could not be queued", output);
                Assert.False(Directory.Exists(Path.Combine(root.FullName, "inbox", parentId)));
            }
            else if (notifyParent == true)
            {
                Assert.Contains("notification queued", output);
                var entry = Assert.Single(await inbox.ListPendingAsync(parentId));
                Assert.Equal("subagent", entry.Type);
            }
            else
            {
                Assert.Equal("reviewed", output);
                Assert.Empty(await inbox.ListPendingAsync(parentId));
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ResolvedDefinition_UsesHostIdentityAndParentLinkage()
    {
        var definition = new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" };
        var catalog = new FixedCatalog(definition);
        var adapter = new RecordingAdapter();
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            catalog, new SubagentDispatcher([adapter]), "host-user", new BareHostTemplate())));

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "reviewer", "task": "Review this change" } ] }""");

        Assert.False(result.IsError);
        Assert.Equal("reviewed", Assert.IsType<TextBlock>(result.Content.Single()).Text);
        Assert.NotNull(adapter.Request);
        Assert.Equal("host-user", adapter.Request!.Context.UserId);
        Assert.Equal("parent-session", adapter.Request.Context.ParentSessionId);
        Assert.Equal("parent-call", adapter.Request.Context.ParentInvocationId);
        Assert.Equal("Review this change", adapter.Request.Input);
    }

    [Fact]
    public async Task ExecuteAsync_UnknownDefinition_ReturnsError()
    {
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(null), new SubagentDispatcher([new RecordingAdapter()]), "host-user", new BareHostTemplate())));

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "missing", "task": "Review this change" } ] }""");

        Assert.True(result.IsError);
        Assert.Contains("was not found", Assert.IsType<TextBlock>(result.Content.Single()).Text);
    }

    [Fact]
    public async Task ExecuteAsync_ResolvedDefinition_DoesNotTruncateHostOutput()
    {
        var output = new string('x', 12_001) + " complete";
        var definition = new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" };
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(definition), new SubagentDispatcher([new RecordingAdapter(output)]), "host-user", new BareHostTemplate())));

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "reviewer", "task": "Review this change" } ] }""");

        Assert.Equal(output, Assert.IsType<TextBlock>(result.Content.Single()).Text);
    }

    [Fact]
    public async Task ExecuteAsync_AdapterWithoutSessionReference_AppendsNoFooter()
    {
        var definition = new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" };
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(definition), new SubagentDispatcher([new RecordingAdapter()]), "host-user", new BareHostTemplate())));

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "reviewer", "task": "Review this change" } ] }""");

        var text = Assert.IsType<TextBlock>(result.Content.Single()).Text;
        Assert.Equal("reviewed", text);
        Assert.DoesNotContain("[subagent session:", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ec1bd60a9d54")]   // Insighta child session id style
    [InlineData(@"C:\Users\x\.insighta\sessions\parent\pi\inv\run.jsonl")] // pi session file style
    public async Task ExecuteAsync_AdapterSurfacesSessionReference_AppendsActionableFooter(string sessionReference)
    {
        var definition = new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" };
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(definition),
            new SubagentDispatcher([new RecordingAdapter("reviewed", sessionReference)]), "host-user", new BareHostTemplate())));

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "reviewer", "task": "Review this change" } ] }""");

        var text = Assert.IsType<TextBlock>(result.Content.Single()).Text;
        Assert.EndsWith($"\n\n[subagent session: {sessionReference}]", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_AdapterSurfacesUsage_ExposesTokenMetadata()
    {
        var definition = new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" };
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(definition),
            new SubagentDispatcher([new RecordingAdapter("reviewed", usage: new TokenUsage
            {
                InputTokens = 100,
                OutputTokens = 20,
                CacheHitTokens = 40
            })]), "host-user", new BareHostTemplate())));

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "reviewer", "task": "Review this change" } ] }""");

        Assert.NotNull(result.Metadata);
        Assert.Equal(100, result.Metadata["subagent.inputTokens"]);
        Assert.Equal(20, result.Metadata["subagent.outputTokens"]);
        Assert.Equal(40, result.Metadata["subagent.cacheHitTokens"]);
    }

    [Fact]
    public async Task ExecuteAsync_AdapterWithoutUsage_DetailsCarriesAgent_MetadataStaysNull()
    {
        // #34 S1 契约：卡片数据在 Details（agent 恒在）；Metadata 仅承载用量键——
        // 无 usage 时保持 null（"未上报" ≠ "零消耗"）。
        var definition = new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" };
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(definition), new SubagentDispatcher([new RecordingAdapter()]), "host-user", new BareHostTemplate())));

        var result = await ExecuteAsync(registry, """{ "delegations": [ { "agent_id": "reviewer", "task": "Review this change" } ] }""");

        Assert.Null(result.Metadata);
        var details = Assert.IsType<SubagentToolResultDetails>(result.Details);
        Assert.Equal("reviewer", Assert.Single(details.Results).Agent);
    }

    private static Task<ToolResult> ExecuteAsync(ToolRegistry registry, string arguments)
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
            SessionId = "parent-session"
        });
    }

    private sealed class FixedCatalog(SubagentDefinition? definition) : ISubagentCatalog
    {
        public ValueTask<SubagentDefinition?> FindAsync(string id, CancellationToken cancellationToken = default) => ValueTask.FromResult(definition);

        public async IAsyncEnumerable<SubagentDefinition> ListAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (definition != null)
                yield return definition;
            await Task.CompletedTask;
        }
    }

    private sealed class RecordingAdapter(string output = "reviewed", string? sessionReference = null,
        TokenUsage? usage = null, bool useHostInvocationId = false) : ISubagentAdapter
    {
        public SubagentInvocationRequest? Request { get; private set; }
        public bool CanInvoke(SubagentDefinition definition) => definition is InsightaSubagentDefinition;

        public Task<SubagentInvocationResult> InvokeAsync(SubagentInvocationRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new SubagentInvocationResult
            {
                InvocationId = useHostInvocationId ? request.Context.InvocationId! : "child-call",
                Status = SubagentInvocationStatus.Completed,
                Output = output,
                SessionReference = sessionReference,
                Usage = usage
            });
        }
    }
}
