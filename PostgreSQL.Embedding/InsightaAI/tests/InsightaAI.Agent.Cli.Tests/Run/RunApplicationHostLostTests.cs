using System.Text;
using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Cli.Tests.Run;

[Collection("Run telemetry")]
public sealed class RunApplicationHostLostTests
{
    private static readonly IProjectStore Projects =
        new JsonProjectStore(Path.Combine(Path.GetTempPath(), "insighta-cli-tests", "projects.json"));

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ExecuteAsync_Should_Cancel_And_Return_130_When_Stdout_Breaks(int failOnWriteNumber)
    {
        var root = Path.Combine(Path.GetTempPath(), "insighta-run-host-lost-tests", Guid.NewGuid().ToString("N"));
        var storage = TestSessionStorage.CreateManager(root);
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "this response will never finish", shortCircuitTitleRequests: true);
        var agentFactory = new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory());
        var config = new CliConfig { PrimaryModel = "mock/test-model", ParallelToolExecution = false };
        config.Models["mock/test-model"] = new ModelEntry
        {
            ModelId = "test-model",
            MaxTokens = 128,
            ContextWindow = 32768
        };
        var auth = new AuthConfig();
        auth.Providers["mock"] = new ProviderEntry();

        var application = new RunApplication(
            storage,
            Projects,
            agentFactory,
            new InsightaAI.LLM.LlmClientFactory(),
            config,
            auth,
            (_, _) => llm);

        using var output = new BrokenPipeTextWriter(failOnWriteNumber);

        var result = await application.ExecuteAsync(
            new RunRequest { Input = "run", PermissionPolicy = PermissionPolicy.FullAccess },
            output);

        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Equal(AgentStatus.Aborted, result.Status);
        Assert.True(output.Failed);

        await storage.DeleteSessionAsync(result.SessionId!);
    }

    private sealed class BrokenPipeTextWriter(int failOnWriteNumber) : TextWriter
    {
        private int _writeCount;

        public bool Failed { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override async Task WriteLineAsync(string? value)
        {
            if (Interlocked.Increment(ref _writeCount) == failOnWriteNumber)
            {
                Failed = true;
                await Task.Yield();
                throw new IOException("The pipe is broken.");
            }

            await base.WriteLineAsync(value);
        }
    }
}
