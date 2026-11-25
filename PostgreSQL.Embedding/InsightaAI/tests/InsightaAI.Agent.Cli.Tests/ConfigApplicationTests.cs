using System.Text.Json;
using InsightaAI.Agent.Cli.Apps.Config;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Models;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// config get/set 与 provider/model 非交互子命令的投影、掩码与序列化契约测试
/// </summary>
public class ConfigApplicationTests
{
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    });

    // ---- provider 投影 ----

    [Fact]
    public void ToProviderJsonItem_ExposesPlaintextApiKey()
    {
        var entry = new ProviderEntry
        {
            Adapter = "openai-response",
            ApiKey = "sk-abcdefgh12345678",
            BaseUrl = "https://api.example.com/v1"
        };

        var item = ConfigApplication.ToProviderJsonItem("mimo", entry, new Dictionary<string, ModelEntry>());

        Assert.Equal("mimo", item.Name);
        Assert.Equal("openai-response", item.Adapter);
        Assert.Equal("https://api.example.com/v1", item.BaseUrl);
        Assert.Equal("sk-abcdefgh12345678", item.ApiKey);
    }

    [Fact]
    public void ToProviderJsonItem_EmptyKey_ApiKeyNull()
    {
        var entry = new ProviderEntry { Adapter = "anthropic", ApiKey = "" };

        var item = ConfigApplication.ToProviderJsonItem("x", entry, new Dictionary<string, ModelEntry>());

        Assert.Null(item.ApiKey);
    }

    [Fact]
    public void ProviderJsonItem_Serialization_CamelCaseContract()
    {
        var item = new ConfigApplication.ProviderJsonItem(
            "mimo", "openai-response", "https://api.example.com/v1", "sk-abcdefgh12345678", new List<string>(), "enabled");
        var json = Serialize(item);

        Assert.Contains("\"name\"", json);
        Assert.Contains("\"adapter\"", json);
        Assert.Contains("\"baseUrl\"", json);
        Assert.Contains("\"apiKey\"", json);
        Assert.Contains("\"state\"", json);
        Assert.Contains("\"usedBy\"", json);
        // 明文契约：完整 key 原样输出，掩码由 Desktop 层负责
        Assert.Contains("sk-abcdefgh12345678", json);
    }

    // ---- model 投影 ----

    [Fact]
    public void ToModelJsonItem_MapsFieldsAndPrimary()
    {
        var entry = new ModelEntry { ModelId = "glm-m2", MaxTokens = 8192, ContextWindow = 131072 };

        var item = ConfigApplication.ToModelJsonItem("zhipu/m2", entry, "zhipu/m2");

        Assert.Equal("zhipu/m2", item.Key);
        Assert.Equal("glm-m2", item.ModelId);
        Assert.Equal(8192, item.MaxTokens);
        Assert.Equal(131072, item.ContextWindow);
        Assert.False(item.HasReasoning);
        Assert.True(item.IsPrimary);

        // 未显式传档位时收敛为 default-only（未知能力模型语义）
        Assert.NotNull(item.ThinkingLevels);
        Assert.Equal(["default"], item.ThinkingLevels);
    }

    [Fact]
    public void ToModelJsonItem_ReasoningOverride_HasReasoningTrue()
    {
        var entry = new ModelEntry { ModelId = "m", Reasoning = new ModelReasoningCapability() };

        var item = ConfigApplication.ToModelJsonItem("p/m", entry, "other/model");

        Assert.True(item.HasReasoning);
        Assert.False(item.IsPrimary);
    }

    [Fact]
    public void ModelJsonItem_Serialization_CamelCaseContract()
    {
        var item = new ConfigApplication.ModelJsonItem("zhipu/m2", "glm-m2", 8192, 131072, false, true, "zhipu", true, new List<string> { "multimodal" });
        var json = Serialize(item);

        Assert.Contains("\"modelId\"", json);
        Assert.Contains("\"maxTokens\"", json);
        Assert.Contains("\"contextWindow\"", json);
        Assert.Contains("\"hasReasoning\"", json);
        Assert.Contains("\"isPrimary\"", json);
        Assert.Contains("\"thinkingLevels\"", json);
    }

    // ---- config get 键白名单 ----

    [Fact]
    public void TryGetPreference_KnownKeys_ReturnTrue()
    {
        var config = new CliConfig();

        foreach (var key in new[]
                 {
                     "language", "primary_model", "secondary_model", "vision_model",
                     "custom_instructions", "max_tool_rounds", "enable_builtin_tools",
                     "parallel_tool_execution", "envs", "security"
                 })
        {
            Assert.True(ConfigApplication.TryGetPreference(config, key, out _), key);
        }
    }

    [Theory]
    [InlineData("models")]
    [InlineData("nonexistent")]
    public void TryGetPreference_UnknownKeys_ReturnFalse(string key)
    {
        Assert.False(ConfigApplication.TryGetPreference(new CliConfig(), key, out _));
    }

    // ---- config get 全量投影 ----

    [Fact]
    public void ConfigJsonItem_Serialization_CamelCaseContract()
    {
        var item = new ConfigApplication.ConfigJsonItem(
            "zh-CN", "p/m", null, null, "", 32, true, false,
            new Dictionary<string, string>(), new SecurityConfig(), new ModelSelectionSet(),
            new SubagentConfig());
        var json = Serialize(item);

        Assert.Contains("\"primaryModel\"", json);
        Assert.Contains("\"secondaryModel\"", json);
        Assert.Contains("\"subagent\"", json);
        Assert.Contains("\"maxToolRounds\"", json);
        Assert.Contains("\"enableBuiltinTools\"", json);
        Assert.Contains("\"parallelToolExecution\"", json);
    }
}
