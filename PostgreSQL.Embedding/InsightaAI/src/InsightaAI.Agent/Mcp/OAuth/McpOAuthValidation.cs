namespace InsightaAI.Agent.Mcp.OAuth;

/// <summary>
/// transport × auth 组合校验（纯函数，CLI 与连接池共用同一判据）。
/// 规则（2026-12-08 元培拍板）：auth 只认 "oauth"；OAuth 只属于 HTTP 传输；stdio+oauth 是配置错误不是降级场景。
/// 返回 null 表示通过；非 null 为面向用户的问题描述（CLI 层负责本地化，本层文案为英文兜底）。
/// </summary>
public static class McpOAuthValidation
{
    public const string OAuthAuthValue = "oauth";

    /// <summary>校验单条服务器配置的 transport × auth 组合。返回错误描述或 null（通过）。</summary>
    public static string? Validate(McpServerConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Auth))
        {
            return null;
        }

        if (!IsOAuth(config))
        {
            return $"Server '{config.Name}': unsupported auth type '{config.Auth}'. Only 'oauth' is supported.";
        }

        if (!IsOAuthTransport(config))
        {
            return $"Server '{config.Name}': auth=oauth requires an http/sse transport, got '{config.Transport}'. " +
                   "stdio servers authenticate via env/static headers, not OAuth.";
        }

        return null;
    }

    /// <summary>
    /// 管理命令判据：显式配置 auth=oauth。
    /// 与 <see cref="Validate"/> 不同：缺省/空白 auth 代表静态 headers，不是 OAuth 登录目标。
    /// transport 合法性仍由 <see cref="Validate"/> 单独判定。
    /// </summary>
    public static bool IsOAuth(McpServerConfig config)
        => string.Equals(config.Auth, OAuthAuthValue, StringComparison.OrdinalIgnoreCase);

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
