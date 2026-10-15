using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Models;
using System.CommandLine;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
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

    // ---- copy-on-create 快照规则（BuildInitialModelOverrides）----

    [Fact]
    public void BuildInitialModelOverrides_PrimaryAlwaysSnapshotted()
    {
        var config = new CliConfig { PrimaryModel = "zai/glm-flash" };

        var set = config.BuildInitialModelOverrides();

        Assert.Equal("zai/glm-flash", set.Primary.Model);
    }

    [Fact]
    public void BuildInitialModelOverrides_AssistantSlotsOmitUnset()
    {
        var config = new CliConfig { PrimaryModel = "zai/glm-flash" };

        var set = config.BuildInitialModelOverrides();

        // 辅助槽位全局未配置 → 不落快照（保持 null = 跟随全局）
        Assert.Null(set.Secondary.Model);
        Assert.Null(set.Vision.Model);
    }

    [Fact]
    public void BuildInitialModelOverrides_AssistantSlotsSnapshotWhenConfigured()
    {
        var config = new CliConfig
        {
            PrimaryModel = "zai/glm-flash",
            ModelDefaults =
            {
                Primary = { Thinking = ReasoningPreference.Fast },
                Secondary = { Model = "openai/gpt-4o-mini", Thinking = ReasoningPreference.Off },
                Vision = { Model = "zhipu/glm-flash" }
            }
        };

        var set = config.BuildInitialModelOverrides();

        Assert.Equal(ReasoningPreference.Fast, set.Primary.Thinking);
        Assert.Equal("openai/gpt-4o-mini", set.Secondary.Model);
        Assert.Equal(ReasoningPreference.Off, set.Secondary.Thinking);
        Assert.Equal("zhipu/glm-flash", set.Vision.Model);
        // 辅助 thinking v1 恒 null
        Assert.Null(set.Vision.Thinking);
    }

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
}
