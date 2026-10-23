using System.Text.Json;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Skills;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// mcp/skills list --json 的投影与序列化契约测试
/// </summary>
public class SettingsJsonOutputTests
{
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    });

    [Fact]
    public void ToServerJsonItem_Stdio_MapsAllFields()
    {
        var server = new McpServerConfig
        {
            Name = "weibo",
            Description = "Weibo CLI",
            Transport = "stdio",
            Command = "weibo-cli.exe",
            Args = ["--json"],
            Env = new Dictionary<string, string> { ["WEIBO_API_KEY"] = "secret-value" },
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer token" }
        };

        var item = McpCommand.ToServerJsonItem(server);

        Assert.Equal("weibo", item.Name);
        Assert.Equal("Weibo CLI", item.Description);
        Assert.Equal("stdio", item.Transport);
        Assert.Equal("weibo-cli.exe", item.Command);
        Assert.Equal(["--json"], item.Args);
        // 本机信任域：Env/Headers 原样输出，可见性由桌面 UI 控制
        Assert.Equal("secret-value", item.Env!["WEIBO_API_KEY"]);
        Assert.Equal("Bearer token", item.Headers!["Authorization"]);
        Assert.Null(item.Endpoint);
    }

    [Fact]
    public void ToServerJsonItem_Http_MapsEndpointOnly()
    {
        var server = new McpServerConfig
        {
            Name = "amap",
            Transport = "sse",
            Endpoint = "https://mcp.example.com/sse"
        };

        var item = McpCommand.ToServerJsonItem(server);

        Assert.Equal("https://mcp.example.com/sse", item.Endpoint);
        Assert.Null(item.Command);
        Assert.Null(item.Args);
        Assert.Null(item.Env);
        Assert.Null(item.Headers);
    }

    [Fact]
    public void ToSkillJsonItem_MapsManifestFields()
    {
        var skill = new SkillMetadata
        {
            Name = "weather",
            Description = "Get current weather",
            AllowedTools = ["web_search", "web_fetch"],
            DirectoryPath = @"D:\proj\.agents\skills\weather"
        };

        var item = SkillsCommand.ToSkillJsonItem(skill);

        Assert.Equal("weather", item.Name);
        Assert.Equal("Get current weather", item.Description);
        Assert.Equal(["web_search", "web_fetch"], item.AllowedTools);
        Assert.Equal(@"D:\proj\.agents\skills\weather", item.Path);
    }

    [Fact]
    public async Task BuildSkillScopeJsonAsync_MissingDirectory_ReturnsEmptySkills()
    {
        var missing = Path.Combine(Path.GetTempPath(), "insighta-tests", Guid.NewGuid().ToString("N"));

        var scope = await SkillsCommand.BuildSkillScopeJsonAsync("project", missing);

        Assert.Equal("project", scope.Scope);
        Assert.Equal(missing, scope.Path);
        Assert.Empty(scope.Skills);
    }

    [Fact]
    public void Serialize_ScopeSections_ReturnsArrayOfSelfDescribingSections()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        var sections = new List<McpScopeJson>
        {
            new("global", @"C:\agents", [new McpServerJsonItem("a", null, "stdio", "cmd.exe", null, null, null, null)]),
            new("project", @"D:\proj\.insighta", [])
        };
        var json = JsonSerializer.Serialize(sections, options);

        Assert.StartsWith("[", json.TrimStart());
        Assert.Contains("\"scope\": \"global\"", json);
        Assert.Contains("\"scope\": \"project\"", json);
        Assert.Contains("\"servers\": []", json);

        var skillSections = new List<SkillScopeJson>
        {
            new("project", @"D:\proj\.agents\skills",
            [
                new SkillJsonItem("s", "desc", null, @"D:\proj\.agents\skills\s"),
                new SkillJsonItem("t", "desc2", ["Read", "Bash(git:*)"], @"D:\proj\.agents\skills\t")
            ])
        };
        var skillJson = JsonSerializer.Serialize(skillSections, options);
        Assert.Contains("\"allowedTools\": null", skillJson);
        Assert.Contains("\"allowedTools\": [", skillJson);
        Assert.Contains("\"Read\"", skillJson);
        Assert.Contains("\"Bash(git:*)\"", skillJson);
        Assert.Contains("\"skills\": [", skillJson);
        Assert.Contains("\"path\": \"D:\\\\proj\\\\.agents\\\\skills\\\\s\"", skillJson);
    }
}
