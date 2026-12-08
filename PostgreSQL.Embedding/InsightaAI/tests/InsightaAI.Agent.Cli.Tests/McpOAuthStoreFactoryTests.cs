using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Storage.McpOAuth;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// 存储后端构造契约：默认 SQLite（token 不落明文文件）。
/// 宿主经 AgentCreationOptions.McpOAuthStore 注入；工厂只是唯一构造点，不做环境变量开关。
/// </summary>
public class McpOAuthStoreFactoryTests
{
    [Fact]
    public void CreateDefault_ReturnsSqliteStore()
    {
        var store = McpOAuthStoreFactory.CreateDefault();

        Assert.IsType<SqliteMcpOAuthCredentialStore>(store);
    }

    [Fact]
    public void Create_WithCustomPath_ReturnsSqliteStore()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mcpoauthfactory_{Guid.NewGuid():N}", "insighta.db");
        try
        {
            var store = McpOAuthStoreFactory.Create(dbPath);

            Assert.IsType<SqliteMcpOAuthCredentialStore>(store);
        }
        finally
        {
            SqliteMcpOAuthCredentialStore.ClearPools();
            var dir = Path.GetDirectoryName(dbPath);
            if (dir is not null && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DefaultDatabasePath_PointsToInsightaDb()
    {
        Assert.EndsWith(
            Path.Combine(".insighta", "insighta.db"),
            McpOAuthStoreFactory.DefaultDatabasePath);
    }
}
