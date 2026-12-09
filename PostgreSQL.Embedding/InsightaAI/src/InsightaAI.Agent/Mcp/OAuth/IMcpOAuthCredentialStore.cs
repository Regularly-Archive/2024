namespace InsightaAI.Agent.Mcp.OAuth;

using ModelContextProtocol.Authentication;

/// <summary>
/// 宿主侧 MCP OAuth 凭据存储统一契约：token cache + 授权状态 + 管理命令所需的状态查询/清理。
/// 文件实现与 SQLite 实现都遵守它，CLI 命令面与连接池不感知具体后端。
/// </summary>
public interface IMcpOAuthCredentialStore : IMcpTokenCacheFactory, IMcpOAuthStateStore
{
    /// <summary>清理本地 token，保留授权状态（端口 / DCR client）供下次复用。</summary>
    Task<bool> ClearTokensAsync(McpOAuthCredentialIdentity identity, CancellationToken cancellationToken = default);

    /// <summary>
    /// 删除整行凭据（token + 端口 + DCR client_id/secret）。
    /// 用于服务器配置已删除的场景：留下 client_secret 会变成无主机密。
    /// </summary>
    Task<bool> DeleteCredentialAsync(McpOAuthCredentialIdentity identity, CancellationToken cancellationToken = default);

    /// <summary>mcp list 用：是否存在 token、有效期（无过期信息时 ValidUntil 为 null）、是否有可刷新凭据。</summary>
    Task<OAuthTokenStatusSnapshot> GetTokenStatusAsync(
        McpOAuthCredentialIdentity identity, CancellationToken cancellationToken = default);
}

/// <summary>token 状态快照，放在 core 避免 CLI 反向依赖。</summary>
public record OAuthTokenStatusSnapshot(
    bool HasToken,
    DateTimeOffset? ValidUntil,
    bool HasRefreshToken = false,
    bool IsExpired = false);
