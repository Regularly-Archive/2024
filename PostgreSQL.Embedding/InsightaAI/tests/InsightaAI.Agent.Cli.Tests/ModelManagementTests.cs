using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Tests.Shared;
using System.CommandLine;
using System.Text.Json;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// 模型管理增强测试：legacy 三键迁移、ModelEntry 能力/开关语义、copy-on-create 快照规则。
/// </summary>
public class ModelManagementTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;
    private readonly string _modelsPath;

    public ModelManagementTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "insighta-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
        _modelsPath = Path.Combine(_dir, "models.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    // ---- legacy 三键迁移（MigrateModelDefaultsIfNeeded）----

    [Fact]
    public void LoadFrom_MigratesLegacyModelKeysIntoModelDefaults()
    {
        File.WriteAllText(_configPath, """
            {
              "primary_model": "anthropic/claude-sonnet",
              "secondary_model": "openai/gpt-4o-mini",
              "vision_model": "zhipu/glm-flash"
            }
            """);

        var loaded = CliConfig.LoadFrom(_configPath, _modelsPath);

        Assert.Equal("anthropic/claude-sonnet", loaded.ModelDefaults.Primary.Model);
        Assert.Equal("openai/gpt-4o-mini", loaded.ModelDefaults.Secondary.Model);
        Assert.Equal("zhipu/glm-flash", loaded.ModelDefaults.Vision.Model);

        // 旧键迁入后不再写出
        var configJson = File.ReadAllText(_configPath);
        Assert.DoesNotContain("\"primary_model\"", configJson);
        Assert.DoesNotContain("\"secondary_model\"", configJson);
        Assert.DoesNotContain("\"vision_model\"", configJson);
        Assert.Contains("\"model_defaults\"", configJson);
    }

    [Fact]
    public void LoadFrom_Migration_ExistingModelDefaultsWin()
    {
        // 新旧并存：model_defaults 已设值优先，legacy 值只补空槽
        File.WriteAllText(_configPath, """
            {
              "primary_model": "legacy/old-primary",
              "secondary_model": "legacy/old-secondary",
              "model_defaults": {
                "primary": { "model": "zai/new-primary" }
              }
            }
            """);

        var loaded = CliConfig.LoadFrom(_configPath, _modelsPath);

        Assert.Equal("zai/new-primary", loaded.ModelDefaults.Primary.Model);
        Assert.Equal("legacy/old-secondary", loaded.ModelDefaults.Secondary.Model);
        Assert.Null(loaded.ModelDefaults.Vision.Model);
    }

    [Fact]
    public void LoadFrom_Migration_DoesNotReintroduceInlineModels()
    {
        // 回归锁定：迁移重写 config.json 时不得把内存 models 字典写回（MigrateModelDefaults 的清理与 MigrateModels 对齐）
        File.WriteAllText(_configPath, """
            {
              "language": "zh-CN",
              "models": {
                "anthropic/claude-sonnet": { "model_id": "claude-sonnet-4" }
              },
              "primary_model": "anthropic/claude-sonnet"
            }
            """);

        _ = CliConfig.LoadFrom(_configPath, _modelsPath);

        var configJson = File.ReadAllText(_configPath);
        Assert.DoesNotContain("\"models\"", configJson);
    }

    // ---- ModelEntry 能力/开关语义 ----

    [Fact]
    public void ModelEntry_EnabledAndCapabilities_RoundTrip()
    {
        var config = new CliConfig
        {
            Models =
            {
                ["zai/glm-flash"] = new ModelEntry
                {
                    ModelId = "glm-flash",
                    Enabled = false,
                    Capabilities = ["multimodal", "tools"]
                }
            }
        };
        config.SaveTo(_configPath, _modelsPath);

        var loaded = CliConfig.LoadFrom(_configPath, _modelsPath);
        var entry = loaded.Models["zai/glm-flash"];

        Assert.False(entry.Enabled);
        Assert.NotNull(entry.Capabilities);
        Assert.Contains("multimodal", entry.Capabilities!);
        Assert.Contains("tools", entry.Capabilities!);
    }

    [Fact]
    public void ModelEntry_EnabledDefaultsTrue_AndAlwaysWritesToDisk()
    {
        // 旧 models.json 无 enabled 字段 = 可用；enabled 始终写出（false 状态必须持久化，不能省略）
        var entry = new ModelEntry { ModelId = "m" };
        Assert.True(entry.Enabled);
        Assert.Null(entry.Capabilities);

        var config = new CliConfig { Models = { ["p/m"] = entry } };
        config.SaveTo(_configPath, _modelsPath);

        var modelsJson = File.ReadAllText(_modelsPath);
        Assert.Contains("\"enabled\"", modelsJson);
        Assert.DoesNotContain("\"capabilities\"", modelsJson);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(new[] { "multimodal" }, true)]
    [InlineData(new[] { "multimodal", "tools" }, true)]
    [InlineData(new[] { "reasoning", "tools" }, false)]
    public void DeclaresMultimodal_ThreeState(string[]? capabilities, bool? expected)
    {
        var entry = new ModelEntry
        {
            ModelId = "m",
            Capabilities = capabilities is null ? null : [.. capabilities]
        };

        Assert.Equal(expected, CliConfig.DeclaresMultimodal(entry));
    }

    // ---- 快照规则（仅 profile 分支：会话锁定 profile 模型；普通 run/chat 新会话不再快照全局默认）----

    [Fact]
    public void BuildInitialModelOverrides_PrimaryKeyOverride()
    {
        // profile 分支：主槽位快照 profile 解析出的模型，而非全局主模型
        var config = new CliConfig { PrimaryModel = "zai/glm-flash" };

        var set = config.BuildInitialModelOverrides("anthropic/claude-sonnet");

        Assert.Equal("anthropic/claude-sonnet", set.Primary.Model);
    }

    // ---- model add --enabled 命令层绑定（回归：缺省曾落盘 false）----

    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "--enabled", "true" }, true)]
    [InlineData(new[] { "--enabled", "false" }, false)]
    public void ModelAddCommand_EnabledBinding_FollowsDesignDefault(string[] extraArgs, bool expected)
    {
        // 设计 §4.1：add 的 --enabled 缺省 true；handler 不执行，只锁 option 绑定层
        var scopeFactory = new ServiceCollection()
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        var command = ConfigCommand.Create(scopeFactory);

        var parseResult = command.Parse(
            $"config model add testprov/test-model --model-id m {string.Join(' ', extraArgs)}");

        var enabledOption = parseResult.CommandResult.Command.Options.OfType<Option<bool>>()
            .First(o => o.Name == "enabled");
        Assert.Equal(expected, parseResult.GetValueForOption(enabledOption));
    }

    // ---- run --thinking 对称落盘（交接 A-1/M2：与 sessions update 写入语义逐字段一致）----

    [Fact]
    public async Task Run_ThinkingOff_PersistsSessionOverride()
    {
        using var harness = CreateRunHarness();

        var result = await harness.Application.ExecuteAsync(
            new RunRequest { Input = "hello", Thinking = ReasoningPreference.Off, PermissionPolicy = PermissionPolicy.FullAccess }, harness.Output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var session = await ChatSession.LoadAsync(harness.Storage, result.SessionId!);
        Assert.NotNull(session);
        Assert.Equal(ReasoningPreference.Off, session!.ModelOverrides?.Primary.Thinking);

        // sessions.jsonl 落盘形态与 sessions update 一致：camelCase "thinking" + 小写档位值
        var indexLine = harness.ReadSessionIndexLine(result.SessionId!);
        using var doc = JsonDocument.Parse(indexLine);
        Assert.Equal("off", doc.RootElement
            .GetProperty("model_overrides").GetProperty("primary").GetProperty("thinking").GetString());
    }

    [Fact]
    public async Task Run_ThinkingDefault_PersistsNoThinkingField()
    {
        using var harness = CreateRunHarness();

        var result = await harness.Application.ExecuteAsync(
            new RunRequest { Input = "hello", Thinking = ReasoningPreference.Default, PermissionPolicy = PermissionPolicy.FullAccess }, harness.Output);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var session = await ChatSession.LoadAsync(harness.Storage, result.SessionId!);
        Assert.NotNull(session);
        // --thinking default 与 sessions update --thinking default 一致（评审 M2）：清除字段，不落 "default" 字符串
        Assert.Null(session!.ModelOverrides?.Primary.Thinking);
        Assert.DoesNotContain("thinking", harness.ReadSessionIndexLine(result.SessionId!));
    }

    [Fact]
    public async Task Run_ResumeWithThinking_UpdatesThenClearsOverride()
    {
        using var harness = CreateRunHarness();

        var first = await harness.Application.ExecuteAsync(
            new RunRequest { Input = "hello", Thinking = ReasoningPreference.Off, PermissionPolicy = PermissionPolicy.FullAccess }, harness.Output);
        await harness.Application.ExecuteAsync(
            new RunRequest { Input = "hello again", SessionId = first.SessionId, Thinking = ReasoningPreference.Balance, PermissionPolicy = PermissionPolicy.FullAccess },
            harness.Output);

        var afterSwitch = await ChatSession.LoadAsync(harness.Storage, first.SessionId!);
        Assert.NotNull(afterSwitch);
        Assert.Equal(ReasoningPreference.Balance, afterSwitch!.ModelOverrides?.Primary.Thinking);

        await harness.Application.ExecuteAsync(
            new RunRequest { Input = "hello again", SessionId = first.SessionId, Thinking = ReasoningPreference.Default, PermissionPolicy = PermissionPolicy.FullAccess },
            harness.Output);

        var afterClear = await ChatSession.LoadAsync(harness.Storage, first.SessionId!);
        Assert.NotNull(afterClear);
        Assert.Null(afterClear!.ModelOverrides?.Primary.Thinking);
    }

    [Fact]
    public async Task Run_ResumeWithoutThinking_KeepsExistingOverride()
    {
        using var harness = CreateRunHarness();

        var first = await harness.Application.ExecuteAsync(
            new RunRequest { Input = "hello", Thinking = ReasoningPreference.Off, PermissionPolicy = PermissionPolicy.FullAccess }, harness.Output);
        await harness.Application.ExecuteAsync(
            new RunRequest { Input = "hello again", SessionId = first.SessionId, PermissionPolicy = PermissionPolicy.FullAccess }, harness.Output);

        var session = await ChatSession.LoadAsync(harness.Storage, first.SessionId!);
        Assert.NotNull(session);
        Assert.Equal(ReasoningPreference.Off, session!.ModelOverrides?.Primary.Thinking);
    }

    private RunHarness CreateRunHarness()
    {
        var root = Path.Combine(Path.GetTempPath(), "insighta-run-thinking-tests", Guid.NewGuid().ToString("N"));
        var storage = TestSessionStorage.CreateManager(root);
        // loggerFactory / llm 不 dispose：随 xUnit 测试进程回收，与 RunProtocolTests 的局部 using 生命周期等效
        var loggerFactory = LoggerFactory.Create(_ => { });
        var llm = new MockLlmClient(response: "run completed", shortCircuitTitleRequests: true);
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
            new InsightaAI.Agent.Storage.Projects.JsonProjectStore(Path.Combine(root, "projects.json")),
            agentFactory,
            new InsightaAI.LLM.LlmClientFactory(),
            config,
            auth,
            (_, _) => llm);
        return new RunHarness(application, storage, new StringWriter(), root);
    }

    // ---- 会话快照 model 口径统一（2026-12-25 元培拍板：sessions.model 存裸 modelId、provider 分列）----

    [Theory]
    [InlineData("glm-5.3-flash", "zhipu", "zhipu/glm-5.3-flash")]       // 统一后新格式：裸 id 拼 provider
    [InlineData("zhipu/glm-5.3-flash", "zhipu", "zhipu/glm-5.3-flash")] // 存量 chat 会话：完整引用原样使用
    [InlineData("zhipu/glm-5.3-flash", "other", "zhipu/glm-5.3-flash")] // 含 '/' 时 provider 列不参与
    public void ToModelReference_HandlesLegacyAndUnifiedFormats(string sessionModel, string provider, string expected)
    {
        Assert.Equal(expected, CliConfig.ToModelReference(sessionModel, provider));
    }

    // 空串边界（pi 二轮 M5）：SessionRecord.Model/Provider 默认 ""，当前创建点均传非空值故不可达，
    // 但 helper 语义仍应确定（产出垃圾 key 由 EnsureModelUsable 报错拦截，而非静默通过）。
    [Theory]
    [InlineData("", "zhipu", "zhipu/")]
    [InlineData("glm-5.3-flash", "", "/glm-5.3-flash")]
    public void ToModelReference_EmptyParts_ProduceDeterministicGarbage(string sessionModel, string provider, string expected)
    {
        Assert.Equal(expected, CliConfig.ToModelReference(sessionModel, provider));
    }

    [Theory]
    [InlineData("zhipu/glm-5.3-flash", "glm-5.3-flash")]
    [InlineData("glm-5.3-flash", "glm-5.3-flash")] // 裸 id 原样（IndexOf=-1 → 从 0 切）
    [InlineData("a/b/c", "b/c")]                    // 与 ParseModelReference 对齐：第一段 provider、其余归 ModelKey
    public void StripProviderPrefix_HandlesLegacyAndUnifiedFormats(string modelRef, string expected)
    {
        Assert.Equal(expected, CliConfig.StripProviderPrefix(modelRef));
    }

    private sealed class RunHarness : IDisposable
    {
        public RunHarness(
            RunApplication application,
            ISessionManager storage,
            StringWriter output,
            string root)
        {
            Application = application;
            Storage = storage;
            Output = output;
            _root = root;
        }

        public RunApplication Application { get; }
        public ISessionManager Storage { get; }
        public StringWriter Output { get; }
        private readonly string _root;

        public string ReadSessionIndexLine(string sessionId)
        {
            var indexPath = Path.Combine(_root, "sessions.jsonl");
            Assert.True(File.Exists(indexPath), $"sessions.jsonl not found at '{indexPath}'.");
            return File.ReadAllLines(indexPath)
                .Single(line => line.Contains(sessionId, StringComparison.Ordinal));
        }

        public void Dispose()
        {
            Output.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
    }
}
