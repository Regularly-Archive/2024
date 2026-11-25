using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Invocation;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// subagent 配置节点统一（subagent-config-design.md）：CliConfig 序列化契约、
/// SubagentConfig 范围校验、DelegateTool 构造护栏与 schema 注入。
/// </summary>
public class SubagentConfigTests
{
    // ---- CliConfig 序列化契约 ----

    [Fact]
    public void SubagentNode_SerializesSnakeCaseKeys()
    {
        var config = new CliConfig
        {
            Subagent = new SubagentConfig
            {
                Approval = SubagentApprovalPolicy.Passthrough,
                MaxDelegations = 6,
                MaxConcurrency = 3,
                DefaultMaxToolRounds = 20
            }
        };

        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        Assert.Contains("\"subagent\"", json);
        Assert.Contains("\"approval\":\"passthrough\"", json);
        Assert.Contains("\"max_delegations\":6", json);
        Assert.Contains("\"max_concurrency\":3", json);
        Assert.Contains("\"default_max_tool_rounds\":20", json);
        // 旧顶层键不再落盘（2026-11-20 元培拍板：不做旧键兼容）
        Assert.DoesNotContain("\"subagent_approval\"", json);
    }

    [Fact]
    public void SubagentNode_DeserializesAndDefaultsApply()
    {
        const string json = """{"subagent":{"approval":"passthrough","max_delegations":8}}""";
        var config = JsonSerializer.Deserialize<CliConfig>(json, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        });

