namespace InsightaAI.Agent.Mcp.OAuth;

/// <summary>
/// MCP OAuth 能力判定（纯函数，CLI 与连接池共用同一判据）。
/// auto 协商（2026-12-14 元培拍板，mcp-oauth-auth-design.md §7.1）：<c>auth</c> 配置字段已移除——
/// HTTP 服务器一律自动协商 OAuth（缓存 token 直连 / 401 时 SDK 内建协商升级），无显式开关；
/// <see cref="McpServerConfig.OauthScopes"/> 是唯一残留的认证配置项，仅对 HTTP 传输有意义。
/// 返回 null 表示通过；非 null 为面向用户的问题描述（CLI 层负责本地化，本层文案为英文兜底）。
/// </summary>
public static class McpOAuthValidation
{
    /// <summary>校验单条服务器配置的 transport × oauthScopes 组合。返回错误描述或 null（通过）。</summary>
    public static string? Validate(McpServerConfig config)
    {
        if (IsOAuthTransport(config))
        {
            return null;
        }

        if (config.OauthScopes is { Length: > 0 })
        {
            return $"Server '{config.Name}': oauthScopes only applies to http/sse transport, got '{config.Transport}'. " +
                   "Stdio servers authenticate via env and command args; remove oauthScopes.";
        }

        return null;
    }

    /// <summary>
    /// OAuth 协商能力判据（连接池装配与 mcp login/logout/remove/test 共用）：
    /// HTTP 传输即具备——auto 是缺省行为，无配置开关。
    /// </summary>
    public static bool IsOAuthCapable(McpServerConfig config)
        => IsOAuthTransport(config);

    private static bool IsOAuthTransport(McpServerConfig config)
        => string.Equals(config.Transport, "http", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(config.Transport, "sse", StringComparison.OrdinalIgnoreCase);

    /// <summary>构造 OAuth 凭据身份；scope 缺省视为 global。仅对 transport=http/sse 有意义。</summary>
    public static McpOAuthCredentialIdentity CreateIdentity(McpServerConfig config)
    {
        var scope = string.IsNullOrWhiteSpace(config.Scope) ? "global" : config.Scope.Trim().ToLowerInvariant();
        return new McpOAuthCredentialIdentity(config.Name, config.Endpoint ?? string.Empty, scope);
    }
}
