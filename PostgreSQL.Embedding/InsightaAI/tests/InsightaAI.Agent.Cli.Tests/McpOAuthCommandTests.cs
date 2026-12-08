using System.CommandLine;
using System.Text.Json;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.OAuth;
using ModelContextProtocol.Authentication;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// MCP OAuth 命令面与存储契约（review fixes 后）：
/// - 子命令/选项、auth/oauthScopes 投影
/// - 身份键 = url|name|scope 复合哈希：同名不同 scope/endpoint 隔离
/// - transport × auth 矩阵校验（纯函数）
/// - 存储往返/清理/状态/损坏 fail-closed/BOM/存量迁移
/// </summary>
public class McpOAuthCommandTests : IDisposable
{
    private readonly string _tempDir;
    private static readonly McpOAuthCredentialIdentity Identity = new("server-a", "https://mcp.example.com/v1/mcp", "global");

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
            Name = "datadog",
            Transport = "http",
            Endpoint = "https://mcp.datadoghq.com",
            Auth = "oauth",
            OauthScopes = ["mcp_all"],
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
            Name = "legacy",
            Transport = "http",
            Endpoint = "https://example.com",
        });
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
        await store.CreateTokenCache(Identity).StoreTokensAsync(tokens, CancellationToken.None);

        var loaded = await store.CreateTokenCache(Identity).GetTokensAsync(CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("access-secret", loaded!.AccessToken);
        Assert.Equal("refresh-secret", loaded.RefreshToken);
        Assert.Equal(3600, loaded.ExpiresIn);

        var status = await store.GetTokenStatusAsync(Identity);
        Assert.True(status.HasToken);
        Assert.NotNull(status.ValidUntil);

        store.SaveState(Identity, new McpOAuthServerState
        {
            RedirectPort = 53123,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        var state = store.LoadState(Identity);
        Assert.NotNull(state);
        Assert.Equal(53123, state!.RedirectPort);
        Assert.Equal("client-id", state.ClientId);
        Assert.Equal("client-secret", state.ClientSecret);
    }

    [Fact]
    public void OAuthStore_KeysAreIsolatedByUrlNameScope()
    {
        var store = new InsightaOAuthStore(_tempDir);
        store.SaveState(Identity, new McpOAuthServerState { ClientId = "global-id" });

        var otherScope = Identity with { Scope = "project" };
        var otherUrl = Identity with { EndpointUrl = "https://other.example/mcp" };
        var otherName = Identity with { ServerName = "server-b" };

        Assert.Null(store.LoadState(otherScope));
        Assert.Null(store.LoadState(otherUrl));
        Assert.Null(store.LoadState(otherName));
        Assert.Equal("global-id", store.LoadState(Identity)?.ClientId);
    }

    [Fact]
    public async Task OAuthStore_ClearTokensKeepsState()
    {
        var store = new InsightaOAuthStore(_tempDir);
        await store.CreateTokenCache(Identity).StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-secret",
            ObtainedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        store.SaveState(Identity, new McpOAuthServerState { ClientId = "client-id", RedirectPort = 53000 });

        Assert.True(await store.ClearTokensAsync(Identity));
        Assert.Null(await store.CreateTokenCache(Identity).GetTokensAsync(CancellationToken.None));
        Assert.Equal("client-id", store.LoadState(Identity)?.ClientId);
        Assert.False(await store.ClearTokensAsync(Identity));
    }

    [Fact]
    public async Task OAuthStore_CorruptedTokenFile_FailsClosed()
    {
        var store = new InsightaOAuthStore(_tempDir);
        var dir = Path.Combine(_tempDir, $"server-a-{Hash16("https://mcp.example.com/v1/mcp|server-a|global")}");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "oauth-tokens.json"), "{ not json");

        Assert.Null(await store.CreateTokenCache(Identity).GetTokensAsync(CancellationToken.None));
        var status = await store.GetTokenStatusAsync(Identity);
        Assert.False(status.HasToken);
        Assert.Null(status.ValidUntil);
    }

    [Fact]
    public async Task OAuthStore_BomTokenFile_ReadsSuccessfully()
    {
        var store = new InsightaOAuthStore(_tempDir);
        var dir = Path.Combine(_tempDir, $"server-a-{Hash16("https://mcp.example.com/v1/mcp|server-a|global")}");
        Directory.CreateDirectory(dir);
        var json = """
            {"token_type":"Bearer","access_token":"bom-access","obtained_at":"2026-01-01T00:00:00Z"}
            """;
        await File.WriteAllTextAsync(Path.Combine(dir, "oauth-tokens.json"), "\uFEFF" + json);

        var loaded = await store.CreateTokenCache(Identity).GetTokensAsync(CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("bom-access", loaded!.AccessToken);
    }

    [Fact]
    public async Task OAuthStore_MigratesLegacyDirectory()
    {
        var legacy = Path.Combine(_tempDir, "server-a");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "oauth-tokens.json"),
            "{\"token_type\":\"Bearer\",\"access_token\":\"legacy-access\",\"obtained_at\":\"2026-01-01T00:00:00Z\"}");

        var loaded = await new InsightaOAuthStore(_tempDir).CreateTokenCache(Identity).GetTokensAsync(CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal("legacy-access", loaded!.AccessToken);
    }

    private static string Hash16(string input)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }
}
