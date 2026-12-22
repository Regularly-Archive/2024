using InsightaAI.Agent.Storage.Usage;

namespace InsightaAI.Agent.Tests.Usage;

/// <summary>临时 SQLite 数据库夹具：测试结束删除 .db / .db-wal / .db-shm，绝不触碰真实 insighta.db。</summary>
internal sealed class TempUsageDatabase : IDisposable
{
    public string Path { get; }
    public SqliteTokenUsageStore Store { get; }

    public TempUsageDatabase()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"insighta-usage-test-{Guid.NewGuid():N}.db");
        Store = new SqliteTokenUsageStore(Path);
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = Path + suffix;
            if (File.Exists(file))
            {
                try { File.Delete(file); }
                catch (IOException) { /* best-effort：SQLite 可能在其它平台短暂持有句柄 */ }
            }
        }
    }

    /// <summary>在临时库执行建表/seed SQL（用于建 sessions/projects 等 join 表）。</summary>
    public void ExecuteSql(string sql)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
