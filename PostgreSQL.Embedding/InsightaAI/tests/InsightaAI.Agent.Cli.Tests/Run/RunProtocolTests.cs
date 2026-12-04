using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Storage.Todos;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using InsightaAI.Agent.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace InsightaAI.Agent.Cli.Tests;

[Collection("Run telemetry")]
public sealed class RunProtocolTests
{
    // 测试专用项目注册表：固定临时目录，测试只依赖 UpsertAsync 可用，不断言内容
    private static readonly InsightaAI.Agent.Storage.Projects.IProjectStore Projects =
        new InsightaAI.Agent.Storage.Projects.JsonProjectStore(
            Path.Combine(Path.GetTempPath(), "insighta-cli-tests", "projects.json"));

    [Fact]
    public async Task JsonlWriter_Should_Serialize_Existing_AgentEvent_Without_Remapping()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        AgentEvent agentEvent = new AgentLlmStreamEvent
        {
            AgentId = "agent-1",
            StreamEvent = new TextDeltaEvent
            {
                Delta = "hello",
                ContentIndex = 0
            }
        };

        var createdAt = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
        await writer.RunStartedAsync("session-1", "test-model", "mock", "deep", null, createdAt);
        await writer.AgentEventAsync(agentEvent);
        await writer.RunCompletedAsync(
            "session-1",
            new AgentResult
            {
                Status = AgentStatus.Completed,
                Message = InsightaAI.LLM.Models.Message.FromAssistant("hello"),
                Usage = new TokenUsage { InputTokens = 1, OutputTokens = 2 },
                Rounds = 1,
                DurationMs = 12
            },
            ExitCodes.Success);

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        var started = JsonDocument.Parse(lines[0]).RootElement;
        var eventEnvelope = JsonDocument.Parse(lines[1]).RootElement;
        var completed = JsonDocument.Parse(lines[2]).RootElement;

