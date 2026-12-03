using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Hooks;
using System.Text.Json;

namespace InsightaAI.Agent.Cli.Tests;

[Collection("Run telemetry")]
public sealed class RunIpcAskTests
{
    [Fact]
    public async Task AskRequestAsync_Should_Emit_Request_Envelope()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        await writer.AskRequestAsync("ask-1", "Proceed?", ["Yes", "No"], multipleSelect: false);

        var line = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Single();
        var envelope = JsonDocument.Parse(line).RootElement;
        Assert.Equal("ask.request", envelope.GetProperty("type").GetString());
        Assert.Equal("ask-1", envelope.GetProperty("id").GetString());
        Assert.Equal("Proceed?", envelope.GetProperty("question").GetString());
        Assert.Equal(2, envelope.GetProperty("choices").GetArrayLength());
        Assert.Equal("Yes", envelope.GetProperty("choices")[0].GetString());
        Assert.False(envelope.GetProperty("multipleSelect").GetBoolean());
    }

    [Fact]
    public async Task AskAsync_Should_Suspend_Until_Host_Answer_Arrives()
    {
        using var stringWriter = new StringWriter();
        var channel = new IpcAskChannel(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(1));

        var pending = channel.AskAsync("Which one?", ["A", "B"], multipleSelect: false);
        Assert.False(pending.IsCompleted, "ask must stay suspended until the host answers.");

        Assert.True(channel.TryCompleteLine(
            "{\"type\":\"ask.response\",\"id\":\"" + PendingId(stringWriter) + "\",\"answer\":\"B\"}"));
        Assert.Equal("B", await pending);
    }

    [Fact]
    public async Task AskAsync_Should_Note_Timeout_Instead_Of_Failing()
    {
        using var stringWriter = new StringWriter();
        var channel = new IpcAskChannel(new RunJsonlWriter(stringWriter), TimeSpan.FromMilliseconds(50));

        Assert.Equal(IpcAskChannel.UnansweredNote, await channel.AskAsync("Hello?", null, false));
    }

    [Fact]
    public async Task AskChannel_Should_Ignore_Foreign_Lines_And_Complete_On_CancelAll()
    {
        using var stringWriter = new StringWriter();
        var channel = new IpcAskChannel(new RunJsonlWriter(stringWriter), TimeSpan.FromMinutes(1));

        var pending = channel.AskAsync("Proceed?", null, false);

        // Permission responses and garbage belong to other channels / no channel.
        Assert.False(channel.TryCompleteLine("{\"type\":\"permission.response\",\"id\":\"x\",\"decision\":\"allow\"}"));
        Assert.False(channel.TryCompleteLine("not json at all"));

        channel.CancelAll();
        Assert.Equal(IpcAskChannel.UnansweredNote, await pending);
    }

    [Fact]
    public async Task Reader_Dispatch_Should_Route_Each_Envelope_To_Its_Channel()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        var hook = new IpcPermissionHook(writer, TimeSpan.FromMinutes(1));
        var channel = new IpcAskChannel(writer, TimeSpan.FromMinutes(1));

        var permission = hook.OnBeforeExecutionAsync("bash", "{}", null!);
        var ask = channel.AskAsync("Proceed?", null, false);

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var permissionId = JsonDocument.Parse(lines[0]).RootElement.GetProperty("id").GetString()!;
        var askId = JsonDocument.Parse(lines[1]).RootElement.GetProperty("id").GetString()!;

        // Simulate RunApplication's reader loop: hook first, ask channel second. The ask
        // response must fall through the hook and land on the ask channel, and vice versa.
        var responses = new[]
        {
            $"{{\"type\":\"ask.response\",\"id\":\"{askId}\",\"answer\":\"Yes\"}}",
            $"{{\"type\":\"permission.response\",\"id\":\"{permissionId}\",\"decision\":\"allow\"}}"
        };
        foreach (var response in responses)
        {
            if (!hook.TryCompleteLine(response))
                channel.TryCompleteLine(response);
        }

        Assert.Equal(ToolHookResult.Allow, await permission);
        Assert.Equal("Yes", await ask);
    }

    /// <summary>Extracts the request id the channel just wrote, mimicking the host reading stdout.</summary>
    private static string PendingId(StringWriter stringWriter)
    {
        var lastLine = stringWriter.ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Last();
        return JsonDocument.Parse(lastLine).RootElement.GetProperty("id").GetString()!;
    }
}
