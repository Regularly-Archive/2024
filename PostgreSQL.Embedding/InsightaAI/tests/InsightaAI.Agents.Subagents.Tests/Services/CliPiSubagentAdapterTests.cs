using System.Runtime.InteropServices;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Storage;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.Tests.Shared;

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
        // The stub writes the session JSONL pi itself would write into --session-dir, using
        // pi's real file-name convention {timestamp}_{sessionId}.jsonl.
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            const dir = process.argv[process.argv.indexOf("--session-dir") + 1];
            require("fs").writeFileSync(require("path").join(dir, "2026-11-09T07-41-53-941Z_01a1bf41-a994-747c-b8c9-eb11b4ad5a28.jsonl"), '{"type":"session"}');
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "done"}]}}));
            """));

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.Equal("01a1bf41-a994-747c-b8c9-eb11b4ad5a28", result.SessionId);
        Assert.False(string.IsNullOrEmpty(result.SessionReference));
        Assert.True(File.Exists(result.SessionReference), $"expected session file at {result.SessionReference}");
        Assert.EndsWith("01a1bf41-a994-747c-b8c9-eb11b4ad5a28.jsonl", result.SessionReference, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_NonGuidSessionFileName_FallsBackToWholeStem()
    {
        // A trailing underscore yields an empty candidate; Guid.TryParse rejects it, so the id
        // falls back to the whole stem instead of returning "" (pi review, 2026-11-09).
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            const dir = process.argv[process.argv.indexOf("--session-dir") + 1];
            require("fs").writeFileSync(require("path").join(dir, "2026-11-09T07-41-53-941Z_.jsonl"), '{"type":"session"}');
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "done"}]}}));
            """));

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.Equal("2026-11-09T07-41-53-941Z_", result.SessionId);
        Assert.True(File.Exists(result.SessionReference), $"expected session file at {result.SessionReference}");
    }

    [Fact]
    public async Task InvokeAsync_AssistantUsageRounds_AccumulateIntoResultUsage()
    {
        // Two assistant rounds carry usage; a user message_end copies pi's usage snapshot and
        // must be excluded, or the run would be double-counted (cache-inclusive InputTokens).
        var adapter = new CliPiSubagentAdapter(CreateOptions(
            """
            const dir = process.argv[process.argv.indexOf("--session-dir") + 1];
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "step 1"}], usage: {input: 100, output: 10, cacheRead: 40, cacheWrite: 5, totalTokens: 155}}}));
            console.log(JSON.stringify({type: "message_end", message: {role: "user", content: [{type: "text", text: "tool result"}], usage: {input: 999, output: 999, cacheRead: 999, cacheWrite: 999, totalTokens: 3996}}}));
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "done"}], usage: {input: 200, output: 30, cacheRead: 60, cacheWrite: 0, totalTokens: 290}}}));
            console.log(JSON.stringify({type: "agent_settled"}));
            require("fs").writeFileSync(require("path").join(dir, "2026-11-09T07-41-53-941Z_01a1bf41-a994-747c-b8c9-eb11b4ad5a28.jsonl"), '{"type":"session"}');
            """));

        var result = await adapter.InvokeAsync(CreateRequest());

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.NotNull(result.Usage);
        Assert.Equal(405, result.Usage.InputTokens);    // (100+40+5) + (200+60+0), user round excluded
        Assert.Equal(40, result.Usage.OutputTokens);    // 10 + 30
        Assert.Equal(100, result.Usage.CacheHitTokens); // 40 + 60
    }

    [Fact]
    public async Task InvokeAsync_ParentSessionDirectoryFromStorage_PlacesPiSessionUnderParent()
    {
        // The storage exposes the parent session's directory; the adapter must derive
        // {parentDir}/pi_sessions/{invocationId} from it instead of assuming the sessions root.
        Directory.CreateDirectory(_stubDirectory);
        var storage = TestSessionStorage.CreateManager(_stubDirectory);
        var stubPath = Path.Combine(_stubDirectory, $"stub-{Guid.NewGuid():N}.js");
        await File.WriteAllTextAsync(stubPath, """
            const dir = process.argv[process.argv.indexOf("--session-dir") + 1];
            require("fs").writeFileSync(require("path").join(dir, "2026-11-09T07-41-53-941Z_01a1bf41-a994-747c-b8c9-eb11b4ad5a28.jsonl"), '{"type":"session"}');
            console.log(JSON.stringify({type: "message_end", message: {role: "assistant", content: [{type: "text", text: "done"}]}}));
            """);
        var adapter = new CliPiSubagentAdapter(new PiProcessOptions
        {
            NodeExecutablePath = FindNodeExecutable(),
            PiCliScriptPath = stubPath,
            Timeout = TimeSpan.FromSeconds(15)
        }, storage);

        var result = await adapter.InvokeAsync(CreateRequest(parentSessionId: "parent-1"));

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        var expectedDirectory = Path.Combine(_stubDirectory, "parent-1", "pi_sessions", "inv-1");
        Assert.True(
            result.SessionReference?.StartsWith(expectedDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal),
            $"expected the pi session under {expectedDirectory}, got {result.SessionReference}");
        Assert.True(File.Exists(result.SessionReference), $"expected session file at {result.SessionReference}");
    }

    [Fact]
    public async Task InvokeAsync_UnsafePathSegmentInContext_FailsInsteadOfEscaping()
    {
        // SubagentInvocationContext is host-neutral: a future host feeding crafted ids must not
        // escape the sessions root. The whitelist only guards the default path strategy, so this
        // test must NOT pin an explicit SessionDirectory (that bypasses context-based paths).
        Directory.CreateDirectory(_stubDirectory);
        var dummyScript = Path.Combine(_stubDirectory, $"dummy-{Guid.NewGuid():N}.js");
        await File.WriteAllTextAsync(dummyScript, "// never executed: the path check fires first");
        var adapter = new CliPiSubagentAdapter(new PiProcessOptions
        {
            NodeExecutablePath = FindNodeExecutable(),
            PiCliScriptPath = dummyScript,
            Timeout = TimeSpan.FromSeconds(15)
        });

        var result = await adapter.InvokeAsync(CreateRequest(parentSessionId: @"..\\..\\evil"));

        Assert.Equal(SubagentInvocationStatus.Failed, result.Status);
        Assert.Contains("not a safe path segment", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("aux")]
    [InlineData("com1")]
    public async Task InvokeAsync_ReservedWindowsDeviceName_FailsInsteadOfEscaping(string parentSessionId)
    {
        // Reserved device names pass the character whitelist but cannot be directory names on
        // Windows; Directory.CreateDirectory would fail with a confusing IO error (pi review, 2026-11-09).
        Directory.CreateDirectory(_stubDirectory);
        var dummyScript = Path.Combine(_stubDirectory, $"dummy-{Guid.NewGuid():N}.js");
        await File.WriteAllTextAsync(dummyScript, "// never executed: the path check fires first");
        var adapter = new CliPiSubagentAdapter(new PiProcessOptions
        {
            NodeExecutablePath = FindNodeExecutable(),
            PiCliScriptPath = dummyScript,
            Timeout = TimeSpan.FromSeconds(15)
        });

        var result = await adapter.InvokeAsync(CreateRequest(parentSessionId: parentSessionId));

        Assert.Equal(SubagentInvocationStatus.Failed, result.Status);
        Assert.Contains("not a safe path segment", result.Error, StringComparison.Ordinal);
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

    private static SubagentInvocationRequest CreateRequest(ISubagentProgressReporter? progress = null, string? input = null, string? parentSessionId = null) => new()
    {
        Definition = new PiSubagentDefinition
        {
            Id = "pi-coder",
            Name = "Pi Coder",
            Model = "stub/model"
        },
        Input = input ?? "Reply with exactly: OK",
        Context = new SubagentInvocationContext { InvocationId = "inv-1", UserId = "user-1", ParentSessionId = parentSessionId },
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
