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
/// - 子命令/选项、auth/oauthScopes 投影
/// - transport × auth 矩阵校验（纯函数）
/// - 工厂产出的 SQLite 存储走统一 IMcpOAuthCredentialStore 契约（token 不落明文文件）
/// 存储实现的完整行为（隔离/清理/损坏 fail-closed）由 Agent.Tests 的 SqliteMcpOAuthCredentialStoreTests 覆盖。
/// </summary>
public class McpOAuthCommandTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IMcpOAuthCredentialStore _store;
    private static readonly McpOAuthCredentialIdentity Identity = new("server-a", "https://mcp.example.com/v1/mcp", "global");

    public McpOAuthCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mcpoauth_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _store = McpOAuthStoreFactory.Create(Path.Combine(_tempDir, "insighta.db"));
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
        Assert.Contains(add!.Options, o => HasAlias(o, "--auth"));
        Assert.Contains(add.Options, o => HasAlias(o, "--oauth-scopes"));
        Assert.Contains(update!.Options, o => HasAlias(o, "--auth"));
        Assert.Contains(update.Options, o => HasAlias(o, "--oauth-scopes"));
        Assert.Contains(update.Options, o => HasAlias(o, "--clear-auth"));
        Assert.Contains(login!.Options, o => HasAlias(o, "--timeout"));
        Assert.Contains(login.Options, o => HasAlias(o, "--json"));
        Assert.Contains(logout!.Options, o => HasAlias(o, "--scope"));
        Assert.Contains(logout.Options, o => HasAlias(o, "--json"));
    }

    [Fact]
    public void Validate_Matrix_RejectsInvalidCombinations()
    {
        Assert.Null(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "http", Auth = "oauth" }));
        Assert.Null(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "sse", Auth = "oauth" }));
        Assert.Null(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "stdio", Auth = null }));
        Assert.NotNull(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "stdio", Auth = "oauth" }));
        Assert.NotNull(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "http", Auth = "basic" }));
    }

    [Fact]
    public void Validate_OAuthAuthValue_IsCaseInsensitive()
    {
        Assert.Null(McpOAuthValidation.Validate(new McpServerConfig { Name = "s", Transport = "http", Auth = "OAuth" }));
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
    public void ToServerJsonItem_IncludesOAuthFields()
    {
        var config = new McpServerConfig
        {
            Name = "datadog", Transport = "http", Endpoint = "https://mcp.datadoghq.com",
            Auth = "oauth", OauthScopes = ["mcp_all"],
        };
        var json = JsonSerializer.Serialize(McpCommand.ToServerJsonItem(config),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("oauth", doc.RootElement.GetProperty("auth").GetString());
        Assert.Equal("mcp_all", doc.RootElement.GetProperty("oauthScopes")[0].GetString());
    }

    [Fact]
    public void ToServerJsonItem_LegacyConfig_OmitsOAuthFieldsByNull()
    {
        var item = McpCommand.ToServerJsonItem(new McpServerConfig
        {
            Name = "legacy", Transport = "http", Endpoint = "https://example.com",
        });
        Assert.Null(item.Auth);
        Assert.Null(item.OauthScopes);
        Assert.True(item.Enabled);
    }

    [Fact]
    public async Task FactoryStore_RoundTripTokensAndState()
    {
        await _store.CreateTokenCache(Identity).StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer", AccessToken = "access-secret", RefreshToken = "refresh-secret",
            ExpiresIn = 3600, Scope = "mcp_all", ObtainedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        _store.SaveState(Identity, new McpOAuthServerState
        {
            RedirectPort = 53123, ClientId = "client-id", ClientSecret = "client-secret",
        });

        var loaded = await _store.CreateTokenCache(Identity).GetTokensAsync(CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("access-secret", loaded!.AccessToken);
        Assert.Equal("refresh-secret", loaded.RefreshToken);

        var status = await _store.GetTokenStatusAsync(Identity);
        Assert.True(status.HasToken);
        Assert.NotNull(status.ValidUntil);

        Assert.Equal(53123, _store.LoadState(Identity)?.RedirectPort);
        Assert.Equal("client-id", _store.LoadState(Identity)?.ClientId);
    }

    [Fact]
    public void FactoryStore_KeysAreIsolatedByUrlNameScope()
    {
        _store.SaveState(Identity, new McpOAuthServerState { ClientId = "global-id" });

        Assert.Null(_store.LoadState(Identity with { Scope = "project" }));
        Assert.Null(_store.LoadState(Identity with { EndpointUrl = "https://other.example/mcp" }));
        Assert.Equal("global-id", _store.LoadState(Identity)?.ClientId);
    }

    public void Dispose()
    {
        SqliteMcpOAuthCredentialStore.ClearPools();
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }
}
