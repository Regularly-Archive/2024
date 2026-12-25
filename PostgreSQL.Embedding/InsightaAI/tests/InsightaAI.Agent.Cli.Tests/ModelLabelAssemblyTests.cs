using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services.AgentHost;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// 模型标签装配链测试（usage-statistics-design.md §5.2 / §7.1）：
/// CliConfig.Load 从 models.json key 填 ModelEntry.ProviderId（唯一权威，畸形 key 跳过不崩），
/// AgentFactory.BuildModelLabel 拼 "{provider}/{modelId}"（缺 provider 退化为裸 modelId，
/// 禁止按 ModelId 反查——多厂商同 modelId 会张冠李戴）。
/// </summary>
public sealed class ModelLabelAssemblyTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;
    private readonly string _modelsPath;

    public ModelLabelAssemblyTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"insighta-label-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
        _modelsPath = Path.Combine(_dir, "models.json");
        File.WriteAllText(_configPath, "{}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* best-effort */ }
    }

    [Fact]
    public void Load_Fills_ProviderId_From_Keys_And_Skips_Malformed()
    {
        File.WriteAllText(_modelsPath, """
            {
              "openai/gpt-x": { "model_id": "gpt-x" },
              "opencode/gpt-x": { "model_id": "gpt-x" },
              "badkey": { "model_id": "k" },
              "p/": { "model_id": "k" },
              "/m": { "model_id": "k" }
            }
            """);

        var config = CliConfig.LoadFrom(_configPath, _modelsPath);

        // 同一 model_id 由两个厂商提供：ProviderId 必须来自各自 key 的 provider 段。
        Assert.Equal("openai", config.Models["openai/gpt-x"].ProviderId);
        Assert.Equal("opencode", config.Models["opencode/gpt-x"].ProviderId);
        // 无斜杠 / 空段 key：跳过填充（ProviderId null），且 Load 不硬崩。
        Assert.Null(config.Models["badkey"].ProviderId);
        Assert.Null(config.Models["p/"].ProviderId);
        Assert.Null(config.Models["/m"].ProviderId);
    }

    [Fact]
    public void BuildModelLabel_Combines_Provider_And_Model()
    {
        Assert.Equal("openai/gpt-x", AgentFactory.BuildModelLabel("openai", "gpt-x"));
        Assert.Equal("opencode/gpt-x", AgentFactory.BuildModelLabel("opencode", "gpt-x"));
    }

    [Fact]
    public void BuildModelLabel_Falls_Back_To_ModelId_When_Provider_Missing()
    {
        Assert.Equal("gpt-x", AgentFactory.BuildModelLabel(null, "gpt-x"));
        Assert.Equal("gpt-x", AgentFactory.BuildModelLabel("", "gpt-x"));
        Assert.Equal("gpt-x", AgentFactory.BuildModelLabel("  ", "gpt-x"));
    }

    [Fact]
    public void BuildModelLabel_Rejects_Empty_Model()
    {
        Assert.Throws<ArgumentException>(() => AgentFactory.BuildModelLabel("openai", ""));
        Assert.Throws<ArgumentException>(() => AgentFactory.BuildModelLabel(null, "  "));
    }
}
