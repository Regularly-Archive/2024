using InsightaAI.Agent.Mcp.OAuth;
using InsightaAI.Agent.Storage.McpOAuth;
using ModelContextProtocol.Authentication;

namespace InsightaAI.Agent.Tests.Storage;

/// <summary>SQLite 版 MCP OAuth 凭据存储：表 mcp_oauth_credentials，身份键隔离、token/state 往返、清理。</summary>
[Collection("SqliteMcpOAuthCredentialStore")]
public class SqliteMcpOAuthCredentialStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly SqliteMcpOAuthCredentialStore _store;
    private static readonly McpOAuthCredentialIdentity Identity =
        new("datadog", "https://mcp.datadoghq.com/v1/mcp", "global");

    public SqliteMcpOAuthCredentialStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mcpoauthdb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "insighta.db");
        _store = new SqliteMcpOAuthCredentialStore(_dbPath);
    }

    [Fact]
    public async Task RoundTrip_TokensAndState()
    {
        var tokens = new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-secret",
            RefreshToken = "refresh-secret",
            ExpiresIn = 3600,
            Scope = "mcp_all",
            ObtainedAt = DateTimeOffset.UtcNow,
        };
        await _store.CreateTokenCache(Identity).StoreTokensAsync(tokens, CancellationToken.None);

        var loaded = await _store.CreateTokenCache(Identity).GetTokensAsync(CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("access-secret", loaded!.AccessToken);
        Assert.Equal("refresh-secret", loaded.RefreshToken);
        Assert.Equal(3600, loaded.ExpiresIn);
        Assert.Equal("mcp_all", loaded.Scope);

        _store.SaveState(Identity, new McpOAuthServerState
        {
            RedirectPort = 53001,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        var state = _store.LoadState(Identity);
        Assert.NotNull(state);
        Assert.Equal(53001, state!.RedirectPort);
        Assert.Equal("client-id", state.ClientId);
        Assert.Equal("client-secret", state.ClientSecret);
    }

    [Fact]
    public async Task IdentityKeys_AreIsolated()
    {
        await _store.CreateTokenCache(Identity).StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-global",
            ObtainedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        _store.SaveState(Identity, new McpOAuthServerState { ClientId = "global-id" });

        var otherScope = Identity with { Scope = "project" };
        var otherUrl = Identity with { EndpointUrl = "https://other.example/mcp" };

        Assert.Null(await _store.CreateTokenCache(otherScope).GetTokensAsync(CancellationToken.None));
        Assert.Null(await _store.CreateTokenCache(otherUrl).GetTokensAsync(CancellationToken.None));
        Assert.Null(_store.LoadState(otherScope));
    }

    [Fact]
    public async Task ClearTokens_KeepsState()
    {
        await _store.CreateTokenCache(Identity).StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-secret",
            ObtainedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        _store.SaveState(Identity, new McpOAuthServerState { ClientId = "client-id", RedirectPort = 53002 });

        Assert.True(await _store.ClearTokensAsync(Identity));
        Assert.Null(await _store.CreateTokenCache(Identity).GetTokensAsync(CancellationToken.None));
        Assert.Equal("client-id", _store.LoadState(Identity)?.ClientId);
        Assert.False(await _store.ClearTokensAsync(Identity));
    }

    [Fact]
    public void IdentityKey_UsesUrlNameScope()
    {
        Assert.Equal("https://mcp.datadoghq.com/v1/mcp|datadog|global", _store.GetIdentityKey(Identity));
    }

    [Fact]
    public void CorruptedDatabase_FailsClosed()
    {
        // 损坏 db 必须显式失败（宁可抛错重授权，不静默返回"无 token"制造假成功）。
        // 构造惰性建库：失败时机在首个真实读写（运行时 = OAuth 建连的 LoadState，
        // 命令 = login/logout 的首次访问），fail closed 语义不变。
        // 测试项目不直接引用 Microsoft.Data.Sqlite，故断言基类异常。
        var corruptDb = Path.Combine(_tempDir, "corrupt.db");
        File.WriteAllText(corruptDb, "this is definitely not a sqlite database");

        var store = new SqliteMcpOAuthCredentialStore(corruptDb);
        Assert.ThrowsAny<Exception>(() => store.LoadState(Identity));
    }

    public void Dispose()
    {
        SqliteMcpOAuthCredentialStore.ClearPools();
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }
}