        Assert.NotNull(config);
        Assert.Equal(SubagentApprovalPolicy.Passthrough, config!.Subagent.Approval);
        Assert.Equal(8, config.Subagent.MaxDelegations);
        // 未写出的字段回落默认值
        Assert.Equal(DelegateToolDefaults.DefaultMaxConcurrency, config.Subagent.MaxConcurrency);
        Assert.Equal(DelegateToolDefaults.DefaultSubagentMaxToolRounds, config.Subagent.DefaultMaxToolRounds);
    }

    // ---- 范围校验 ----

    [Fact]
    public void Validate_DefaultsPass()
    {
        new SubagentConfig().Validate();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(-1)]
    public void Validate_MaxDelegationsOutOfRange_Throws(int value)
    {
        var config = new SubagentConfig { MaxDelegations = value };
        Assert.ThrowsAny<InvalidOperationException>(() => config.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public void Validate_MaxConcurrencyOutOfRange_Throws(int value)
    {
        // concurrency > delegations（默认 10）或 < 1 都必须拒绝
        var config = new SubagentConfig { MaxConcurrency = value };
        Assert.ThrowsAny<InvalidOperationException>(() => config.Validate());
    }

    [Fact]
    public void Validate_ConcurrencyAboveDelegations_Throws()
    {
        var config = new SubagentConfig { MaxDelegations = 2, MaxConcurrency = 3 };
        Assert.ThrowsAny<InvalidOperationException>(() => config.Validate());
    }

    [Fact]
    public void Validate_ZeroToolRounds_Throws()
    {
        var config = new SubagentConfig { DefaultMaxToolRounds = 0 };
        Assert.ThrowsAny<InvalidOperationException>(() => config.Validate());
    }

    [Fact]
    public void Validate_EdgeValuesPass()
    {
        new SubagentConfig { MaxDelegations = 1, MaxConcurrency = 1, DefaultMaxToolRounds = 1 }.Validate();
        new SubagentConfig { MaxDelegations = 10, MaxConcurrency = 10, DefaultMaxToolRounds = 100 }.Validate();
    }

    // ---- 生产路径 round-trip（SaveTo/LoadFrom，非自造 options）----

    [Fact]
    public void SaveToLoadFrom_RoundTripsSubagentNode()
    {
        var dir = Path.Combine(Path.GetTempPath(), "insighta-subagent-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var configPath = Path.Combine(dir, "config.json");
            var modelsPath = Path.Combine(dir, "models.json");
            var config = new CliConfig
            {
                Subagent = new SubagentConfig
                {
                    Approval = SubagentApprovalPolicy.Passthrough,
                    MaxDelegations = 6,
                    MaxConcurrency = 3,
                    DefaultMaxToolRounds = 20
                }
            };
            config.SaveTo(configPath, modelsPath);

            // 键名与枚举形态锁定：snake_case 键 + camelCase 枚举字符串
            var raw = File.ReadAllText(configPath);
            Assert.Contains("\"max_delegations\"", raw);
            Assert.Contains("passthrough", raw);
            Assert.DoesNotContain("Passthrough\"", raw);
            Assert.DoesNotContain("\"subagent_approval\"", raw);

            var loaded = CliConfig.LoadFrom(configPath, modelsPath);
            Assert.Equal(SubagentApprovalPolicy.Passthrough, loaded.Subagent.Approval);
            Assert.Equal(6, loaded.Subagent.MaxDelegations);
            Assert.Equal(3, loaded.Subagent.MaxConcurrency);
            Assert.Equal(20, loaded.Subagent.DefaultMaxToolRounds);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LoadFrom_NullSubagentNode_FallsBackToDefaults()
    {
        var dir = Path.Combine(Path.GetTempPath(), "insighta-subagent-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var configPath = Path.Combine(dir, "config.json");
            var modelsPath = Path.Combine(dir, "models.json");
            File.WriteAllText(configPath, """{"language": "en", "subagent": null}""");

            var loaded = CliConfig.LoadFrom(configPath, modelsPath);
            Assert.NotNull(loaded.Subagent);
            Assert.Equal(SubagentApprovalPolicy.Silent, loaded.Subagent.Approval);
            Assert.Equal(DelegateToolDefaults.MaxDelegations, loaded.Subagent.MaxDelegations);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LoadFrom_OutOfRangeValues_FailFast()
    {
        var dir = Path.Combine(Path.GetTempPath(), "insighta-subagent-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var configPath = Path.Combine(dir, "config.json");
            var modelsPath = Path.Combine(dir, "models.json");
            File.WriteAllText(configPath, """{"subagent": {"max_delegations": 11}}""");

            Assert.Throws<InvalidOperationException>(() => CliConfig.LoadFrom(configPath, modelsPath));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- DelegateTool 构造护栏 ----

    [Fact]
    public void DelegateTool_Constructor_DefaultsKeepLegacyBehavior()
    {
        var tool = new DelegateTool(new FakeHandler());
        Assert.Equal(DelegateToolDefaults.MaxDelegations, tool.MaxDelegations);
    }

    [Fact]
    public void DelegateTool_Constructor_ConfiguredMaxDelegations_ReflectedInInstance()
    {
        var tool = new DelegateTool(new FakeHandler(), maxConcurrency: 2, maxDelegations: 5);
        Assert.Equal(5, tool.MaxDelegations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public void DelegateTool_Constructor_MaxDelegationsOutOfRange_Throws(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new DelegateTool(new FakeHandler(), maxDelegations: value));
    }

    [Fact]
    public void DelegateTool_Constructor_ConcurrencyExceedsDelegations_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new DelegateTool(new FakeHandler(), maxConcurrency: 5, maxDelegations: 2));
    }

    [Fact]
    public void DelegateTool_Schema_MaxItemsFollowsConfiguration()
    {
        var tool = new DelegateTool(new FakeHandler(), maxDelegations: 5);
        var schema = tool.Definition.Schema;
        Assert.Equal(5, schema.GetProperty("properties")
            .GetProperty("delegations")
            .GetProperty("maxItems")
            .GetInt32());
    }

    private sealed class FakeHandler : IAgentDelegationHandler
    {
        public Task<ToolResult> DelegateAsync(AgentDelegationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(ToolResult.FromText("ok"));
    }
}
