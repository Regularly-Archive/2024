using InsightaAI.Agent.Cli.Models;
using InsightaAI.LLM.Models;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// CliConfig 拆分存储（config.json 全局偏好 + models.json 模型列表）与自动迁移测试
/// </summary>
public class CliConfigStorageTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;
    private readonly string _modelsPath;

    public CliConfigStorageTests()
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

    [Fact]
    public void LoadFrom_SplitsSaveIntoTwoFiles()
    {
        var config = new CliConfig
        {
            PrimaryModel = "openai/gpt-4o-mini",
            Models =
            {
                ["openai/gpt-4o-mini"] = new ModelEntry { ModelId = "gpt-4o-mini", MaxTokens = 4096 }
            }
        };

        config.SaveTo(_configPath, _modelsPath);

        var configJson = File.ReadAllText(_configPath);
        var modelsJson = File.ReadAllText(_modelsPath);

        // config.json 不再包含 models 段，主模型走 model_defaults 新结构
        Assert.DoesNotContain("\"models\"", configJson);
        Assert.Contains("\"model_defaults\"", configJson);
        // models.json 根为模型字典
        Assert.Contains("\"model_id\"", modelsJson);
        Assert.Contains("gpt-4o-mini", modelsJson);
    }

    [Fact]
    public void LoadFrom_MergesModelsBackIntoMemoryModel()
    {
        var config = new CliConfig
        {
            PrimaryModel = "openai/gpt-4o-mini",
            Models = { ["openai/gpt-4o-mini"] = new ModelEntry { ModelId = "gpt-4o-mini" } }
        };
        config.SaveTo(_configPath, _modelsPath);

        var loaded = CliConfig.LoadFrom(_configPath, _modelsPath);

        Assert.True(loaded.Models.ContainsKey("openai/gpt-4o-mini"));
        Assert.Equal("openai/gpt-4o-mini", loaded.PrimaryModel);
        Assert.NotNull(loaded.GetModel("openai/gpt-4o-mini"));
    }

    [Fact]
    public void LoadFrom_MigratesLegacyConfigWithInlineModels()
    {
        // 旧格式：config.json 内嵌 models 段，models.json 不存在
        File.WriteAllText(_configPath, """
            {
              "language": "zh-CN",
              "models": {
                "anthropic/claude-sonnet": { "model_id": "claude-sonnet-4", "context_window": 200000 }
              },
              "primary_model": "anthropic/claude-sonnet"
            }
            """);

        var loaded = CliConfig.LoadFrom(_configPath, _modelsPath);

        // 内存模型拿到模型列表
        Assert.True(loaded.Models.ContainsKey("anthropic/claude-sonnet"));
        // models.json 生成，config.json 的 models 段被清除
        Assert.True(File.Exists(_modelsPath));
        var configJson = File.ReadAllText(_configPath);
        Assert.DoesNotContain("\"models\"", configJson);
        // legacy 主模型键迁入 model_defaults，旧键不再写盘
        Assert.DoesNotContain("\"primary_model\"", configJson);
        Assert.Contains("\"model_defaults\"", configJson);
        // 指针与偏好不受影响
        Assert.Equal("zh-CN", loaded.Language);
        Assert.Equal("anthropic/claude-sonnet", loaded.PrimaryModel);
    }

    [Fact]
    public void LoadFrom_WhenBothFilesHaveModels_ModelsJsonWins()
    {
        // 怪状态兜底：两处都有 models 时以 models.json 为准；config.json 残留段由下次 Save 清除
        File.WriteAllText(_configPath, """
            {
              "models": { "openai/legacy": { "model_id": "legacy-model" } },
              "primary_model": "openai/legacy"
            }
            """);
        File.WriteAllText(_modelsPath, """
            {
              "openai/current": { "model_id": "current-model" }
            }
            """);

        var loaded = CliConfig.LoadFrom(_configPath, _modelsPath);

        Assert.False(loaded.Models.ContainsKey("openai/legacy"));
        Assert.True(loaded.Models.ContainsKey("openai/current"));
    }

    [Fact]
    public void LoadFrom_MissingFiles_ReturnsDefaults()
    {
        var loaded = CliConfig.LoadFrom(_configPath, _modelsPath);

        Assert.Empty(loaded.Models);
        Assert.False(File.Exists(_modelsPath));
        Assert.Equal("openai/gpt-4o-mini", loaded.PrimaryModel);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsReasoningCapability()
    {
        var config = new CliConfig();
        config.Models["glm/glm-4.7"] = new ModelEntry
        {
            ModelId = "glm-4.7",
            Reasoning = new ModelReasoningCapability
            {
                Strategy = ReasoningStrategy.Effort,
                Supported = [ReasoningPreference.Default, ReasoningPreference.Off],
                Mappings = []
            }
        };

        config.SaveTo(_configPath, _modelsPath);
        var loaded = CliConfig.LoadFrom(_configPath, _modelsPath);

        var entry = loaded.GetModel("glm/glm-4.7");
        Assert.NotNull(entry.Reasoning);
        Assert.Equal(ReasoningStrategy.Effort, entry.Reasoning.Strategy);
    }
}
