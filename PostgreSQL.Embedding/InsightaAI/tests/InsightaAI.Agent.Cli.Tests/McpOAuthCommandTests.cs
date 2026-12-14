using System.CommandLine;
using System.Text.Json;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.OAuth;
using InsightaAI.Agent.Storage.McpOAuth;
using ModelContextProtocol.Authentication;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// MCP OAuth 命令面契约：
/// - 子命令/选项、oauthScopes 投影（auth 字段已随 auto 协商移除，2026-12-14）
/// - transport × oauthScopes 校验（纯函数）
/// 存储行为（往返/隔离/清理/损坏 fail-closed）由 Agent.Tests 的 SqliteMcpOAuthCredentialStoreTests 覆盖。
/// </summary>
public class McpOAuthCommandTests : IDisposable
{
    private readonly string _tempDir;

    public McpOAuthCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mcpoauth_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void Create_RegistersOAuthSubcommandsAndOptions()
    {
        var root = new McpCommand().Create();
        var add = root.Subcommands.FirstOrDefault(c => c.Name == "add");
        var update = root.Subcommands.FirstOrDefault(c => c.Name == "update");
        var login = root.Subcommands.FirstOrDefault(c => c.Name == "login");
        var logout = root.Subcommands.FirstOrDefault(c => c.Name == "logout");

        static bool HasAlias(Option option, string alias) =>
            option.Aliases.Contains(alias) || option.Name == alias.TrimStart('-');

        Assert.NotNull(add);
        Assert.NotNull(update);
        Assert.NotNull(login);
        Assert.NotNull(logout);
        Assert.Contains(add!.Options, o => HasAlias(o, "--oauth-scopes"));
        Assert.Contains(update!.Options, o => HasAlias(o, "--oauth-scopes"));
        Assert.Contains(update.Options, o => HasAlias(o, "--clear-oauth-scopes"));
        Assert.Contains(login!.Options, o => HasAlias(o, "--timeout"));
        Assert.Contains(login.Options, o => HasAlias(o, "--json"));
        Assert.Contains(logout!.Options, o => HasAlias(o, "--scope"));
        Assert.Contains(logout.Options, o => HasAlias(o, "--json"));
    }

    [Fact]
    public void Validate_Matrix_RejectsInvalidCombinations()
    {
        Assert.Null(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "http", OauthScopes = ["mcp_all"] }));
        Assert.Null(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "sse", OauthScopes = ["mcp_all"] }));
        Assert.Null(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "stdio" }));
        Assert.Null(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "stdio", OauthScopes = null }));
        Assert.NotNull(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "stdio", OauthScopes = ["mcp_all"] }));
    }

    [Fact]
    public void IsOAuthCapable_IsTransportOnly()
    {
        // auto 协商：HTTP 即能力，无配置开关；stdio 恒否。
        Assert.True(McpOAuthValidation.IsOAuthCapable(new McpServerConfig { Name = "s", Transport = "http" }));
        Assert.True(McpOAuthValidation.IsOAuthCapable(new McpServerConfig { Name = "s", Transport = "SSE" }));
        Assert.False(McpOAuthValidation.IsOAuthCapable(new McpServerConfig { Name = "s", Transport = "stdio" }));
    }

    [Fact]
    public void CreateIdentity_UsesServerUrlAndScope()
    {
        var config = new McpServerConfig { Name = "s", Transport = "http", Endpoint = "https://x.example/mcp", Scope = "Project" };
        var identity = McpOAuthValidation.CreateIdentity(config);
        Assert.Equal("s", identity.ServerName);
        Assert.Equal("https://x.example/mcp", identity.EndpointUrl);
        Assert.Equal("project", identity.Scope);
    }

    [Fact]
    public void ToServerJsonItem_IncludesOAuthScopes_NoAuthField()
    {
        var config = new McpServerConfig
        {
            Name = "datadog",
            Transport = "http",
            Endpoint = "https://mcp.datadoghq.com",
            OauthScopes = ["mcp_all"],
        };
        var json = JsonSerializer.Serialize(McpCommand.ToServerJsonItem(config),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("mcp_all", doc.RootElement.GetProperty("oauthScopes")[0].GetString());
        Assert.False(doc.RootElement.TryGetProperty("auth", out _));
    }

    [Fact]
    public void ToServerJsonItem_LegacyConfig_OmitsOAuthFieldsByNull()
    {
        var item = McpCommand.ToServerJsonItem(new McpServerConfig
        {
            Name = "legacy",
            Transport = "http",
            Endpoint = "https://example.com",
        });
        Assert.Null(item.OauthScopes);
        Assert.True(item.Enabled);
    }

    public void Dispose()
    {
        SqliteMcpOAuthCredentialStore.ClearPools();
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }
}
