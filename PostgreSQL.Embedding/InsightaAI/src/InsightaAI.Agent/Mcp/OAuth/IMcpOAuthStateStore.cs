namespace InsightaAI.Agent.Mcp.OAuth;

/// <summary>
/// OAuth 授权跨进程复用的持久化状态（redirect 端口、DCR client 凭据）。
/// 端口必须稳定：授权服务器按 client 登记 redirect_uris，换端口会导致授权回调 400。
/// </summary>
public interface IMcpOAuthStateStore
{
    /// <summary>读取 server 级授权状态；无记录（从未授权过）返回 null。</summary>
    McpOAuthServerState? LoadState(string serverName);

    /// <summary>保存 server 级授权状态（整体覆盖）。</summary>
    void SaveState(string serverName, McpOAuthServerState state);
}

/// <summary>server 级 OAuth 授权状态。</summary>
public record McpOAuthServerState
{
    /// <summary>loopback 回调端口（首次授权时选定，此后复用）</summary>
    public int? RedirectPort { get; init; }

    /// <summary>DCR 回存的 client id（有则后续授权跳过重复动态注册）</summary>
    public string? ClientId { get; init; }

    /// <summary>DCR 回存的 client secret（公共客户端通常为空）</summary>
    public string? ClientSecret { get; init; }
}
