namespace InsightaAI.Agent.Mcp.OAuth;

using ModelContextProtocol.Authentication;

/// <summary>
/// 按 server 生产 OAuth token 缓存（SDK <see cref="ITokenCache"/>）。
/// 抽象存在的目的：core 连接池只依赖本契约，持久化位置由宿主层决定
/// （CLI: ~/.insighta/mcp/{server}/oauth-tokens.json，desktop 未来可换自己的实现）。
/// </summary>
public interface IMcpTokenCacheFactory
{
    /// <summary>创建指定 server 的 token 缓存实现。同一 server 的多次调用应返回等价语义的缓存（共享同一份持久化数据）。</summary>
    ITokenCache CreateTokenCache(string serverName);
}
