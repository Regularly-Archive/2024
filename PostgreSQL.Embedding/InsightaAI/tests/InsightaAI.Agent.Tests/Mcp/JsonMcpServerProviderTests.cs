using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.Local;
using InsightaAI.Agent.Mcp.OAuth;

namespace InsightaAI.Agent.Tests.Mcp;

/// <summary>
/// JsonMcpServerProvider 测试：读写往返、snake_case 落盘、null 字段省略、原子写无残留
/// </summary>
public class JsonMcpServerProviderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public JsonMcpServerProviderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"insighta-mcp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "mcp.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    public async Task GetServersAsync_Should_Return_Empty_When_File_Missing()
    {
        var provider = new JsonMcpServerProvider(_configPath);

        var servers = await provider.GetServersAsync();

        Assert.Empty(servers);
    }

    [Fact]
    public async Task AddServerAsync_Should_Write_SnakeCase_File()
    {
        var provider = new JsonMcpServerProvider(_configPath);
        await provider.AddServerAsync(new McpServerConfig
        {
            Name = "test_server",
            Description = "描述",
            Transport = "stdio",
            Command = "npx",
            Args = ["-y", "@some/pkg"]
        });

        var json = await File.ReadAllTextAsync(_configPath);

        Assert.Contains("\"test_server\"", json);
        Assert.Contains("\"command\"", json);
        Assert.Contains("\"description\"", json);
        Assert.Contains("\"args\"", json);
    }

    [Fact]
    public async Task AddServerAsync_Should_Upsert_Same_Name()
    {
        var provider = new JsonMcpServerProvider(_configPath);
        await provider.AddServerAsync(new McpServerConfig
        {
            Name = "svc",
            Transport = "stdio",
            Command = "npx",
            Env = new Dictionary<string, string> { ["A"] = "1" }
        });
        await provider.AddServerAsync(new McpServerConfig
        {
            Name = "svc",
            Transport = "http",
            Endpoint = "https://example.com/mcp"
        });

        var servers = await provider.GetServersAsync();

        var server = Assert.Single(servers);
        Assert.Equal("http", server.Transport);
        Assert.Equal("https://example.com/mcp", server.Endpoint);
        Assert.Null(server.Env); // 整体覆盖而非合并
    }

    [Fact]
    public async Task AddServerAsync_Should_Omit_Null_Fields()
    {
        var provider = new JsonMcpServerProvider(_configPath);
        await provider.AddServerAsync(new McpServerConfig
        {
            Name = "svc",
            Transport = "stdio",
            Command = "node"
            // Description/Args/Env/Headers/Endpoint/Enabled 全 null
        });

        var json = await File.ReadAllTextAsync(_configPath);

        Assert.DoesNotContain("\"env\"", json);
        Assert.DoesNotContain("\"headers\"", json);
        Assert.DoesNotContain("\"endpoint\"", json);
        Assert.DoesNotContain("\"enabled\"", json); // null 不落盘，存量文件零迁移
        Assert.DoesNotContain("\"description\"", json);
    }

    [Fact]
    public async Task GetServerAsync_Should_Read_Legacy_File_Without_Enabled()
    {
        await File.WriteAllTextAsync(_configPath, """
            {
              "servers": {
                "legacy": {
                  "name": "legacy",
                  "transport": "stdio",
                  "command": "node"
                }
              }
            }
            """);
        var provider = new JsonMcpServerProvider(_configPath);

        var server = await provider.GetServerAsync("legacy");

        Assert.NotNull(server);
        Assert.Null(server.Enabled); // 存量配置无此字段 → null（语义为启用）
        Assert.Equal("node", server.Command);
    }

    [Fact]
    public async Task GetServersAsync_Should_Include_Disabled_Servers()
    {
        await File.WriteAllTextAsync(_configPath, """
            {
              "servers": {
                "off": {
                  "name": "off",
                  "transport": "stdio",
                  "command": "node",
                  "enabled": false
                }
              }
            }
            """);
        var provider = new JsonMcpServerProvider(_configPath);

        var servers = await provider.GetServersAsync();

        // Provider 不过滤（mcp list 需要展示禁用项）；过滤收口在 McpRegistry
        var server = Assert.Single(servers);
        Assert.False(server.Enabled);
    }

    [Fact]
    public async Task RemoveServerAsync_Should_Remove_Existing_Server()
    {
        var provider = new JsonMcpServerProvider(_configPath);
        await provider.AddServerAsync(new McpServerConfig { Name = "a", Transport = "stdio", Command = "x" });
        await provider.AddServerAsync(new McpServerConfig { Name = "b", Transport = "stdio", Command = "y" });

        await provider.RemoveServerAsync("a");

        var servers = await provider.GetServersAsync();
        var server = Assert.Single(servers);
        Assert.Equal("b", server.Name);
    }

    [Fact]
    public async Task AddServerAsync_Should_Leave_No_Tmp_File()
    {
        var provider = new JsonMcpServerProvider(_configPath);

        await provider.AddServerAsync(new McpServerConfig { Name = "a", Transport = "stdio", Command = "x" });

        Assert.True(File.Exists(_configPath));
        Assert.False(File.Exists(_configPath + ".tmp")); // 原子写：tmp 已被 Move 消费
    }

    [Fact]
    public async Task AddServerAsync_Should_Write_OauthScopes_With_Pinned_Key()
    {
        var provider = new JsonMcpServerProvider(_configPath);
        await provider.AddServerAsync(new McpServerConfig
        {
            Name = "datadog",
            Transport = "http",
            Endpoint = "https://mcp.datadoghq.com/v1/mcp",
            OauthScopes = ["mcp_all"]
        });

        var json = await File.ReadAllTextAsync(_configPath);

        // auth 字段已移除（auto 协商缺省，2026-12-14）：序列化不再产生 auth 键。
        // JSON 键钉死 camelCase oauthScopes（JsonPropertyName）；SnakeCaseLower 全局策略会拆成 o_auth_scopes
        Assert.DoesNotContain("\"auth\"", json);
        Assert.Contains("\"oauthScopes\"", json);
        Assert.DoesNotContain("o_auth_scopes", json);

        var server = await provider.GetServerAsync("datadog");
        Assert.NotNull(server);
        Assert.NotNull(server.OauthScopes);
        Assert.Equal(["mcp_all"], server.OauthScopes);
    }

    [Fact]
    public async Task GetServerAsync_Should_Ignore_Legacy_Auth_Field()
    {
        // 存量配置兼容：旧文件里的 auth:"oauth" 由反序列化忽略（无对应属性），
        // server 行为归一到 auto 协商——HTTP 即 OAuth 能力。
        await File.WriteAllTextAsync(_configPath, """
            {
              "servers": {
                "legacy": {
                  "name": "legacy",
                  "transport": "http",
                  "endpoint": "https://example.com/mcp",
                  "auth": "oauth"
                }
              }
            }
            """);
        var provider = new JsonMcpServerProvider(_configPath);

        var server = await provider.GetServerAsync("legacy");

        Assert.NotNull(server);
        Assert.True(McpOAuthValidation.IsOAuthCapable(server));
        Assert.Null(server.OauthScopes);
    }
}
