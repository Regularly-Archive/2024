namespace InsightaAI.Agent.Cli.Services.AgentHost;

using InsightaAI.Agent.Mcp.OAuth;
using InsightaAI.Agent.Storage.McpOAuth;

/// <summary>
/// MCP OAuth 凭据存储的唯一构造点。
/// token / refresh_token / DCR client_secret 属敏感信息，默认落 SQLite（~/.insighta/insighta.db
/// 的 mcp_oauth_credentials 表），不写明文 JSON 文件。
/// 同一实例无状态（每次读写都开连接），多消费点可安全共享。
/// </summary>
public static class McpOAuthStoreFactory
{
    /// <summary>默认用户级数据库路径（与会话/项目索引同库）。</summary>
    public static string DefaultDatabasePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".insighta", "insighta.db");

    /// <summary>创建默认（SQLite）存储。宿主与命令面共用此入口，避免各自 new。</summary>
    public static IMcpOAuthCredentialStore CreateDefault() => new SqliteMcpOAuthCredentialStore(DefaultDatabasePath);

    /// <summary>测试与迁移场景：指定数据库路径。</summary>
    public static IMcpOAuthCredentialStore Create(string databasePath)
        => new SqliteMcpOAuthCredentialStore(databasePath);
}
