using InsightaAI.Agent.Cli.Apps.Run;

using System.Text;

namespace InsightaAI.Agent.Cli.Tests;

[Collection("Run telemetry")]
public sealed class RunJsonlWriterHostLostTests
{
    [Fact]
    public async Task WriteAsync_Should_Raise_HostLost_On_Broken_Pipe()
    {
        // A disposed StringWriter behaves like a dead pipe: writes throw
        // ObjectDisposedException, which must surface as the HostLost signal (#51).
        // RunStartedAsync carries no required members, so it doubles as the probe event.
        var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        int raised = 0;
        writer.HostLost += () => Interlocked.Increment(ref raised);

        stringWriter.Dispose();

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => writer.RunStartedAsync(
            "sess", "model", null, "default", null, DateTime.UtcNow).AsTask());
        // pi review nit: pin the exception type instead of ThrowsAny.
        Assert.IsType<ObjectDisposedException>(failure);

        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task HostLost_Should_Raise_At_Most_Once()
    {
        var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        int raised = 0;
        writer.HostLost += () => Interlocked.Increment(ref raised);

        stringWriter.Dispose();

        await Assert.ThrowsAnyAsync<Exception>(() => writer.RunStartedAsync(
            "sess", "model", null, "default", null, DateTime.UtcNow).AsTask());
        await Assert.ThrowsAnyAsync<Exception>(() => writer.RunStartedAsync(
            "sess", "model", null, "default", null, DateTime.UtcNow).AsTask());

        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task WriteAsync_Should_Not_Raise_HostLost_On_Successful_Writes()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);

        int raised = 0;
        writer.HostLost += () => Interlocked.Increment(ref raised);

        await writer.RunStartedAsync("sess", "model", null, "default", null, DateTime.UtcNow);

        Assert.Equal(0, raised);
        Assert.Contains("run.started", stringWriter.ToString());
    }

    /// <summary>
    /// A TextWriter whose WriteLineAsync throws IOException — the broken-pipe shape
    /// (host process death closes the pipe read end), as opposed to the disposed-target
    /// ObjectDisposedException shape. pi review test gap: this clause of the shared
    /// `when` filter was previously untested.
    /// </summary>
    private sealed class ThrowingWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => throw new IOException("broken pipe");
        public override Task WriteAsync(string? value) => throw new IOException("broken pipe");
        public override Task WriteLineAsync(string? value) => throw new IOException("broken pipe");
        public override Task FlushAsync() => throw new IOException("broken pipe");
    }

    [Fact]
    public async Task WriteAsync_Should_Raise_HostLost_On_IOException()
    {
        var writer = new RunJsonlWriter(new ThrowingWriter());

        int raised = 0;
        writer.HostLost += () => Interlocked.Increment(ref raised);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => writer.RunStartedAsync(
            "sess", "model", null, "default", null, DateTime.UtcNow).AsTask());
        Assert.IsType<IOException>(failure);

        Assert.Equal(1, raised);
    }
}
