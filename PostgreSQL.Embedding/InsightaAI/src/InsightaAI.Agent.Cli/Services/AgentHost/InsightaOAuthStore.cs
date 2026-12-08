namespace InsightaAI.Agent.Cli.Services.AgentHost;

using InsightaAI.Agent.Common;
using InsightaAI.Agent.Mcp.OAuth;
using ModelContextProtocol.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

/// <summary>
/// CLI 层 OAuth 持久化：~/.insighta/mcp/{name}-{hash16}/oauth-tokens.json + oauth-meta.json。
/// 目录后缀 = sha256(url|name|scope)[..16]：同名不同 scope/endpoint 各自独立，杜绝跨身份 token 串用。
/// 同时实现 core 的 IMcpTokenCacheFactory 与 IMcpOAuthStateStore，core 连接池不感知 CLI 目录布局。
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

    public ITokenCache CreateTokenCache(McpOAuthCredentialIdentity identity)
    {
        MigrateLegacy(identity);
        return new FileTokenCache(TokensPath(identity));
    }

    public McpOAuthServerState? LoadState(McpOAuthCredentialIdentity identity)
    {
        MigrateLegacy(identity);
        return JsonStateFile.TryReadAsync<OAuthMetaFile>(MetaPath(identity)).GetAwaiter().GetResult() is { } meta
            ? new McpOAuthServerState
            {
                RedirectPort = meta.RedirectPort,
                ClientId = meta.ClientId,
                ClientSecret = meta.ClientSecret,
            }
            : null;
    }

    public void SaveState(McpOAuthCredentialIdentity identity, McpOAuthServerState state)
    {
        var path = MetaPath(identity);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonStateFile.WriteAsync(path, new OAuthMetaFile
        {
            Server = identity.ServerName,
            Endpoint = identity.EndpointUrl,
            Scope = identity.Scope,
            RedirectPort = state.RedirectPort,
            ClientId = state.ClientId,
            ClientSecret = state.ClientSecret,
        }).GetAwaiter().GetResult();
    }

    /// <summary>logout：仅清理 token；保留 meta（端口/DCR 凭据复用）。</summary>
    public Task<bool> ClearTokensAsync(McpOAuthCredentialIdentity identity, CancellationToken cancellationToken = default)
    {
        var path = TokensPath(identity);
        if (!File.Exists(path))
        {
            return Task.FromResult(false);
        }

        File.Delete(path);
        return Task.FromResult(true);
    }

    /// <summary>mcp list 的认证状态：token 是否存在、有效期。损坏一律 fail closed。</summary>
    public async Task<OAuthTokenStatus> GetTokenStatusAsync(McpOAuthCredentialIdentity identity, CancellationToken cancellationToken = default)
    {
        var tokens = await JsonStateFile.TryReadAsync<TokenFile>(TokensPath(identity), cancellationToken: cancellationToken);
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

    private string TokensPath(McpOAuthCredentialIdentity identity)
        => Path.Combine(_root, DirectorySegment(identity), "oauth-tokens.json");

    private string MetaPath(McpOAuthCredentialIdentity identity)
        => Path.Combine(_root, DirectorySegment(identity), "oauth-meta.json");

    /// <summary>可读前缀 + 稳定哈希后缀；哈希保证唯一性，前缀不承担安全职责。</summary>
    private static string DirectorySegment(McpOAuthCredentialIdentity identity)
    {
        var payload = $"{identity.EndpointUrl}|{identity.ServerName}|{identity.Scope}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16].ToLowerInvariant();
        var prefix = SanitizePrefix(identity.ServerName);
        return $"{prefix}-{hash}";
    }

    private static string SanitizePrefix(string serverName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };
        var safe = new string(serverName.Select(ch => invalid.Contains(ch) || ch is ':' or '/' or '\\' ? '_' : ch).ToArray());
        if (string.IsNullOrWhiteSpace(safe) || safe is "." or ".." || reserved.Contains(safe) || safe.Length > 48)
        {
            safe = "server";
        }
        return safe;
    }

    /// <summary>
    /// 存量迁移（best-effort）：旧版按裸 server 名建目录。若旧目录存在、新目录尚无 token，
    /// 整目录搬移；任何异常都吞掉（最坏结果是重新授权，不影响功能）。
    /// </summary>
    private void MigrateLegacy(McpOAuthCredentialIdentity identity)
    {
        var legacy = Path.Combine(_root, SanitizePrefix(identity.ServerName));
        if (string.Equals(legacy, Path.Combine(_root, DirectorySegment(identity)), StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(legacy))
        {
            return;
        }

        var target = Path.Combine(_root, DirectorySegment(identity));
        try
        {
            if (!File.Exists(Path.Combine(target, "oauth-tokens.json")) &&
                File.Exists(Path.Combine(legacy, "oauth-tokens.json")))
            {
                Directory.CreateDirectory(target);
                foreach (var file in Directory.GetFiles(legacy))
                {
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false);
                }
            }
        }
        catch (Exception)
        {
            // best-effort：损坏/权限问题留给正常的重新授权路径处理。
        }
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
        [JsonPropertyName("server")]
        public string? Server { get; set; }

        [JsonPropertyName("endpoint")]
        public string? Endpoint { get; set; }

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }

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
