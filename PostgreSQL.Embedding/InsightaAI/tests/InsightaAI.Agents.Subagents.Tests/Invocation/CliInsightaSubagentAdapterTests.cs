using System.Text.Json;
using InsightaAI.Agent;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Storage;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;

namespace InsightaAI.Agents.Subagents.Tests.Invocation;

public sealed class CliInsightaSubagentAdapterTests : IDisposable
{
    private readonly string _storagePath = Path.Combine(Path.GetTempPath(), "insighta-cli-subagent-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task InvokeAsync_NewChildSession_PersistsInvocationAndExcludesDelegate()
    {
        var parentTools = new ToolRegistry().Register(new NamedTool("delegate"));
        var storage = TestSessionStorage.CreateManager(_storagePath);
        var factory = new RecordingAgentFactory();
        var adapter = new CliInsightaSubagentAdapter(factory, storage, CreateLlmFactory());

        var result = await adapter.InvokeAsync(CreateRequest(
            new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer", ToolNames = ["delegate"] },
            CreateTemplate(parentTools)));

        Assert.Equal("child-invocation", result.InvocationId);
        Assert.NotNull(result.SessionId);
        var session = await storage.GetSessionAsync(result.SessionId!);
        Assert.NotNull(session);
        Assert.Equal("parent-session", session!.ParentSessionId);
        Assert.Equal("parent-call", session.ParentInvocationId);
        Assert.Equal("child-invocation", session.InvocationId);
        Assert.NotNull(factory.Options);
        Assert.Null(factory.Options!.ToolRegistry.GetExecutor("delegate"));
    }

    [Fact]
    public async Task InvokeAsync_PassthroughWithChannel_RoutesAskUserThroughParentChannel()
    {
        var factory = new RecordingAgentFactory();
        var adapter = new CliInsightaSubagentAdapter(factory, TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());
        var template = CreateTemplate(new ToolRegistry());
        template.Config.Subagent.Approval = SubagentApprovalPolicy.Passthrough;
        var channel = new RecordingChannel();
        var baseRequest = CreateRequest(
            new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer", ToolNames = ["ask_user"] },
            template);
        var request = baseRequest with
        {
            Context = baseRequest.Context with { HostTemplate = new CliHostTemplate(template, channel) }
        };

        var result = await adapter.InvokeAsync(request);

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        // descriptor 澹版槑鐨?ask_user 缁忕埗閫氶亾閫忎紶锛堣璁?搂4.3锛夛紝涓嶅啀鏄?no-op銆?
        var askUser = factory.Options!.ToolRegistry.GetExecutor("ask_user");
        Assert.NotNull(askUser);
        var answer = await askUser!.ExecuteAsync(
            new Dictionary<string, object> { ["question"] = "Proceed?" },
            new ToolExecutionContext { AgentId = "test-agent", ToolCallId = "call-1" });
        Assert.False(answer.IsError);
        Assert.Equal("channel-answer", answer.Content.OfType<TextBlock>().First().Text);
        Assert.Equal("reviewer", channel.SubagentId);
        Assert.Equal("child-invocation", channel.InvocationId);
        Assert.Equal("Proceed?", channel.Question);
    }

    [Fact]
    public async Task InvokeAsync_PassthroughWithoutChannel_DegradesToSilentNoOpAsk()
    {
        var factory = new RecordingAgentFactory();
        var adapter = new CliInsightaSubagentAdapter(factory, TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());
        var template = CreateTemplate(new ToolRegistry());
        template.Config.Subagent.Approval = SubagentApprovalPolicy.Passthrough;

        // CreateRequest 榛樿涓嶅甫閫氶亾锛圕liHostTemplate.Channel = null锛夆啋 璁捐 搂7 闄嶇骇 Silent銆?
        var result = await adapter.InvokeAsync(CreateRequest(
            new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer", ToolNames = ["ask_user"] },
            template));

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        var askUser = factory.Options!.ToolRegistry.GetExecutor("ask_user");
        Assert.NotNull(askUser);
        var answer = await askUser!.ExecuteAsync(
            new Dictionary<string, object> { ["question"] = "Proceed?" },
            new ToolExecutionContext { AgentId = "test-agent", ToolCallId = "call-1" });
        Assert.False(answer.IsError);
        Assert.Equal(CliAgentRuntime.NoOpAskAnswer, answer.Content.OfType<TextBlock>().First().Text);
    }

    /// <summary>Records passthrough calls for adapter-level wiring assertions (no IPC involved).</summary>
    private sealed class RecordingChannel : ISubagentInteractionChannel
    {
        public string? SubagentId { get; private set; }
        public string? InvocationId { get; private set; }
        public string? Question { get; private set; }

        public IReadOnlyList<string>? ApprovalTargetTools => null;

        public Task<ToolHookResult> RequestApprovalAsync(
            string subagentId, string invocationId, string toolName, string arguments, CancellationToken ct)
        {
            SubagentId = subagentId;
            InvocationId = invocationId;
            return Task.FromResult(ToolHookResult.Allow);
        }

        public Task<string> AskAsync(
            string subagentId, string invocationId, string question, string[]? choices, bool multipleSelect, CancellationToken ct)
        {
            SubagentId = subagentId;
            InvocationId = invocationId;
            Question = question;
            return Task.FromResult("channel-answer");
        }
    }

    [Fact]
    public async Task InvokeAsync_ParentSessionCannotBeReusedAsChildSession()
    {
        var storage = TestSessionStorage.CreateManager(_storagePath);
        var parent = await storage.CreateSessionAsync("test-model", "test-provider", userId: "host-user");
        var adapter = new CliInsightaSubagentAdapter(new RecordingAgentFactory(), storage, CreateLlmFactory());
        var request = CreateRequest(new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" }) with
        {
            Context = new SubagentInvocationContext
            {
                InvocationId = "child-invocation",
                UserId = "host-user",
                SessionId = parent.Id,
                ParentSessionId = parent.Id,
                ParentInvocationId = "parent-call",
                HostTemplate = new CliHostTemplate(CreateTemplate(new ToolRegistry()))
            }
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.InvokeAsync(request));

        Assert.Contains("parent session", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChatSessionLoadAsync_HidesChildSession()
    {
        var storage = TestSessionStorage.CreateManager(_storagePath);
        var parent = await storage.CreateSessionAsync("test-model", "test-provider");
        var child = await storage.CreateSessionAsync(
            "test-model", "test-provider", parentSessionId: parent.Id);

        var loadedParent = await ChatSession.LoadAsync(storage, parent.Id);
        var loadedChild = await ChatSession.LoadAsync(storage, child.Id);

        Assert.NotNull(loadedParent);
        Assert.Null(loadedChild);
    }

    [Fact]
    public async Task InvokeAsync_IntersectsDefinitionAndRequestToolWhitelists()
    {
        var parentTools = new ToolRegistry()
            .Register(new NamedTool("read_file"))
            .Register(new NamedTool("grep"));
        var factory = new RecordingAgentFactory();
        var adapter = new CliInsightaSubagentAdapter(factory, TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());
        var request = CreateRequest(new InsightaSubagentDefinition
        {
            Id = "explorer",
            Name = "Explorer",
            ToolNames = ["read_file", "grep"]
        }, CreateTemplate(parentTools)) with
        { AllowedToolNames = ["grep"] };

        await adapter.InvokeAsync(request);

        Assert.NotNull(factory.Options);
        Assert.Null(factory.Options!.ToolRegistry.GetExecutor("read_file"));
        Assert.NotNull(factory.Options.ToolRegistry.GetExecutor("grep"));
    }

    [Fact]
    public async Task InvokeAsync_Rejects_Requested_Tool_Outside_Definition()
    {
        var storage = TestSessionStorage.CreateManager(_storagePath);
        var adapter = new CliInsightaSubagentAdapter(
            new RecordingAgentFactory(), storage,
            CreateLlmFactory());
        var request = CreateRequest(new InsightaSubagentDefinition
        {
            Id = "explorer",
            Name = "Explorer",
            ToolNames = ["read_file"]
        }, CreateTemplate(new ToolRegistry().Register(new NamedTool("read_file")))) with
        { AllowedToolNames = ["grep"] };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.InvokeAsync(request));

        Assert.Contains("explorer", exception.Message, StringComparison.Ordinal);
        Assert.Contains("grep", exception.Message, StringComparison.Ordinal);
        Assert.Empty(await storage.GetSessionsAsync());
    }

    [Fact]
    public async Task InvokeAsync_EnabledSkillCapability_ExposesSkillTools()
    {
        var hostTools = new ToolRegistry()
            .Register(new NamedTool("activate_skill"))
            .Register(new NamedTool("list_skills"));
        var factory = new RecordingAgentFactory();
        var adapter = new CliInsightaSubagentAdapter(factory, TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());
        var definition = new InsightaSubagentDefinition
        {
            Id = "reviewer",
            Name = "Reviewer",
            Capabilities = new InsightaSubagentCapabilities { EnableSkills = true }
        };

        await adapter.InvokeAsync(CreateRequest(definition, CreateTemplate(hostTools)));

        Assert.NotNull(factory.Options);
        Assert.DoesNotContain("activate_skill", factory.Options!.AgentConfigOverride!.ExcludedToolNames);
        Assert.DoesNotContain("list_skills", factory.Options.AgentConfigOverride.ExcludedToolNames);
        Assert.NotNull(factory.Options.ToolRegistry.GetExecutor("activate_skill"));
        Assert.NotNull(factory.Options.ToolRegistry.GetExecutor("list_skills"));
    }

    [Fact]
    public async Task InvokeAsync_MissingDescriptorTool_IsDroppedByIntersection()
    {
        // 姝ｅ悜鎶曞奖浜ら泦璇箟锛堣璁?搂4锛夛細descriptor 鍒椾簡姹犱腑涓嶅瓨鍦ㄧ殑宸ュ叿 鈫?闈欓粯涓㈠純
        // 鑰岄潪鎶ラ敊锛堝娲炬棌鍚屾満鍒剁粨鏋勬€ф秷澶憋級锛涜秺鐣?allowed-tools 浠嶆樉寮忔姤閿?
        //锛堣 Rejects_Requested_Tool_Outside_Definition锛屽厛浜庡缓瀛愪細璇濆け璐ョ殑涓嶅彉寮忕敱鍏朵繚鐣欙級銆?
        var factory = new RecordingAgentFactory();
        var adapter = new CliInsightaSubagentAdapter(
            factory, TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());
        var definition = new InsightaSubagentDefinition
        {
            Id = "reviewer",
            Name = "Reviewer",
            ToolNames = ["write_file"]
        };

        var result = await adapter.InvokeAsync(CreateRequest(definition));

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.NotNull(factory.Options);
        Assert.Null(factory.Options!.ToolRegistry.GetExecutor("write_file"));
        Assert.Empty(factory.Options.ToolRegistry.GetDefinitions());
    }

    [Fact]
    public async Task InvokeAsync_AlreadyCancelled_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var adapter = new CliInsightaSubagentAdapter(
            new RecordingAgentFactory(), TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.InvokeAsync(
            CreateRequest(new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" }), cancellation.Token));
    }

    [Fact]
    public async Task InvokeAsync_MissingHostTemplate_FailsFast()
    {
        // adapter 鍗曚緥鍖栵紙鍩哄骇璁捐 搂3.0锛夛細per-assembly 妯℃澘蹇呴』闅忚姹備紶閫掞紱
        // 缂哄け鏃跺惎鍔ㄥ嵆鎶ラ敊锛屼笌 InvocationId/UserId 鏍￠獙鍚屾 fail-fast銆?
        var adapter = new CliInsightaSubagentAdapter(
            new RecordingAgentFactory(), TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());

        var request = CreateRequest(new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" }) with
        {
            Context = new SubagentInvocationContext
            {
                InvocationId = "child-invocation",
                UserId = "host-user",
                ParentSessionId = "parent-session",
                ParentInvocationId = "parent-call"
            }
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.InvokeAsync(request));
        Assert.Contains("host template", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_ReportsChildProgressWithoutChangingTheFinalResult()
    {
        var progress = new RecordingProgressReporter();
        var adapter = new CliInsightaSubagentAdapter(
            new RecordingAgentFactory(), TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());

        var result = await adapter.InvokeAsync(CreateRequest(
            new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" }) with
        {
            Progress = progress
        });

        Assert.Equal(SubagentInvocationStatus.Completed, result.Status);
        Assert.Equal("done", result.Output);
        Assert.Contains(progress.Updates, update => update.Kind == SubagentProgressKind.Started);
        Assert.Contains(progress.Updates, update =>
            update.Kind == SubagentProgressKind.Output && update.Text == "done");
    }

    [Fact]
    public async Task InvokeAsync_ForwardsChildToolOutputStream()
    {
        var toolCall = new ToolCallBlock
        {
            Id = "child-tool-call",
            Name = "report_progress",
            Arguments = JsonSerializer.SerializeToElement(new { })
        };
        var llmClient = new MockLlmClient(
            firstResponseToolCalls: [toolCall],
            secondResponse: "done");
        var factory = new RecordingAgentFactory(llmClient);
        var progress = new RecordingProgressReporter();
        var template = CreateTemplate(new ToolRegistry().Register(new ProgressReportingTool()));
        var adapter = new CliInsightaSubagentAdapter(
            factory,
            TestSessionStorage.CreateManager(_storagePath),
            CreateLlmFactory());

        await adapter.InvokeAsync(CreateRequest(new InsightaSubagentDefinition
        {
            Id = "reviewer",
            Name = "Reviewer",
            ToolNames = ["report_progress"]
        }, template) with
        { Progress = progress });

        Assert.Contains(progress.Updates, update =>
            update.Kind == SubagentProgressKind.Output &&
            update.Text == "child stderr" &&
            update.Stream == SubagentOutputStream.Stderr);
    }

    [Fact]
    public async Task InvokeAsync_NullToolNames_TreatsItAsAnEmptyWhitelist()
    {
        var factory = new RecordingAgentFactory();
        var adapter = new CliInsightaSubagentAdapter(
            factory, TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());

        await adapter.InvokeAsync(CreateRequest(new InsightaSubagentDefinition
        {
            Id = "reviewer",
            Name = "Reviewer",
            ToolNames = null!
        }));

        Assert.NotNull(factory.Options);
        Assert.Empty(factory.Options!.ToolRegistry.GetDefinitions());
    }

    [Fact]
    public async Task InvokeAsync_WithoutModel_UsesConfiguredPrimaryModelRatherThanParentSwitchedModel()
    {
        var config = CreateConfig();
        config.Models["test/reviewer"] = new ModelEntry { ModelId = "reviewer-model", MaxTokens = 64, ContextWindow = 2048 };
        var template = CreateTemplate(new ToolRegistry(), config) with
        {
            Model = config.Models["test/reviewer"],
            LlmClient = new MockLlmClient(response: "parent switched model")
        };
        var factory = new RecordingAgentFactory();
        var adapter = new CliInsightaSubagentAdapter(factory, TestSessionStorage.CreateManager(_storagePath), CreateLlmFactory());

        await adapter.InvokeAsync(CreateRequest(new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" }, template));

        Assert.NotNull(factory.Options);
        Assert.Equal("primary-model", factory.Options!.Model.ModelId);
        Assert.Equal("primary-model", factory.Options.AgentConfigOverride!.Model);
    }

    [Fact]
    public async Task InvokeAsync_WithModelReference_UsesThatConfiguredModel()
    {
        var config = CreateConfig();
        config.Models["test/reviewer"] = new ModelEntry { ModelId = "reviewer-model", MaxTokens = 64, ContextWindow = 2048 };
        var factory = new RecordingAgentFactory();
        var storage = TestSessionStorage.CreateManager(_storagePath);
        var adapter = new CliInsightaSubagentAdapter(factory, storage, CreateLlmFactory());

        var result = await adapter.InvokeAsync(CreateRequest(new InsightaSubagentDefinition
        {
            Id = "reviewer",
            Name = "Reviewer",
            Model = "test/reviewer"
        }, CreateTemplate(new ToolRegistry(), config)));

        Assert.NotNull(factory.Options);
        Assert.Equal("reviewer-model", factory.Options!.Model.ModelId);
        Assert.Equal("reviewer-model", factory.Options.AgentConfigOverride!.Model);
        var session = await storage.GetSessionAsync(result.SessionId!);
        Assert.Equal("reviewer-model", session!.Model);
        Assert.Equal("test", session.Provider);
    }

    public void Dispose()
    {
        if (Directory.Exists(_storagePath))
            Directory.Delete(_storagePath, recursive: true);
    }

    private static SubagentInvocationRequest CreateRequest(InsightaSubagentDefinition definition) =>
        CreateRequest(definition, CreateTemplate(new ToolRegistry()));

    private static SubagentInvocationRequest CreateRequest(InsightaSubagentDefinition definition, AgentCreationOptions template) => new()
    {
        Definition = definition,
        Input = "Review the current change.",
        Context = new SubagentInvocationContext
        {
            InvocationId = "child-invocation",
            UserId = "host-user",
            ParentSessionId = "parent-session",
            ParentInvocationId = "parent-call",
            // adapter 鍗曚緥鍖栵紙鍩哄骇璁捐 搂3.0锛夛細per-assembly 妯℃澘闅忚姹備紶閫?
            HostTemplate = new CliHostTemplate(template)
        }
    };

    private static InsightaAI.LLM.LlmClientFactory CreateLlmFactory()
    {
        var factory = new InsightaAI.LLM.LlmClientFactory();
        factory.RegisterAdapter(new InsightaAI.LLM.OpenAI.OpenAIAdapter());
        factory.RegisterAdapter(new InsightaAI.LLM.OpenAI.OpenAIResponseAdapter());
        factory.RegisterAdapter(new InsightaAI.LLM.Anthropic.AnthropicAdapter());
        factory.RegisterAdapter(new InsightaAI.LLM.Gemini.GeminiAdapter());
        return factory;
    }

    private static AgentCreationOptions CreateTemplate(ToolRegistry toolRegistry, CliConfig? config = null) => new()
    {
        Config = config ?? CreateConfig(),
        Auth = CreateAuth(),
        LlmClient = new MockLlmClient(response: "done"),
        Model = new ModelEntry { ModelId = "test-model", MaxTokens = 128, ContextWindow = 4096 },
        ToolRegistry = toolRegistry,
        SkillRegistry = new SkillRegistry(),
        SummaryService = new SummaryService(new SummaryOptions { Model = "test/model", ClientFactory = _ => new MockLlmClient() })
    };

    private static CliConfig CreateConfig() => new()
    {
        PrimaryModel = "test/model",
        Models = new Dictionary<string, ModelEntry>
        {
            ["test/model"] = new() { ModelId = "primary-model", MaxTokens = 128, ContextWindow = 4096 }
        }
    };

    private static AuthConfig CreateAuth() => new()
    {
        Providers = new Dictionary<string, ProviderEntry>
        {
            ["test"] = new() { Adapter = "openai", ApiKey = "test-key" }
        }
    };

    private sealed class RecordingAgentFactory(ILlmClient? llmClient = null) : IAgentFactory
    {
        public AgentCreationOptions? Options { get; private set; }

        public Task<InsightaAI.Agent.Agent> CreateAsync(AgentCreationOptions options, CancellationToken cancellationToken = default)
        {
            Options = options;
            // Mirror AgentFactory's capability enforcement (AgentFactory.cs:96-106). Agent's ctor
            // calls Exclude() and THEN registers skill/mcp/memory tools into the shared registry,
            // so without this merge the double would let switched-off groups leak and the whitelist
            // assertions would measure a toolset production never produces.
            var config = options.AgentConfigOverride!;
            var capabilityExclusions = options.CapabilityOptions.ToExcludedToolNames();
            if (capabilityExclusions.Count > 0)
            {
                config = config with
                {
                    ExcludedToolNames = config.ExcludedToolNames
                        .Concat(capabilityExclusions)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray()
                };
            }
            return Task.FromResult(new InsightaAI.Agent.Agent(
                config,
                llmClient ?? new MockLlmClient(response: "done"),
                options.ToolRegistry,
                options.SkillRegistry));
        }
    }

    private sealed class NamedTool(string name) : ITool
    {
        public string Name { get; } = name;
        public ToolDefinition Definition { get; } = new()
        {
            Name = name,
            Description = name,
            Schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } })
        };

        public Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
        {
            return Task.FromResult(ToolResult.FromText("done"));
        }
    }

    private sealed class ProgressReportingTool : ITool
    {
        public string Name => "report_progress";
        public ToolDefinition Definition { get; } = new()
        {
            Name = "report_progress",
            Description = "Reports stderr progress.",
            Schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } })
        };

        public async Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
        {
            await context.Progress.ReportAsync(new ToolProgressUpdate
            {
                Kind = ToolProgressKind.Output,
                Text = "child stderr",
                Stream = ToolOutputStream.Stderr
            }, context.CancellationToken);
            return ToolResult.FromText("reported");
        }
    }

    private sealed class RecordingProgressReporter : ISubagentProgressReporter
    {
        public List<SubagentProgressUpdate> Updates { get; } = [];

        public ValueTask ReportAsync(SubagentProgressUpdate update, CancellationToken cancellationToken = default)
        {
            Updates.Add(update);
            return ValueTask.CompletedTask;
        }
    }
}
