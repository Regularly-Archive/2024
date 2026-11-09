using System.Runtime.InteropServices;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;

namespace InsightaAI.Agents.Subagents.Tests.Services;

/// <summary>
/// Drives the pi adapter against stub entry scripts (real node processes emitting canned pi
/// event streams) so the process lifecycle, event mapping, timeout and failure paths are all
/// exercised without a real pi installation or API keys.
/// </summary>
public sealed class CliPiSubagentAdapterTests : IDisposable
{
    private readonly string _stubDirectory = Path.Combine(
        Path.GetTempPath(), "insighta-pi-adapter-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void CanInvoke_MatchesOnlyPiDefinitions()
    {
        var adapter = new CliPiSubagentAdapter();

        Assert.True(adapter.CanInvoke(new PiSubagentDefinition { Id = "pi-coder", Name = "Pi Coder" }));
        Assert.False(adapter.CanInvoke(new InsightaSubagentDefinition { Id = "explorer", Name = "Explorer" }));
    }

    [Fact]
    public async Task InvokeAsync_StubStreamReturningAssistantText_CompletesWithOutput()
    {
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            console.log(JSON.stringify({type: "message_end", message: {role: "user", content: [{type: "text", text: "task"}]}}));
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "hello from pi"}]}}));
            console.log(JSON.stringify({type: "agent_end"}));
            """));

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.Equal("hello from pi", result.Output);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task InvokeAsync_ToolEvents_SurfaceAsParentProgress()
    {
        var reporter = new FakeProgressReporter();
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            console.log(JSON.stringify({type: "tool_execution_start", toolCallId: "c1", toolName: "bash"}));
            console.log(JSON.stringify({type: "tool_execution_end", toolCallId: "c1", toolName: "bash", result: "ok", isError: false}));
            console.log(JSON.stringify({type: "tool_execution_end", toolCallId: "c2", toolName: "edit", result: "nope", isError: true}));
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "done"}]}}));
            """));

        var result = await adapter.InvokeAsync(CreateRequest(reporter));

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.Contains(reporter.Updates, update =>
            update.Kind == SubagentProgressKind.Status && update.ToolName == "bash" &&
            update.Message!.Contains("is using bash", StringComparison.Ordinal));
        Assert.Contains(reporter.Updates, update =>
            update.Kind == SubagentProgressKind.Status && update.ToolName == "edit" &&
            update.Message!.Contains("ended with an error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvokeAsync_StubExitsNonZero_FailsWithStderrDetail()
    {
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            console.error("boom: provider rejected the request");
            process.exit(1);
            """));

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Failed, result.Status);
        Assert.Contains("exited with code 1", result.Error, StringComparison.Ordinal);
        Assert.Contains("boom: provider rejected the request", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_StubHangsPastTimeout_FailsWithTimeoutAndKillsProcess()
    {
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            console.log(JSON.stringify({type: "agent_start"}));
            setTimeout(() => process.exit(0), 30_000);
            """,
            timeout: TimeSpan.FromMilliseconds(400)));

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Failed, result.Status);
        Assert.Contains("[timeout]", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_PersistsSessionFile_AndSurfacesPathInResult()
    {
        // The stub writes the session JSONL pi itself would write into --session-dir.
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            const dir = process.argv[process.argv.indexOf("--session-dir") + 1];
            require("fs").writeFileSync(require("path").join(dir, "session.jsonl"), '{"type":"session"}');
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "done"}]}}));
            """));

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.False(string.IsNullOrEmpty(result.SessionId));
        Assert.True(File.Exists(result.SessionId), $"expected session file at {result.SessionId}");
        Assert.EndsWith("session.jsonl", result.SessionId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_LaunchFailure_SurfacesResolverError()
    {
        var adapter = new CliPiSubagentAdapter(new PiProcessOptions
        {
            NodeExecutablePath = Path.Combine(_stubDirectory, "missing-node.exe"),
            PiCliScriptPath = "missing-cli.js",
            Timeout = TimeSpan.FromSeconds(5)
        });

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Failed, result.Status);
        Assert.Contains("requires Node.js", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_PromptPrecededByEndOfOptionsSeparator()
    {
        // Tasks starting with "-" or "@" must reach pi as a positional argument, not as a flag
        // or a file attachment: the adapter terminates option parsing before the prompt.
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            const args = process.argv.slice(2).join("|");
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "ARGS:" + args}]}}));
            """));

        var result = await adapter.InvokeAsync(CreateRequest(input: "-start with dash"));

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.EndsWith("|--|-start with dash", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_AgentSettledAborted_FailsEvenWithZeroExitCode()
    {
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "partial answer"}]}}));
            console.log(JSON.stringify({type: "agent_settled", aborted: true}));
            """));

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Failed, result.Status);
        Assert.Contains("aborted", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_OversizedPrompt_FailsWithActionableError()
    {
        if (!OperatingSystem.IsWindows())
            return; // The command-line length pre-check is a Windows-specific guard.

        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "unreachable"}]}}));
            """));

        var result = await adapter.InvokeAsync(CreateRequest(input: new string('x', 40_000)));

        Assert.Equal(SubagentInvocationStatus.Failed, result.Status);
        Assert.Contains("command-line limit", result.Error, StringComparison.Ordinal);
    }

    private PiProcessOptions CreateOptions(string stubScript, TimeSpan? timeout = null)
    {
        Directory.CreateDirectory(_stubDirectory);
        var stubPath = Path.Combine(_stubDirectory, $"stub-{Guid.NewGuid():N}.js");
        File.WriteAllText(stubPath, stubScript);

        return new PiProcessOptions
        {
            NodeExecutablePath = FindNodeExecutable(),
            PiCliScriptPath = stubPath,
            Timeout = timeout ?? TimeSpan.FromSeconds(15),
            SessionDirectory = Path.Combine(_stubDirectory, "session")
        };
    }

    private static string FindNodeExecutable()
    {
        var fileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "node.exe" : "node";
        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        Assert.False(string.IsNullOrEmpty(pathVariable), "PATH must be available for the pi adapter tests.");

        foreach (var directory in pathVariable.Split(
                     Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
                return candidate;
        }

        Assert.Fail("Node.js is required on PATH for the pi adapter tests.");
        return string.Empty;
    }

    private static SubagentInvocationRequest CreateRequest(ISubagentProgressReporter? progress = null, string? input = null) => new()
    {
        Definition = new PiSubagentDefinition
        {
            Id = "pi-coder",
            Name = "Pi Coder",
            Model = "stub/model"
        },
        Input = input ?? "Reply with exactly: OK",
        Context = new SubagentInvocationContext { InvocationId = "inv-1", UserId = "user-1" },
        Progress = progress
    };

    private sealed class FakeProgressReporter : ISubagentProgressReporter
    {
        public List<SubagentProgressUpdate> Updates { get; } = [];

        public ValueTask ReportAsync(SubagentProgressUpdate update, CancellationToken cancellationToken = default)
        {
            Updates.Add(update);
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_stubDirectory))
            Directory.Delete(_stubDirectory, recursive: true);
    }
}
