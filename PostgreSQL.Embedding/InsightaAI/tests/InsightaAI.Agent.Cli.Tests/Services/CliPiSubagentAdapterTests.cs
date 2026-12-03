using System.Diagnostics;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agents.Subagents.Definitions;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// Regression tests for the desktop-hang root cause: pi must never inherit the host's
/// stdin — an Electron/run parent's stdin may be a pipe nobody writes or closes, and
/// pi (an interactive node CLI) blocks reading it, hanging silently with no stdout.
/// The fix redirects stdin and closes it immediately after spawn so pi sees EOF.
/// </summary>
public sealed class CliPiSubagentAdapterTests
{
    private static ProcessStartInfo Create(PiSubagentDefinition? definition = null)
    {
        return CliPiSubagentAdapter.CreateStartInfo(
            nodeExecutable: "node",
            cliScript: "pi.js",
            definition: definition ?? CreateDefinition(),
            prompt: "count files",
            sessionDirectory: Path.Combine(Path.GetTempPath(), "pi-adapter-tests", Guid.NewGuid().ToString("N")));
    }

    private static PiSubagentDefinition CreateDefinition() => new()
    {
        Id = "pi-coder",
        Name = "pi-coder",
        Description = "test",
        Model = "test-model",
        ThinkingLevel = "high",
        Instructions = "be brief",
        ApproveProjectTrust = false
    };

    [Fact]
    public void CreateStartInfo_RedirectsAllThreeStandardStreams()
    {
        var startInfo = Create();

        Assert.True(startInfo.RedirectStandardInput);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
    }

    [Fact]
    public void CreateStartInfo_PromptGoesOnArgv_NotStdin()
    {
        var startInfo = Create();

        // The one-shot prompt must be fully on argv so the closed stdin (EOF) is safe.
        Assert.Contains(startInfo.ArgumentList, a => a == "count files");
    }

    [Fact]
    public void CreateStartInfo_UsesUtf8ForPipedStreams()
    {
        var startInfo = Create();

        // JSONL event parsing and stderr tail rely on UTF-8 regardless of codepage.
        Assert.Equal(System.Text.Encoding.UTF8, startInfo.StandardOutputEncoding);
        Assert.Equal(System.Text.Encoding.UTF8, startInfo.StandardErrorEncoding);
    }
}
