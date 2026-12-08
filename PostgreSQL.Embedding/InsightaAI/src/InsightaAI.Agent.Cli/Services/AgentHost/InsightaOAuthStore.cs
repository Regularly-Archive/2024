namespace InsightaAI.Agent.Cli.Services.AgentHost;

using InsightaAI.Agent.Common;
using InsightaAI.Agent.Mcp.OAuth;
using ModelContextProtocol.Authentication;
using System.Text.Json.Serialization;

/// <summary>
/// CLI 层 OAuth 持久化：~/.insighta/mcp/{server}/oauth-tokens.json + oauth-meta.json。
/// 同时实现 core 的 IMcpTokenCacheFactory（SDK ITokenCache 生产）与 IMcpOAuthStateStore（端口/DCR 状态），
/// 让 core 连接池不感知 CLI 目录布局。
/// </summary>
public sealed class InsightaOAuthStore : IMcpTokenCacheFactory, IMcpOAuthStateStore
{
    private readonly string _root;

    public InsightaOAuthStore(string? root = null)
    {
        _root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta", "mcp");
    }

    public ITokenCache CreateTokenCache(string serverName) => new FileTokenCache(TokensPath(serverName));

    public McpOAuthServerState? LoadState(string serverName)
        => JsonStateFile.TryReadAsync<OAuthMetaFile>(MetaPath(serverName)).GetAwaiter().GetResult() is { } meta
            ? new McpOAuthServerState
            {
                RedirectPort = meta.RedirectPort,
                ClientId = meta.ClientId,
                ClientSecret = meta.ClientSecret,
            }
            : null;

    public void SaveState(string serverName, McpOAuthServerState state)
    {
        var path = MetaPath(serverName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonStateFile.WriteAsync(path, new OAuthMetaFile
        {
            RedirectPort = state.RedirectPort,
            ClientId = state.ClientId,
            ClientSecret = state.ClientSecret,
        }).GetAwaiter().GetResult();
    }

    /// <summary>logout：仅清理客户端 token；保留 meta（client_id 复用，跳过重复 DCR）。</summary>
    public Task<bool> ClearTokensAsync(string serverName, CancellationToken cancellationToken = default)
    {
        var path = TokensPath(serverName);
        if (!File.Exists(path))
        {
            return Task.FromResult(false);
        }

        File.Delete(path);
        return Task.FromResult(true);
    }

    /// <summary>供 mcp list 展示认证状态：token 是否存在、有效期。损坏一律视作无 token（fail closed）。</summary>
    public async Task<OAuthTokenStatus> GetTokenStatusAsync(string serverName, CancellationToken cancellationToken = default)
    {
        var tokens = await JsonStateFile.TryReadAsync<TokenFile>(TokensPath(serverName), cancellationToken: cancellationToken);
        if (tokens?.AccessToken is null or [])
        {
            return new OAuthTokenStatus(false, null);
        }

        DateTimeOffset? validUntil = null;
        if (tokens.ExpiresIn is > 0 && tokens.ObtainedAt != default)
        {
            validUntil = tokens.ObtainedAt.AddSeconds(tokens.ExpiresIn.Value);
        }

        return new OAuthTokenStatus(true, validUntil);
    }

    private string TokensPath(string serverName)
        => Path.Combine(_root, SanitizeSegment(serverName), "oauth-tokens.json");

    private string MetaPath(string serverName)
        => Path.Combine(_root, SanitizeSegment(serverName), "oauth-meta.json");

    private static string SanitizeSegment(string serverName)
    {
        // server 名来自本地配置，但可能含路径分隔符 / Windows 保留设备名，做白名单式收敛
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(serverName.Select(ch => invalid.Contains(ch) || ch is ':' or '/' or '\\' ? '_' : ch).ToArray());
        return string.IsNullOrEmpty(safe) || safe is "." or ".." ? "_" : safe;
    }

    private sealed class FileTokenCache(string path) : ITokenCache
    {
        public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await JsonStateFile.WriteAsync(path, new TokenFile
            {
                TokenType = tokens.TokenType,
                AccessToken = tokens.AccessToken,
                RefreshToken = tokens.RefreshToken,
                ExpiresIn = tokens.ExpiresIn,
                Scope = tokens.Scope,
                ObtainedAt = tokens.ObtainedAt,
            }, cancellationToken: cancellationToken);
        }

        public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
        {
            var tokens = await JsonStateFile.TryReadAsync<TokenFile>(path, cancellationToken: cancellationToken);
            if (tokens?.AccessToken is null or [])
            {
                return null;
            }

            return new TokenContainer
            {
                TokenType = tokens.TokenType ?? "Bearer",
                AccessToken = tokens.AccessToken,
                RefreshToken = tokens.RefreshToken,
                ExpiresIn = tokens.ExpiresIn,
                Scope = tokens.Scope,
                ObtainedAt = tokens.ObtainedAt,
            };
        }
    }

    private sealed class TokenFile
    {
        [JsonPropertyName("token_type")]
        public string? TokenType { get; set; }

        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int? ExpiresIn { get; set; }

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }

        [JsonPropertyName("obtained_at")]
        public DateTimeOffset ObtainedAt { get; set; }
    }

    private sealed class OAuthMetaFile
    {
        [JsonPropertyName("redirect_port")]
        public int? RedirectPort { get; set; }

        [JsonPropertyName("client_id")]
        public string? ClientId { get; set; }

        [JsonPropertyName("client_secret")]
        public string? ClientSecret { get; set; }
    }
}

/// <summary>mcp list 的 token 状态快照（validUntil=null 表示无过期信息）。</summary>
public record OAuthTokenStatus(bool HasToken, DateTimeOffset? ValidUntil);
