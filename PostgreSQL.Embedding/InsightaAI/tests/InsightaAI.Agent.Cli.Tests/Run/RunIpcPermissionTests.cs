using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Hooks;
using System.Text.Json;

namespace InsightaAI.Agent.Cli.Tests;

[Collection("Run telemetry")]
public sealed class RunIpcPermissionTests
{
    [Fact]
    public async Task PermissionRequestAsync_Should_Emit_Request_Envelope()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        await writer.PermissionRequestAsync("req-1", "bash", "{\"command\":\"dir\"}");

        var line = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Single();
        var envelope = JsonDocument.Parse(line).RootElement;
        Assert.Equal("permission.request", envelope.GetProperty("type").GetString());
        Assert.Equal("req-1", envelope.GetProperty("id").GetString());
        Assert.Equal("bash", envelope.GetProperty("tool").GetString());
        Assert.Equal("{\"command\":\"dir\"}", envelope.GetProperty("arguments").GetString());
        Assert.True(envelope.TryGetProperty("sequence", out _), "sequence is part of the envelope contract.");
    }

    [Fact]
    public async Task Hook_Should_Return_Host_Decision_And_Complete_Requests()
    {
        using var stringWriter = new StringWriter();
        var hook = new IpcPermissionHook(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(1));

        var pending = hook.OnBeforeExecutionAsync("write_file", "{\"path\":\"a.txt\"}", null!);
        Assert.False(pending.IsCompleted, "hook must stay suspended until the host answers.");

        Assert.True(hook.TryCompleteLine(
            "{\"type\":\"permission.response\",\"id\":\"" + PendingId(stringWriter) + "\",\"decision\":\"allow\"}"));
        Assert.Equal(ToolHookResult.Allow, await pending);
    }

    [Fact]
    public async Task Hook_Should_Map_Decisions_To_ToolHookResults()
    {
        using var stringWriter = new StringWriter();
        var hook = new IpcPermissionHook(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(1));

        var denyTask = hook.OnBeforeExecutionAsync("bash", "{}", null!);
        Assert.True(hook.TryCompleteLine(
            "{\"type\":\"permission.response\",\"id\":\"" + PendingId(stringWriter) + "\",\"decision\":\"deny\"}"));
        Assert.Equal(ToolHookResult.Deny, await denyTask);

        var alwaysTask = hook.OnBeforeExecutionAsync("bash", "{}", null!);
        Assert.True(hook.TryCompleteLine(
            "{\"type\":\"permission.response\",\"id\":\"" + PendingId(stringWriter) + "\",\"decision\":\"allowAlways\"}"));
        Assert.Equal(ToolHookResult.AllowAlways, await alwaysTask);
    }

    [Fact]
    public async Task Hook_Should_Deny_When_Timeout_Elapses()
    {
        using var stringWriter = new StringWriter();
        var hook = new IpcPermissionHook(new RunJsonlWriter(stringWriter), TimeSpan.FromMilliseconds(50));

        var pending = hook.OnBeforeExecutionAsync("bash", "{}", null!);

        Assert.Equal(ToolHookResult.Deny, await pending);
    }

    [Fact]
    public async Task Hook_Should_Pass_Through_AskUser_Without_Permission_Request()
    {
        using var stringWriter = new StringWriter();
        var hook = new IpcPermissionHook(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(1));

        var result = await hook.OnBeforeExecutionAsync("ask_user", "{\"question\":\"Continue?\"}", null!);

        Assert.Equal(ToolHookResult.Allow, result);
        // ask_user 有独立协议（ask.request），审批弹窗是套娃——直通且不发 permission.request。
        Assert.Equal(string.Empty, stringWriter.ToString());
    }

    [Theory]
    [InlineData("whereami")]
    [InlineData("search_memory")]
    [InlineData("write_todo")]
    public async Task Hook_Should_Pass_Through_DefaultAllow_Tier_Without_Permission_Request(string toolName)
    {
        using var stringWriter = new StringWriter();
        var hook = new IpcPermissionHook(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(1));

        var result = await hook.OnBeforeExecutionAsync(toolName, "{}", null!);

        // 放行档（cli-runtime-foundation-design.md §2.1）：任何通道/策略下直接执行，零审批帧。
        Assert.Equal(ToolHookResult.Allow, result);
        Assert.Equal(string.Empty, stringWriter.ToString());
    }

    [Fact]
    public async Task Hook_Should_Still_Gate_Sensitive_Tools_Outside_DefaultAllow_Tier()
    {
        using var stringWriter = new StringWriter();
        var hook = new IpcPermissionHook(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(1));

        var pending = hook.OnBeforeExecutionAsync("bash", "{}", null!);

        // 放行档豁免不得扩散到审批档：bash 仍挂起等宿主应答。
        Assert.False(pending.IsCompleted);
        Assert.Contains("permission.request", stringWriter.ToString());
        hook.CancelAll();
        Assert.Equal(ToolHookResult.Deny, await pending);
    }

    [Fact]
    public async Task Hook_Should_Ignore_Foreign_Lines_And_Deny_All_On_CancelAll()
    {
        using var stringWriter = new StringWriter();
        var hook = new IpcPermissionHook(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(1));

        var first = hook.OnBeforeExecutionAsync("bash", "{}", null!);
        var second = hook.OnBeforeExecutionAsync("write_file", "{}", null!);

        Assert.False(hook.TryCompleteLine("not json at all"));
        Assert.False(hook.TryCompleteLine("{\"type\":\"agent.event\"}"));

        hook.CancelAll();
        Assert.Equal(ToolHookResult.Deny, await first);
        Assert.Equal(ToolHookResult.Deny, await second);
    }

    [Fact]
    public async Task Hook_Should_Deny_Immediately_When_Run_Token_Is_Cancelled()
    {
        using var stringWriter = new StringWriter();
        var hook = new IpcPermissionHook(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(10));
        using var runCts = new CancellationTokenSource();

        var pending = hook.RequestAsync("bash", "{}", runToken: runCts.Token);
        Assert.False(pending.IsCompleted, "hook must stay suspended until the host answers or the run cancels.");

        runCts.Cancel();

        // #51: a cancelled run fails closed immediately instead of parking the tool call
        // for the full timeout. The await must return well under the 10-minute timeout.
        Assert.Equal(ToolHookResult.Deny, await pending);
    }

    /// <summary>Extracts the request id the hook just wrote, mimicking the host reading stdout.</summary>
    private static string PendingId(StringWriter stringWriter)
    {
        var lastLine = stringWriter.ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Last();
        return JsonDocument.Parse(lastLine).RootElement.GetProperty("id").GetString()!;
    }
}
