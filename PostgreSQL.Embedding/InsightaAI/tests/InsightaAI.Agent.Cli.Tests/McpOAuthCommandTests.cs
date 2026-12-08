using System.CommandLine;
using System.Text.Json;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.OAuth;
using ModelContextProtocol.Authentication;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// MCP OAuth 命令面与存储契约：
/// - mcp add/update/login/logout 子命令与选项存在
/// - McpServerJsonItem 投影包含 auth/oauthScopes
/// - InsightaOAuthStore token 存取/清理 + 状态查询（BOM/损坏 fail-closed）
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
    public void ToServerJsonItem_IncludesOAuthFields()
    {
        var config = new McpServerConfig
        {
            Name = "datadog",
            Transport = "http",
            Endpoint = "https://mcp.datadoghq.com",
            Auth = "oauth",
            OauthScopes = ["mcp_all"],
        };

        var item = McpCommand.ToServerJsonItem(config);

        var json = JsonSerializer.Serialize(item, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("oauth", doc.RootElement.GetProperty("auth").GetString());
        Assert.Equal("mcp_all", doc.RootElement.GetProperty("oauthScopes")[0].GetString());
    }

    [Fact]
    public void ToServerJsonItem_LegacyConfig_OmitsOAuthFieldsByNull()
    {
        var config = new McpServerConfig
        {
            Name = "legacy",
            Transport = "http",
            Endpoint = "https://example.com",
        };

        var item = McpCommand.ToServerJsonItem(config);

        Assert.Null(item.Auth);
        Assert.Null(item.OauthScopes);
        Assert.True(item.Enabled);
    }

    [Fact]
    public async Task OAuthStore_RoundTripTokensAndState()
    {
        var store = new InsightaOAuthStore(_tempDir);

        var tokens = new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-secret",
            RefreshToken = "refresh-secret",
            ExpiresIn = 3600,
            Scope = "mcp_all",
            ObtainedAt = DateTimeOffset.UtcNow,
        };
        await store.CreateTokenCache("server-a").StoreTokensAsync(tokens, CancellationToken.None);

        var loaded = await store.CreateTokenCache("server-a").GetTokensAsync(CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("access-secret", loaded!.AccessToken);
        Assert.Equal("refresh-secret", loaded.RefreshToken);
        Assert.Equal(3600, loaded.ExpiresIn);
        Assert.Equal("mcp_all", loaded.Scope);

        var status = await store.GetTokenStatusAsync("server-a");
        Assert.True(status.HasToken);
        Assert.NotNull(status.ValidUntil);

        store.SaveState("server-a", new McpOAuthServerState
        {
            RedirectPort = 53123,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        var state = store.LoadState("server-a");
        Assert.NotNull(state);
        Assert.Equal(53123, state!.RedirectPort);
        Assert.Equal("client-id", state.ClientId);
        Assert.Equal("client-secret", state.ClientSecret);
    }

    [Fact]
    public async Task OAuthStore_ClearTokensKeepsState()
    {
        var store = new InsightaOAuthStore(_tempDir);
        await store.CreateTokenCache("server-b").StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-secret",
            ObtainedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        store.SaveState("server-b", new McpOAuthServerState
        {
            ClientId = "client-id",
            RedirectPort = 53000,
        });

        var cleared = await store.ClearTokensAsync("server-b");

        Assert.True(cleared);
        Assert.Null(await store.CreateTokenCache("server-b").GetTokensAsync(CancellationToken.None));
        Assert.Equal("client-id", store.LoadState("server-b")?.ClientId);
        Assert.False(await store.ClearTokensAsync("server-b"));
    }

    [Fact]
    public async Task OAuthStore_CorruptedTokenFile_FailsClosed()
    {
        var store = new InsightaOAuthStore(_tempDir);
        var dir = Path.Combine(_tempDir, "server-c");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "oauth-tokens.json"), "{ not json");

        Assert.Null(await store.CreateTokenCache("server-c").GetTokensAsync(CancellationToken.None));
        var status = await store.GetTokenStatusAsync("server-c");
        Assert.False(status.HasToken);
        Assert.Null(status.ValidUntil);
    }

    [Fact]
    public async Task OAuthStore_BomTokenFile_ReadsSuccessfully()
    {
        var store = new InsightaOAuthStore(_tempDir);
        var dir = Path.Combine(_tempDir, "server-d");
        Directory.CreateDirectory(dir);
        var json = """
            {"token_type":"Bearer","access_token":"bom-access","obtained_at":"2026-01-01T00:00:00Z"}
            """;
        await File.WriteAllTextAsync(Path.Combine(dir, "oauth-tokens.json"), "\uFEFF" + json);

        var loaded = await store.CreateTokenCache("server-d").GetTokensAsync(CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal("bom-access", loaded!.AccessToken);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }
}
