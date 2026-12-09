using System.Text.Json;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agents.Subagents.Definitions;

namespace InsightaAI.Agent.Cli.Tests;

[Collection("Console output")]
public class SubagentsCommandTests : IDisposable
{
    private readonly string _tempDir;
    private readonly LocalSubagentDefinitionStore _store;
    private readonly SubagentsCommand _command;

    public SubagentsCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "insighta-subagents-" + Guid.NewGuid().ToString("N")[..12]);
        _store = new LocalSubagentDefinitionStore(_tempDir);
        _command = new SubagentsCommand(_store, new CliConfig());
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    private async Task<string> CaptureListJsonAsync()
    {
        var original = Console.Out;
        var buffer = new StringWriter();
        Console.SetOut(buffer);
        try
        {
            await _command.ListAsync(json: true);
        }
        finally
        {
            Console.SetOut(original);
        }
        return buffer.ToString();
    }

    // ---------- FromDefinition 投影 ----------

    [Fact]
    public void FromDefinition_Insighta_ShouldMapLightweightFields()
    {
        var definition = new InsightaSubagentDefinition
        {
            Id = "explorer",
            Name = "Explorer",
            Description = "read-only exploration",
            Model = "zai/glm-5.3-flash",
            Instructions = "long identity prompt that must not leak into the list projection",
            ToolNames = ["read_file", "grep", "glob"],
        };

        var item = SubagentJsonItem.FromDefinition(definition);

        Assert.Equal("explorer", item.Id);
        Assert.Equal("Explorer", item.Name);
        Assert.Equal("insighta", item.Adapter);
        Assert.Equal("read-only exploration", item.Description);
        Assert.Equal("zai/glm-5.3-flash", item.Model);
        Assert.Equal(["read_file", "grep", "glob"], item.ToolNames);
        Assert.Null(item.ThinkingLevel);
    }

    [Fact]
    public void FromDefinition_Pi_ShouldMapAdapterAndThinkingLevel()
    {
        var definition = new PiSubagentDefinition
        {
            Id = "pi-coder",
            Name = "pi-coder",
            Description = "external pi engine",
            Model = "zhipu/glm-5.3-flash",
            ThinkingLevel = "high",
        };

        var item = SubagentJsonItem.FromDefinition(definition);

        Assert.Equal("pi", item.Adapter);
        Assert.Equal("zhipu/glm-5.3-flash", item.Model);
        Assert.Equal("high", item.ThinkingLevel);
        Assert.Null(item.ToolNames);
    }

    // ---------- list --json 端到端（store → 投影 → stdout） ----------

    [Fact]
    public async Task ListJson_ShouldOutputCamelCaseProjection_WithoutInstructions()
    {
        await _store.CreateAsync(new InsightaSubagentDefinition
        {
            Id = "explorer",
            Name = "Explorer",
            Description = "read-only exploration",
            Instructions = "long identity prompt that must not leak into the list projection",
            ToolNames = ["read_file", "grep", "glob"],
        });
        await _store.CreateAsync(new PiSubagentDefinition
        {
            Id = "pi-coder",
            Name = "pi-coder",
            Model = "zhipu/glm-5.3-flash",
            Instructions = "pi identity prompt",
            ThinkingLevel = "high",
        });

        var json = await CaptureListJsonAsync();

        // instructions 等长文本不得进入 list 投影
        Assert.DoesNotContain("instructions", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("identity prompt", json);

        using var document = JsonDocument.Parse(json);
        var items = document.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);

        // store 按目录名 ordinal 排序：explorer 在前
        var explorer = items[0];
        Assert.Equal("explorer", explorer.GetProperty("id").GetString());
        Assert.Equal("Explorer", explorer.GetProperty("name").GetString());
        Assert.Equal("insighta", explorer.GetProperty("adapter").GetString());
        Assert.Equal("read-only exploration", explorer.GetProperty("description").GetString());
        Assert.Equal(["read_file", "grep", "glob"],
            explorer.GetProperty("toolNames").EnumerateArray().Select(e => e.GetString()).ToList());
        // model 为 null（跟随 primary）时按 WhenWritingNull 省略
        Assert.False(explorer.TryGetProperty("model", out _));
        Assert.False(explorer.TryGetProperty("thinkingLevel", out _));

        var pi = items[1];
        Assert.Equal("pi-coder", pi.GetProperty("id").GetString());
        Assert.Equal("pi", pi.GetProperty("adapter").GetString());
        Assert.Equal("zhipu/glm-5.3-flash", pi.GetProperty("model").GetString());
        Assert.Equal("high", pi.GetProperty("thinkingLevel").GetString());
        Assert.False(pi.TryGetProperty("toolNames", out _));
    }

    [Fact]
    public async Task ListJson_EmptyStore_ShouldOutputEmptyArray()
    {
        // 根目录不存在（从未 init）也是空列表语义
        var json = await CaptureListJsonAsync();

        Assert.Equal("[]", json.Trim());
    }
}
