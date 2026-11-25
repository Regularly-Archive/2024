using InsightaAI.Agent.Cli.Run;
using System.Text.Json;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// Frame sequence integrity under concurrent emission. The sequence is assigned inside
/// the write lock so stream order and sequence order cannot diverge — regression for the
/// race found during the subagent passthrough desktop E2E: Interlocked.Increment used to
/// run in CreateEnvelope (outside the lock), letting a later-numbered frame overtake an
/// earlier one between increment and write.
/// </summary>
[Collection("Run telemetry")]
public sealed class RunJsonlWriterTests
{
    [Fact]
    public async Task Sequence_Should_Be_Gap_Free_And_Monotonic_In_Stream_Order_Under_Concurrency()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        var tasks = Enumerable.Range(0, 64).Select(i =>
            writer.PermissionRequestAsync($"req-{i}", "bash", "{}").AsTask());
        await Task.WhenAll(tasks);

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(64, lines.Length);
        var sequences = lines
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("sequence").GetInt32())
            .ToList();
        Assert.Equal(Enumerable.Range(1, 64), sequences);
    }

    [Fact]
    public async Task Sequence_Should_Start_At_One_And_Keep_Wire_Field_Order()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        await writer.PermissionRequestAsync("req-1", "bash", "{}");
        await writer.AskRequestAsync("ask-1", "Continue?", null, false);

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1, JsonDocument.Parse(lines[0]).RootElement.GetProperty("sequence").GetInt32());
        Assert.Equal(2, JsonDocument.Parse(lines[1]).RootElement.GetProperty("sequence").GetInt32());

        // The placeholder is overwritten in place, so the wire field order stays stable.
        var fields = JsonDocument.Parse(lines[0]).RootElement.EnumerateObject()
            .Select(p => p.Name).Take(4).ToList();
        Assert.Equal(["protocol", "sequence", "type", "timestamp"], fields);
    }
}
