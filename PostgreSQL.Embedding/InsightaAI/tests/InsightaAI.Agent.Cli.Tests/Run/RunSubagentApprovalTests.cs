using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Hooks;
using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Hooks;
using System.Text.Json;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// SubagentApprovalPolicy.Passthrough mechanics (subagent-approval-policy-design.md §9):
/// source-tagged frames, shared-instance routing, fail-closed degradation, hook semantics.
/// The Silent default path is covered by the existing delegate/adapter suites (zero-change baseline).
/// </summary>
[Collection("Run telemetry")]
public sealed class RunSubagentApprovalTests
{
    private static ToolExecutionContext Context => new() { AgentId = "test-agent", ToolCallId = "call-1" };

    [Fact]
    public async Task Writer_Should_Omit_Source_Fields_For_Main_Agent_Frames()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        await writer.PermissionRequestAsync("req-1", "bash", "{}");
        await writer.AskRequestAsync("ask-1", "Continue?", null, false);

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var envelope = JsonDocument.Parse(line).RootElement;
            Assert.False(envelope.TryGetProperty("source", out _), "main-agent frames must stay untagged.");
            Assert.False(envelope.TryGetProperty("invocationId", out _), "main-agent frames must stay untagged.");
        }
    }

    [Fact]
    public async Task Writer_Should_Tag_Subagent_Frames_With_Source_And_InvocationId()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        await writer.PermissionRequestAsync("req-1", "bash", "{}", "subagent:reviewer", "inv-1");
        await writer.AskRequestAsync("ask-1", "Continue?", null, false, "subagent:reviewer", "inv-1");

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        foreach (var line in lines)
        {
            var envelope = JsonDocument.Parse(line).RootElement;
            Assert.Equal("subagent:reviewer", envelope.GetProperty("source").GetString());
            Assert.Equal("inv-1", envelope.GetProperty("invocationId").GetString());
        }
    }

    [Fact]
    public async Task Channel_Should_Tag_Approval_And_Route_Host_Decision()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var hook = new IpcPermissionHook(writer, TimeSpan.FromMinutes(1));
        var channel = new StdioSubagentChannel(hook, new IpcAskChannel(writer, TimeSpan.FromMinutes(1)));

        var pending = channel.RequestApprovalAsync("reviewer", "inv-1", "bash", "{\"command\":\"dir\"}", CancellationToken.None);
        Assert.False(pending.IsCompleted, "channel approval must stay suspended until the host answers.");

        var envelope = LastEnvelope(stringWriter);
        Assert.Equal("permission.request", envelope.GetProperty("type").GetString());
        Assert.Equal("subagent:reviewer", envelope.GetProperty("source").GetString());
        Assert.Equal("inv-1", envelope.GetProperty("invocationId").GetString());

        Assert.True(hook.TryCompleteLine(
            "{\"type\":\"permission.response\",\"id\":\"" + envelope.GetProperty("id").GetString() + "\",\"decision\":\"allow\"}"));
        Assert.Equal(ToolHookResult.Allow, await pending);
    }

    [Fact]
    public async Task Channel_Should_Tag_Ask_And_Route_Answer()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var ask = new IpcAskChannel(writer, TimeSpan.FromMinutes(1));
        var channel = new StdioSubagentChannel(new IpcPermissionHook(writer, TimeSpan.FromMinutes(1)), ask);

        var pending = channel.AskAsync("reviewer", "inv-1", "Proceed?", ["yes", "no"], false, CancellationToken.None);

        var envelope = LastEnvelope(stringWriter);
        Assert.Equal("ask.request", envelope.GetProperty("type").GetString());
        Assert.Equal("subagent:reviewer", envelope.GetProperty("source").GetString());
        Assert.Equal("inv-1", envelope.GetProperty("invocationId").GetString());

        Assert.True(ask.TryCompleteLine(
            "{\"type\":\"ask.response\",\"id\":\"" + envelope.GetProperty("id").GetString() + "\",\"answer\":\"yes\"}"));
        Assert.Equal("yes", await pending);

        // 父代理三参路径保持无标记（方法组绑定 AskUserTool 的兼容面）。
        var parentPending = ask.AskAsync("Parent question?", null, false);
        var parentEnvelope = LastEnvelope(stringWriter);
        Assert.False(parentEnvelope.TryGetProperty("source", out _));
        Assert.True(ask.TryCompleteLine(
            "{\"type\":\"ask.response\",\"id\":\"" + parentEnvelope.GetProperty("id").GetString() + "\",\"answer\":\"ok\"}"));
        Assert.Equal("ok", await parentPending);
    }

    [Fact]
    public async Task Channel_Should_Fail_Closed_On_CancelAll()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var hook = new IpcPermissionHook(writer, TimeSpan.FromMinutes(1));
        var ask = new IpcAskChannel(writer, TimeSpan.FromMinutes(1));
        var channel = new StdioSubagentChannel(hook, ask);

        var approval = channel.RequestApprovalAsync("reviewer", "inv-1", "bash", "{}", CancellationToken.None);
        var question = channel.AskAsync("reviewer", "inv-1", "Proceed?", null, false, CancellationToken.None);

        hook.CancelAll();
        ask.CancelAll();

        Assert.Equal(ToolHookResult.Deny, await approval);
        Assert.Equal(IpcAskChannel.UnansweredNote, await question);
    }

    [Fact]
    public async Task Channel_Approval_Should_Deny_On_Timeout()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var hook = new IpcPermissionHook(writer, TimeSpan.FromMilliseconds(50));
        var channel = new StdioSubagentChannel(hook, new IpcAskChannel(writer, TimeSpan.FromMinutes(1)));

        var pending = channel.RequestApprovalAsync("reviewer", "inv-1", "bash", "{}", CancellationToken.None);

        Assert.Equal(ToolHookResult.Deny, await pending);
    }

    [Fact]
    public async Task Shared_Hook_Should_Route_Parent_And_Child_Requests_Independently()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var hook = new IpcPermissionHook(writer, TimeSpan.FromMinutes(1));
        var channel = new StdioSubagentChannel(hook, new IpcAskChannel(writer, TimeSpan.FromMinutes(1)));

        var parentTask = hook.OnBeforeExecutionAsync("bash", "{}", Context);
        var childTask = channel.RequestApprovalAsync("reviewer", "inv-1", "write_file", "{}", CancellationToken.None);

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var parentFrame = JsonDocument.Parse(lines[0]).RootElement;
        var childFrame = JsonDocument.Parse(lines[1]).RootElement;
        Assert.False(parentFrame.TryGetProperty("source", out _));
        Assert.Equal("subagent:reviewer", childFrame.GetProperty("source").GetString());

        // 先答子代理、后答父代理：id 路由互不串扰（delegate_batch 并行场景的基础）。
        Assert.True(hook.TryCompleteLine(
            "{\"type\":\"permission.response\",\"id\":\"" + childFrame.GetProperty("id").GetString() + "\",\"decision\":\"allow\"}"));
        Assert.Equal(ToolHookResult.Allow, await childTask);
        Assert.False(parentTask.IsCompleted, "parent request must remain pending.");

        Assert.True(hook.TryCompleteLine(
            "{\"type\":\"permission.response\",\"id\":\"" + parentFrame.GetProperty("id").GetString() + "\",\"decision\":\"deny\"}"));
        Assert.Equal(ToolHookResult.Deny, await parentTask);
    }

    [Fact]
    public async Task PassthroughHook_Should_Allow_AskUser_Without_Frame()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var channel = new StdioSubagentChannel(
            new IpcPermissionHook(writer, TimeSpan.FromMinutes(1)),
            new IpcAskChannel(writer, TimeSpan.FromMinutes(1)));
        var hook = new SubagentPassthroughHook(channel, "reviewer", "inv-1");

        var result = await hook.OnBeforeExecutionAsync("ask_user", "{\"question\":\"Continue?\"}", Context);

        Assert.Equal(ToolHookResult.Allow, result);
        Assert.Equal(string.Empty, stringWriter.ToString());
    }

    [Theory]
    [InlineData("whereami")]
    [InlineData("search_memory")]
    [InlineData("write_todo")]
    public async Task PassthroughHook_Should_Allow_DefaultAllow_Tier_Without_Frame(string toolName)
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var channel = new StdioSubagentChannel(
            new IpcPermissionHook(writer, TimeSpan.FromMinutes(1)),
            new IpcAskChannel(writer, TimeSpan.FromMinutes(1)));
        var hook = new SubagentPassthroughHook(channel, "reviewer", "inv-1");

        var result = await hook.OnBeforeExecutionAsync(toolName, "{}", Context);

        // 放行档在子代理透传通道同样零审批（cli-runtime-foundation-design.md §2.1）。
        Assert.Equal(ToolHookResult.Allow, result);
        Assert.Equal(string.Empty, stringWriter.ToString());
    }

    [Fact]
    public async Task PassthroughHook_Should_Delegate_With_Subagent_Identity()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var ipcHook = new IpcPermissionHook(writer, TimeSpan.FromMinutes(1));
        var channel = new StdioSubagentChannel(ipcHook, new IpcAskChannel(writer, TimeSpan.FromMinutes(1)));
        var hook = new SubagentPassthroughHook(channel, "reviewer", "inv-1");

        var pending = hook.OnBeforeExecutionAsync("bash", "{\"command\":\"dir\"}", Context);

        var envelope = LastEnvelope(stringWriter);
        Assert.Equal("subagent:reviewer", envelope.GetProperty("source").GetString());
        Assert.Equal("inv-1", envelope.GetProperty("invocationId").GetString());

        Assert.True(ipcHook.TryCompleteLine(
            "{\"type\":\"permission.response\",\"id\":\"" + envelope.GetProperty("id").GetString() + "\",\"decision\":\"deny\"}"));
        Assert.Equal(ToolHookResult.Deny, await pending);
    }

    [Fact]
    public void PassthroughHook_Should_Mirror_Channel_Scope_And_ShortCircuit_Semantics()
    {
        var scoped = new SubagentPassthroughHook(new ScopedChannel(["bash", "write_file"]), "reviewer", "inv-1");
        Assert.Equal(["bash", "write_file"], scoped.TargetTools);
        Assert.False(scoped.EvaluateWhenToolAlwaysAllowed, "AllowAlways must short-circuit later calls, same as the parent.");

        var unscoped = new SubagentPassthroughHook(new ScopedChannel(null), "reviewer", "inv-1");
        Assert.Null(unscoped.TargetTools);
    }

    private static JsonElement LastEnvelope(StringWriter stringWriter)
    {
        var lastLine = stringWriter.ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Last();
        return JsonDocument.Parse(lastLine).RootElement;
    }

    /// <summary>Minimal channel fake for scope-mirroring assertions (no IPC involved).</summary>
    private sealed class ScopedChannel(IReadOnlyList<string>? targetTools) : ISubagentInteractionChannel
    {
        public IReadOnlyList<string>? ApprovalTargetTools => targetTools;

        public Task<ToolHookResult> RequestApprovalAsync(
            string subagentId, string invocationId, string toolName, string arguments, CancellationToken ct)
            => Task.FromResult(ToolHookResult.Allow);

        public Task<string> AskAsync(
            string subagentId, string invocationId, string question, string[]? choices, bool multipleSelect, CancellationToken ct)
            => Task.FromResult("ok");
    }
}