        Assert.Equal("run.started", started.GetProperty("type").GetString());
        Assert.Equal(createdAt.ToString("O"), started.GetProperty("createdAt").GetString());
        Assert.Equal("test-model", started.GetProperty("model").GetString());
        Assert.Equal("mock", started.GetProperty("provider").GetString());
        Assert.Equal("deep", started.GetProperty("thinking").GetString());
        Assert.Equal("agent.event", eventEnvelope.GetProperty("type").GetString());
        var payload = eventEnvelope.GetProperty("event");
        Assert.Equal("agentLlmStream", payload.GetProperty("$type").GetString());
        Assert.Equal("llmStream", payload.GetProperty("type").GetString());
        Assert.Equal("textDelta", payload.GetProperty("streamEvent").GetProperty("$type").GetString());
        Assert.Equal("hello", payload.GetProperty("streamEvent").GetProperty("delta").GetString());
        Assert.Equal("run.completed", completed.GetProperty("type").GetString());
        Assert.Equal("completed", completed.GetProperty("result").GetProperty("status").GetString());
    }

    [Fact]
    public async Task JsonlWriter_Should_Serialize_ContextCompacted_With_Metrics()
    {
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        AgentEvent agentEvent = new AgentContextCompactedEvent
        {
            AgentId = "agent-1",
            Strategy = "micro",
            PreCompactTokens = 30000,
            PostCompactTokens = 12000,
            PreCompactMessages = 40,
            PostCompactMessages = 18
        };

        await writer.AgentEventAsync(agentEvent);

        var line = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0];
        var envelope = JsonDocument.Parse(line).RootElement;
        Assert.Equal("agent.event", envelope.GetProperty("type").GetString());
        var payload = envelope.GetProperty("event");
        Assert.Equal("agentContextCompacted", payload.GetProperty("$type").GetString());
        Assert.Equal("micro", payload.GetProperty("strategy").GetString());
        Assert.Equal(30000, payload.GetProperty("preCompactTokens").GetInt32());
        Assert.Equal(12000, payload.GetProperty("postCompactTokens").GetInt32());
        Assert.Equal(40, payload.GetProperty("preCompactMessages").GetInt32());
        Assert.Equal(18, payload.GetProperty("postCompactMessages").GetInt32());
    }

    [Fact]
    public async Task JsonlWriter_Should_Serialize_TodoStatus_As_Protocol_Snake_Case()
    {
        // #35 桌面验收实证回归：run 协议全局 JsonStringEnumConverter(CamelCase) 曾把
        // AgentTodosChangedEvent 的 status 写成 camelCase（inProgress），desktop
        // extractTodos 只认协议 snake_case，in_progress 行被整条丢弃（实时面板少一条、
        // 与读盘恢复不一致）。TodoStatusJsonConverter 必须在 options 列表内先于
        // JsonStringEnumConverter 注册（先注册者先认领）。
        using var stringWriter = new StringWriter();
        var writer = new RunJsonlWriter(stringWriter);
        AgentEvent agentEvent = new AgentTodosChangedEvent
        {
            AgentId = "agent-1",
            Todos =
            [
                new TodoItem { Content = "读取文件", Status = TodoStatus.InProgress },
                new TodoItem { Content = "构建验证", Status = TodoStatus.Completed },
                new TodoItem { Content = "待办", Status = TodoStatus.Pending },
            ],
            ToolCallId = "call_1",
        };

        await writer.RunStartedAsync("session-1", "test-model", "mock", "deep", null, DateTime.UtcNow);
        await writer.AgentEventAsync(agentEvent);

        var lines = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var json = lines.Single(l => l.Contains("todosChanged", StringComparison.Ordinal));
        Assert.Contains("\"status\":\"in_progress\"", json);
        Assert.Contains("\"status\":\"completed\"", json);
        Assert.Contains("\"status\":\"pending\"", json);
        Assert.DoesNotContain("inProgress", json);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunApplication_Should_Run_One_Turn_And_Emit_Existing_AgentEvents(bool useToolAndTelemetry)
    {
        var root = Path.Combine(Path.GetTempPath(), "insighta-run-protocol-tests", Guid.NewGuid().ToString("N"));
        var storage = TestSessionStorage.CreateManager(root);
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "run completed",
            shortCircuitTitleRequests: true,
            firstResponseToolCalls: useToolAndTelemetry
                ? [new ToolCallBlock { Id = "clock-call", Name = "whereami", Arguments = JsonSerializer.SerializeToElement(new { }) }]
                : null);
        var agentFactory = new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory());
        var config = new CliConfig
        {
            PrimaryModel = "mock/test-model",
            ParallelToolExecution = false
        };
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
            useToolAndTelemetry ? new TelemetryAgentFactory(agentFactory) : agentFactory,
            new InsightaAI.LLM.LlmClientFactory(),
            config,
            auth,
            (_, _) => llm);
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest { Input = "say hello", PermissionPolicy = PermissionPolicy.FullAccess }, output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.NotNull(result.SessionId);
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var types = lines.Select(line => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString()).ToArray();

        Assert.Equal("run.started", types[0]);
        Assert.Equal("run.completed", types[^1]);
        Assert.Contains("agent.event", types);
        var agentPayloads = lines
            .Where(line => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString() == "agent.event")
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("event").GetProperty("$type").GetString())
            .ToArray();
        Assert.Contains("agentTurnStart", agentPayloads);
        Assert.Contains("agentRoundStart", agentPayloads);
        Assert.Contains("agentLlmStream", agentPayloads);
        Assert.Contains("agentRoundEnd", agentPayloads);
        Assert.Contains("agentTurnEnd", agentPayloads);
        if (useToolAndTelemetry)
        {
            Assert.Contains("agentToolStart", agentPayloads);
            Assert.Contains("agentToolEnd", agentPayloads);
            Assert.Equal(2, agentPayloads.Count(type => type == "agentRoundStart"));
            Assert.Equal(2, JsonDocument.Parse(lines[^1]).RootElement
                .GetProperty("result").GetProperty("rounds").GetInt32());
        }
        else
            Assert.DoesNotContain("agentToolStart", agentPayloads);

        await storage.DeleteSessionAsync(result.SessionId!);
    }

    [Fact]
    public async Task RunApplication_Should_Use_Profile_Allowed_Tools()
    {
        var root = Path.Combine(Path.GetTempPath(), "insighta-run-profile-tests", Guid.NewGuid().ToString("N"));
        var storage = TestSessionStorage.CreateManager(root);
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new RecordingLlmClient();
        var agentFactory = new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory());
        var config = new CliConfig
        {
            PrimaryModel = "mock/test-model",
            ParallelToolExecution = false
        };
        config.Models["mock/test-model"] = new ModelEntry
        {
            ModelId = "test-model",
            MaxTokens = 128,
            ContextWindow = 32768
        };
        var auth = new AuthConfig();
        auth.Providers["mock"] = new ProviderEntry();
        var profile = new InsightaSubagentDefinition
        {
            Id = "runner",
            Name = "Runner",
            ToolNames = ["read_file"]
        };

        var application = new RunApplication(
            storage,
            Projects,
            agentFactory,
            new InsightaAI.LLM.LlmClientFactory(),
            config,
            auth,
            (_, _) => llm,
            (profileId, _) => ValueTask.FromResult<SubagentDefinition?>(
                string.Equals(profileId, "runner") ? profile : null));
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest
        {
            Input = "run profile",
            ProfileId = "runner",
            AllowedToolNames = ["read_file"]
        }, output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var agentRequest = Assert.Single(llm.StreamingRequests);
        var toolNames = agentRequest.Tools.Select(tool => tool.Name).ToArray();
        Assert.Single(toolNames, "read_file");
        Assert.DoesNotContain("delegate", toolNames);
        Assert.DoesNotContain("bash", toolNames);
        await storage.DeleteSessionAsync(result.SessionId!);
    }

    [Fact]
    public async Task RunApplication_Should_Reject_AllowedTools_Without_Profile()
    {
        var storage = TestSessionStorage.CreateManager(Path.Combine(Path.GetTempPath(), "insighta-run-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(shortCircuitTitleRequests: true);
        var application = new RunApplication(storage, Projects, new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()), new InsightaAI.LLM.LlmClientFactory(), CreateConfig(), CreateAuth(), (_, _) => llm);
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest
        {
            Input = "run",
            AllowedToolNames = ["read_file"]
        }, output);

        Assert.Equal(ExitCodes.Failed, result.ExitCode);
        var failed = JsonDocument.Parse(output.ToString()).RootElement;
        Assert.Equal("run.failed", failed.GetProperty("type").GetString());
        Assert.Equal("--allowed-tools requires --profile.", failed.GetProperty("error").GetString());
        Assert.Empty(await storage.GetSessionsAsync());
    }

    [Fact]
    public async Task RunApplication_Should_Reject_Tools_Not_Allowed_By_Profile()
    {
        var storage = TestSessionStorage.CreateManager(Path.Combine(Path.GetTempPath(), "insighta-run-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(shortCircuitTitleRequests: true);
        var profile = new InsightaSubagentDefinition { Id = "runner", Name = "Runner", ToolNames = ["read_file"] };
        var application = new RunApplication(
            storage, Projects, new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()), new InsightaAI.LLM.LlmClientFactory(), CreateConfig(), CreateAuth(), (_, _) => llm,
            (profileId, _) => ValueTask.FromResult<SubagentDefinition?>(profileId == "runner" ? profile : null));
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest
        {
            Input = "run",
            ProfileId = "runner",
            AllowedToolNames = ["grep"]
        }, output);

        Assert.Equal(ExitCodes.Failed, result.ExitCode);
        var failed = JsonDocument.Parse(output.ToString()).RootElement;
        Assert.Equal("run.failed", failed.GetProperty("type").GetString());
        Assert.Contains("'grep'", failed.GetProperty("error").GetString());
        Assert.Empty(await storage.GetSessionsAsync());
    }

    [Theory]
    [InlineData(ReasoningPreference.Deep)]
    [InlineData(ReasoningPreference.Off)]
    public async Task RunApplication_Should_Pass_Thinking_To_Llm_Request(ReasoningPreference thinking)
    {
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-thinking-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "run completed", shortCircuitTitleRequests: true);
        var application = new RunApplication(
            storage,
            Projects,
            new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            CreateConfig(),
            CreateAuth(),
            (_, _) => llm);
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(
            new RunRequest { Input = "say hello", Thinking = thinking, PermissionPolicy = PermissionPolicy.FullAccess }, output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        // [0] may be the title request; the main turn is the first non-title request.
        Assert.Equal(thinking, MainTurnRequest(llm.Requests).ReasoningPreference);
        // run.started exposes the effective preference so the host UI can mirror it.
        Assert.Equal(
            thinking.ToString().ToLowerInvariant(),
            FirstEnvelope(output.ToString()).GetProperty("thinking").GetString());
    }

    [Fact]
    public async Task RunApplication_Should_Keep_Model_Default_When_Thinking_Omitted()
    {
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-thinking-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "run completed", shortCircuitTitleRequests: true);
        var application = new RunApplication(
            storage,
            Projects,
            new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            CreateConfig(),
            CreateAuth(),
            (_, _) => llm);
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest { Input = "say hello", PermissionPolicy = PermissionPolicy.FullAccess }, output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal(ReasoningPreference.Default, MainTurnRequest(llm.Requests).ReasoningPreference);
        // No --thinking and no session override: run.started normalizes to "default".
        Assert.Equal("default", FirstEnvelope(output.ToString()).GetProperty("thinking").GetString());
    }

    [Fact]
    public async Task RunApplication_Should_Generate_Title_For_New_Session()
    {
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-title-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "run completed", shortCircuitTitleRequests: true);
        var application = new RunApplication(
            storage,
            Projects,
            new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            CreateConfig(),
            CreateAuth(),
            (_, _) => llm);
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest { Input = "say hello", PermissionPolicy = PermissionPolicy.FullAccess }, output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal(1, CountTitleRequests(llm.Requests));
        var session = await storage.GetMainSessionAsync(result.SessionId!);
        Assert.False(string.IsNullOrWhiteSpace(session!.Title));
    }

    [Fact]
    public async Task RunApplication_Should_Not_Regenerate_Title_When_Already_Set()
    {
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-title-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "run completed", shortCircuitTitleRequests: true);
        var application = new RunApplication(
            storage,
            Projects,
            new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            CreateConfig(),
            CreateAuth(),
            (_, _) => llm);
        using var output = new StringWriter();

        var first = await application.ExecuteAsync(new RunRequest { Input = "say hello", PermissionPolicy = PermissionPolicy.FullAccess }, output);
        await storage.UpdateSessionTitleAsync(first.SessionId!, "Existing title");
        var titleRequestsAfterFirstRun = CountTitleRequests(llm.Requests);

        await application.ExecuteAsync(
            new RunRequest { Input = "again", SessionId = first.SessionId, PermissionPolicy = PermissionPolicy.FullAccess }, output);

        var session = await storage.GetMainSessionAsync(first.SessionId!);
        Assert.Equal("Existing title", session!.Title);
        Assert.Equal(titleRequestsAfterFirstRun, CountTitleRequests(llm.Requests));
    }

    [Fact]
    public async Task RunApplication_Should_Create_LlmClient_From_Resolved_Primary_Model()
    {
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-thinking-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "run completed", shortCircuitTitleRequests: true);

        // 第二个 provider 的模型作为会话 overrides 的 primary：客户端必须按它创建，而非全局主模型
        var config = CreateConfig();
        config.Models["other/other-model"] = new ModelEntry { ModelId = "other-model", MaxTokens = 128, ContextWindow = 32768 };
        var auth = CreateAuth();
        auth.Providers["other"] = new ProviderEntry();

        var requestedRefs = new List<string?>();
        var application = new RunApplication(
            storage,
            Projects,
            new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            config,
            auth,
            (_, modelRef) => { requestedRefs.Add(modelRef); return llm; });
        using var output = new StringWriter();

        var record = await storage.CreateSessionAsync(
            "other-model",
            "other",
            modelOverrides: new InsightaAI.Agent.Models.ModelSelectionSet
            {
                Primary = new InsightaAI.Agent.Models.ModelSelection { Model = "other/other-model" }
            });

        var result = await application.ExecuteAsync(
            new RunRequest { Input = "say hello", SessionId = record.Id, PermissionPolicy = PermissionPolicy.FullAccess }, output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        // 主 LLM、SummaryService、标题生成各自建客户端，但必须全部同源于解析出的 primary
        Assert.NotEmpty(requestedRefs);
        Assert.All(requestedRefs, modelRef => Assert.Equal("other/other-model", modelRef));
        await storage.DeleteSessionAsync(record.Id);
    }

    [Fact]
    public async Task RunApplication_Should_Reject_Default_Policy_With_Profile()
    {
        // D2：profile 隐含 FullAccess（静态预授权），只有显式 Default + profile 才冲突。
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-profile-policy-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(shortCircuitTitleRequests: true);
        var profile = new InsightaSubagentDefinition { Id = "runner", Name = "Runner", ToolNames = ["read_file"] };
        var application = new RunApplication(
            storage, Projects, new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()), new InsightaAI.LLM.LlmClientFactory(), CreateConfig(), CreateAuth(), (_, _) => llm,
            (profileId, _) => ValueTask.FromResult<SubagentDefinition?>(profileId == "runner" ? profile : null));
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest
        {
            Input = "run",
            ProfileId = "runner",
            PermissionPolicy = PermissionPolicy.Default
        }, output);

        Assert.Equal(ExitCodes.Failed, result.ExitCode);
        var failed = JsonDocument.Parse(output.ToString()).RootElement;
        Assert.Equal("run.failed", failed.GetProperty("type").GetString());
        Assert.Contains("cannot be combined with --profile", failed.GetProperty("error").GetString());
        Assert.Empty(await storage.GetSessionsAsync());
    }

    [Fact]
    public async Task RunApplication_Should_Register_NoOp_Ask_User_For_Profile_Descriptor()
    {
        // D6（设计 §2 矩阵）：profile 恒 FullAccess；descriptor 白名单若列 ask_user，
        // 以 no-op ask 呈现（否则 CreateProfileToolRegistry 会因池中无 ask_user 直接报错），
        // 且 FullAccess 无阻塞等待点，run 无宿主也能跑完。
        var root = Path.Combine(Path.GetTempPath(), "insighta-run-profile-ask-tests", Guid.NewGuid().ToString("N"));
        var storage = TestSessionStorage.CreateManager(root);
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new RecordingLlmClient();
        var agentFactory = new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory());
        var profile = new InsightaSubagentDefinition
        {
            Id = "asker",
            Name = "Asker",
            ToolNames = ["ask_user"]
        };

        var application = new RunApplication(
            storage,
            Projects,
            agentFactory,
            new InsightaAI.LLM.LlmClientFactory(),
            CreateConfig(),
            CreateAuth(),
            (_, _) => llm,
            (profileId, _) => ValueTask.FromResult<SubagentDefinition?>(
                string.Equals(profileId, "asker") ? profile : null));
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest
        {
            Input = "run profile",
            ProfileId = "asker"
        }, output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var agentRequest = Assert.Single(llm.StreamingRequests);
        Assert.Contains("ask_user", agentRequest.Tools.Select(tool => tool.Name));
        await storage.DeleteSessionAsync(result.SessionId!);
    }

    [Fact]
    public void LacksApprovalHost_Should_Fail_Fast_Only_For_Default_Without_Stdin_Host()
    {
        // D4：只有 Default 且 stdin 上没有审批宿主时才快速失败；
        // 显式 stdin reader（测试）与重定向输入（真实宿主）都算宿主，FullAccess 从不依赖 stdin。
        Assert.True(RunApplication.LacksApprovalHost(PermissionPolicy.Default, stdinHostAttached: false));
        Assert.False(RunApplication.LacksApprovalHost(PermissionPolicy.Default, stdinHostAttached: true));
        Assert.False(RunApplication.LacksApprovalHost(PermissionPolicy.FullAccess, stdinHostAttached: false));
    }

    [Fact]
    public async Task RunApplication_Should_Cancel_With_Exit_130_When_Stdin_Reaches_Eof()
    {
        // #51 sibling defect lock: stdin EOF (the approval host stopped writing) must
        // cancel the whole run — exit 130 + run.cancelled — instead of letting the agent
        // loop keep going while every approval fails closed. An always-tool-calling LLM
        // guarantees the run never finishes naturally, so the only way out is the
        // EOF-triggered cancellation; with a broken mechanism this test would hang on
        // ten-minute fail-closed timeouts rather than pass vacuously.
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-eof-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(
            shortCircuitTitleRequests: true,
            alwaysToolCalls: [new ToolCallBlock
            {
                Id = "gate-1",
                Name = "read_file",
                Arguments = JsonSerializer.SerializeToElement(new { path = "anything.txt" })
            }]);
        var application = new RunApplication(
            storage,
            Projects,
            new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            CreateConfig(),
            CreateAuth(),
            (_, _) => llm);
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(
            new RunRequest { Input = "run", PermissionPolicy = PermissionPolicy.Default },
            output,
            stdin: new StringReader(string.Empty));

        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var last = JsonDocument.Parse(lines[^1]).RootElement;
        Assert.Equal("run.cancelled", last.GetProperty("type").GetString());
        Assert.Equal("aborted", last.GetProperty("status").GetString());
        Assert.Equal(ExitCodes.Cancelled, last.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task RunApplication_Should_Skip_Approvals_On_Resume_After_AllowAlways()
    {
        // Session-level permission persistence over the run channel (d71205c): run1
        // answers allowAlways for a gated tool, the decision lands in the session's
        // permissions.json, and run2 (resume via SessionId) executes the tool with zero
        // permission.request frames. The stdin reader holds the pipe open (never EOFs)
        // so run completion is deterministic rather than racing the EOF cancellation.
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-allowalways-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var run1Llm = new MockLlmClient(
            response: "done",
            shortCircuitTitleRequests: true,
            firstResponseToolCalls: [new ToolCallBlock
            {
                Id = "gate-1",
                Name = "read_file",
                Arguments = JsonSerializer.SerializeToElement(new { path = "missing.txt" })
            }]);
        var run2Llm = new MockLlmClient(
            response: "done",
            shortCircuitTitleRequests: true,
            firstResponseToolCalls: [new ToolCallBlock
            {
                Id = "gate-2",
                Name = "read_file",
                Arguments = JsonSerializer.SerializeToElement(new { path = "missing.txt" })
            }]);
        var application = new RunApplication(
            storage,
            Projects,
            new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            CreateConfig(),
            CreateAuth(),
            (_, _) => run1Llm);
        using var output1 = new StringWriter();
        using var pipe1 = new CancellationTokenSource();
        using var pipe2 = new CancellationTokenSource();
        string? sessionId = null;

        try
        {
            var first = await application.ExecuteAsync(
                new RunRequest { Input = "run once", PermissionPolicy = PermissionPolicy.Default },
                output1,
                stdin: new AnsweringReader(output1, pipe1.Token));

            Assert.Equal(ExitCodes.Success, first.ExitCode);
            sessionId = first.SessionId;
            var lines1 = output1.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Single(lines1, line =>
                JsonDocument.Parse(line).RootElement.GetProperty("type").GetString() == "permission.request");

            // The AllowAlways decision must be on disk before the resume run starts.
            var permissionsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".insighta", "sessions", sessionId!, "permissions.json");
            for (var i = 0; !File.Exists(permissionsPath) && i < 50; i++)
                await Task.Delay(100);
            Assert.True(File.Exists(permissionsPath), "allowAlways decision was not persisted to permissions.json.");

            var run2Application = new RunApplication(
                storage,
                Projects,
                new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
                new InsightaAI.LLM.LlmClientFactory(),
                CreateConfig(),
                CreateAuth(),
                (_, _) => run2Llm);
            using var output2 = new StringWriter();

            var second = await run2Application.ExecuteAsync(
                new RunRequest { Input = "run again", SessionId = sessionId, PermissionPolicy = PermissionPolicy.Default },
                output2,
                stdin: new AnsweringReader(output2, pipe2.Token, answer: false));

            Assert.Equal(ExitCodes.Success, second.ExitCode);
            var lines2 = output2.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.DoesNotContain(lines2, line =>
                JsonDocument.Parse(line).RootElement.GetProperty("type").GetString() == "permission.request");
            // The gated tool actually executed (error result for the missing file is fine) —
            // zero approval frames plus a real execution is the seeded-authority contract.
            var toolPayloads = lines2
                .Where(line => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString() == "agent.event")
                .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("event").GetProperty("$type").GetString())
                .ToArray();
            Assert.Contains("agentToolStart", toolPayloads);
            Assert.Contains("agentToolEnd", toolPayloads);
        }
        finally
        {
            // Wake the parked AnsweringReader tasks before disposal (an infinite
            // Task.Delay registered on a disposed CTS never completes otherwise).
            pipe1.Cancel();
            pipe2.Cancel();
            if (sessionId is not null)
            {
                var sessionDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".insighta", "sessions", sessionId);
                try
                {
                    if (Directory.Exists(sessionDir))
                        Directory.Delete(sessionDir, recursive: true);
                }
                catch (IOException)
                {
                    // Cleanup must never mask the test's original failure.
                }
            }
        }
    }

    /// <summary>
    /// Stdin stand-in for IPC-mode runs: waits until a permission.request envelope shows
    /// up on the run's stdout, then answers it (allowAlways). Afterwards it holds the
    /// pipe open forever — a premature EOF would cancel the run mid-flight (#51) and
    /// turn completion into a race. Released by disposing the done token.
    /// </summary>
    private sealed class AnsweringReader(StringWriter output, CancellationToken done, bool answer = true) : TextReader
    {
        private bool _answered;

        public override int Peek() => -1;

        public override int Read() => -1;

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (_answered || !answer)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, done);
                return null;
            }

            _answered = true;
            var id = await WaitForPermissionRequestIdAsync();
            return "{\"type\":\"permission.response\",\"id\":\"" + id + "\",\"decision\":\"allowAlways\"}";
        }

        private async Task<string> WaitForPermissionRequestIdAsync()
        {
            for (var i = 0; i < 500; i++)
            {
                try
                {
                    foreach (var line in output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
                    {
                        try
                        {
                            var envelope = JsonDocument.Parse(line).RootElement;
                            if (envelope.GetProperty("type").GetString() == "permission.request")
                                return envelope.GetProperty("id").GetString()!;
                        }
                        catch (JsonException)
                        {
                            // A partially flushed line; keep polling until it completes.
                        }
                    }
                }
                catch (Exception ex) when (ex is IndexOutOfRangeException or NullReferenceException or ArgumentOutOfRangeException)
                {
                    // StringWriter appends concurrently from the writer thread and
                    // StringBuilder has no internal locking: a chunk-walk collision can
                    // throw from inside ToString(). Torn reads are benign - keep polling.
                }

                await Task.Delay(20);
            }

            throw new TimeoutException("permission.request never appeared on stdout.");
        }
    }

    private static int CountTitleRequests(IReadOnlyList<LlmRequest> requests) =>
        requests.Count(IsTitleRequest);

    private static bool IsTitleRequest(LlmRequest request) =>
        request.Messages.Any(message =>
            message.Content.Any(block => block is TextBlock { Text: not null } text &&
                text.Text.Contains("<initial-user-message>", StringComparison.Ordinal)));

    /// <summary>The main-turn request, skipping auxiliary calls (title generation, summaries).</summary>
    private static LlmRequest MainTurnRequest(IReadOnlyList<LlmRequest> requests) =>
        requests.First(request => !IsTitleRequest(request));

    /// <summary>Parses the first JSONL envelope — always <c>run.started</c> on a successful run.</summary>
    private static JsonElement FirstEnvelope(string stdout) =>
        JsonDocument.Parse(stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0]).RootElement;

    [Fact]
    public async Task RunStarted_Should_Carry_Timestamp_And_Session_Title()
    {
        var storage = TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-run-thinking-tests", Guid.NewGuid().ToString("N")));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "run completed", shortCircuitTitleRequests: true);
        var application = new RunApplication(
            storage,
            Projects,
            new AgentFactory(storage, loggerFactory, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            CreateConfig(),
            CreateAuth(),
            (_, _) => llm);
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest { Input = "say hello", PermissionPolicy = PermissionPolicy.FullAccess }, output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var started = JsonDocument.Parse(lines[0]).RootElement;
        Assert.Equal("run.started", started.GetProperty("type").GetString());
        // Title generation runs before the main turn, so a fresh run already carries its name.
        Assert.False(string.IsNullOrWhiteSpace(started.GetProperty("title").GetString()));
        var timestamp = DateTime.Parse(started.GetProperty("timestamp").GetString()!);
        Assert.True(timestamp > DateTime.UtcNow.AddMinutes(-1), "timestamp should be a recent UTC instant.");

        // A resumed run surfaces the stored session title for the host session card.
        await storage.UpdateSessionTitleAsync(result.SessionId!, "Renamed session");
        using var resumedOutput = new StringWriter();
        await application.ExecuteAsync(
            new RunRequest { Input = "again", SessionId = result.SessionId, PermissionPolicy = PermissionPolicy.FullAccess }, resumedOutput);

        var resumedStarted = JsonDocument.Parse(resumedOutput.ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0]).RootElement;
        Assert.Equal("Renamed session", resumedStarted.GetProperty("title").GetString());
    }

    private static CliConfig CreateConfig()
    {
        var config = new CliConfig { PrimaryModel = "mock/test-model", ParallelToolExecution = false };
        config.Models["mock/test-model"] = new ModelEntry { ModelId = "test-model", MaxTokens = 128, ContextWindow = 32768 };
        return config;
    }

    private static AuthConfig CreateAuth()
    {
        var auth = new AuthConfig();
        auth.Providers["mock"] = new ProviderEntry();
        return auth;
    }

    private sealed class TelemetryAgentFactory(IAgentFactory inner) : IAgentFactory
    {
        public async Task<Agent> CreateAsync(AgentCreationOptions options, CancellationToken cancellationToken = default)
        {
            var agent = await inner.CreateAsync(options, cancellationToken);
            var hook = new AgentEventTelemetryHook();
            hook.SetSessionContext("cli-agent", "test", options.Model.ModelId, options.SessionId!);
            agent.AddAgentHook(hook);
            return agent;
        }
    }

    private sealed class RecordingLlmClient : InsightaAI.LLM.Abstractions.ILlmClient
    {
        public List<LlmRequest> StreamingRequests { get; } = [];
        public string AdapterName => "recording";
        public bool SupportsReasoning => false;

        public void Dispose()
        {
        }

        public LLM.Abstractions.LlmStream Streaming(LlmRequest request)
        {
            StreamingRequests.Add(request);
            return new MockLlmStream("profile completed");
        }

        public Task<LlmResponse> CompleteAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("This test expects the Agent to stream.");
        }
    }
}
