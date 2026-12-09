namespace InsightaAI.Agent.Storage.McpOAuth;

using InsightaAI.Agent.Mcp.OAuth;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Authentication;
using System.Globalization;

/// <summary>
/// SQLite 版 MCP OAuth 凭据存储（复用 insighta.db，表 mcp_oauth_credentials）。
/// 一张表同时承载 token（access/refresh/expiry）与授权状态（redirect_port/DCR client 凭据），
/// 身份键 = url|name|scope 三元组，按 core 的 <see cref="McpOAuthCredentialIdentity"/> 隔离。
/// 之所以表名用 credentials 而非 tokens：状态与 DCR 凭据同表同生命周期，tokens 过窄。
/// </summary>
public sealed class SqliteMcpOAuthCredentialStore : IMcpOAuthCredentialStore
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly object _schemaGate = new();
    private bool _schemaEnsured;

    public SqliteMcpOAuthCredentialStore(string databasePath)
    {
        // 惰性建库：构造只记录路径，首个真实读写才开库建表（见 EnsureSchemaOnce）。
        // 连接池/注册表要求无条件挂 store，但非 OAuth 场景从不产生 SQL——
        // 构造期开库会让纯 headers/stdio 配置每次启动都白写 insighta.db WAL。
        _databasePath = databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Cache = SqliteCacheMode.Private,
        }.ToString();
    }

    /// <summary>测试/卸载场景：释放 Microsoft.Data.Sqlite 的连接池以便删除数据库文件。</summary>
    public static void ClearPools() => SqliteConnection.ClearAllPools();

    public ITokenCache CreateTokenCache(McpOAuthCredentialIdentity identity)
    {
        EnsureSchemaOnce();
        return new SqliteTokenCache(_connectionString, IdentityKey(identity), identity);
    }

    public McpOAuthServerState? LoadState(McpOAuthCredentialIdentity identity)
    {
        EnsureSchemaOnce();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT redirect_port, client_id, client_secret
            FROM mcp_oauth_credentials
            WHERE identity_key = $key;
            """;
        cmd.Parameters.AddWithValue("$key", IdentityKey(identity));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new McpOAuthServerState
        {
            RedirectPort = ReadInt(reader, "redirect_port"),
            ClientId = ReadString(reader, "client_id"),
            ClientSecret = ReadString(reader, "client_secret"),
        };
    }

    public void SaveState(McpOAuthCredentialIdentity identity, McpOAuthServerState state)
    {
        EnsureSchemaOnce();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO mcp_oauth_credentials (identity_key, server_name, endpoint_url, scope,
                redirect_port, client_id, client_secret, created_at, updated_at)
            VALUES ($key, $server, $endpoint, $scope, $port, $clientId, $secret, $now, $now)
            ON CONFLICT(identity_key) DO UPDATE SET
                server_name = excluded.server_name,
                endpoint_url = excluded.endpoint_url,
                scope = excluded.scope,
                redirect_port = COALESCE(excluded.redirect_port, mcp_oauth_credentials.redirect_port),
                client_id = COALESCE(excluded.client_id, mcp_oauth_credentials.client_id),
                client_secret = COALESCE(excluded.client_secret, mcp_oauth_credentials.client_secret),
                updated_at = excluded.updated_at;
            """;
        BindIdentity(cmd.Parameters, identity);
        cmd.Parameters.AddWithValue("$port", (object?)state.RedirectPort ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$clientId", (object?)state.ClientId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$secret", (object?)state.ClientSecret ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    public Task<bool> ClearTokensAsync(McpOAuthCredentialIdentity identity, CancellationToken cancellationToken = default)
    {
        EnsureSchemaOnce();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE mcp_oauth_credentials
            SET access_token = NULL, refresh_token = NULL, token_type = NULL,
                expires_in = NULL, scope_granted = NULL, obtained_at = NULL, updated_at = $now
            WHERE identity_key = $key
              AND access_token IS NOT NULL;
            """;
        cmd.Parameters.AddWithValue("$key", IdentityKey(identity));
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        return Task.FromResult(cmd.ExecuteNonQuery() > 0);
    }

    public Task<bool> DeleteCredentialAsync(McpOAuthCredentialIdentity identity, CancellationToken cancellationToken = default)
    {
        EnsureSchemaOnce();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM mcp_oauth_credentials WHERE identity_key = $key;";
        cmd.Parameters.AddWithValue("$key", IdentityKey(identity));
        return Task.FromResult(cmd.ExecuteNonQuery() > 0);
    }

    public async Task<OAuthTokenStatusSnapshot> GetTokenStatusAsync(
        McpOAuthCredentialIdentity identity,
        CancellationToken cancellationToken = default)
    {
        EnsureSchemaOnce();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT access_token, refresh_token, expires_in, obtained_at
            FROM mcp_oauth_credentials
            WHERE identity_key = $key;
            """;
        cmd.Parameters.AddWithValue("$key", IdentityKey(identity));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new OAuthTokenStatusSnapshot(false, null);
        }

        var token = ReadString(reader, "access_token");
        if (string.IsNullOrEmpty(token))
        {
            return new OAuthTokenStatusSnapshot(false, null);
        }

        DateTimeOffset? validUntil = null;
        var expiresIn = ReadInt(reader, "expires_in");
        var obtained = ReadString(reader, "obtained_at");
        var hasRefreshToken = !string.IsNullOrEmpty(ReadString(reader, "refresh_token"));
        if (expiresIn is > 0 &&
            obtained is not null &&
            DateTimeOffset.TryParse(obtained, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            validUntil = parsed.AddSeconds(expiresIn.Value);
        }

        var isExpired = validUntil is { } until && until <= DateTimeOffset.UtcNow;
        return new OAuthTokenStatusSnapshot(true, validUntil, hasRefreshToken, isExpired);
    }

    /// <summary>暴露存储键格式（url|name|scope）仅供测试断言，公开面无需感知实现细节。</summary>
    internal string GetIdentityKey(McpOAuthCredentialIdentity identity) => IdentityKey(identity);

    private static string IdentityKey(McpOAuthCredentialIdentity identity)
        => $"{identity.EndpointUrl}|{identity.ServerName}|{identity.Scope}";

    private static void BindIdentity(SqliteParameterCollection parameters, McpOAuthCredentialIdentity identity)
    {
        parameters.AddWithValue("$key", IdentityKey(identity));
        parameters.AddWithValue("$server", identity.ServerName);
        parameters.AddWithValue("$endpoint", identity.EndpointUrl);
        parameters.AddWithValue("$scope", identity.Scope);
    }

    private static string? ReadString(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static int? ReadInt(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
    }

    private static long? ReadLong(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    /// <summary>惰性建库门禁：并发首访经 double-checked lock 保证恰好执行一次。</summary>
    private void EnsureSchemaOnce()
    {
        if (Volatile.Read(ref _schemaEnsured))
        {
            return;
        }

        lock (_schemaGate)
        {
            if (_schemaEnsured)
            {
                return;
            }

            EnsureSchema();
            _schemaEnsured = true;
        }
    }

    private void EnsureSchema()
    {
        var dir = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode = WAL;";
            pragma.ExecuteScalar();
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS mcp_oauth_credentials (
                identity_key   TEXT PRIMARY KEY,
                server_name    TEXT NOT NULL,
                endpoint_url   TEXT NOT NULL,
                scope          TEXT NOT NULL,
                token_type     TEXT,
                access_token   TEXT,
                refresh_token  TEXT,
                expires_in     INTEGER,
                scope_granted  TEXT,
                obtained_at    TEXT,
                redirect_port  INTEGER,
                client_id      TEXT,
                client_secret  TEXT,
                created_at     TEXT NOT NULL,
                updated_at     TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private sealed class SqliteTokenCache(
        string connectionString,
        string key,
        McpOAuthCredentialIdentity identity) : ITokenCache
    {
        public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO mcp_oauth_credentials (identity_key, server_name, endpoint_url, scope,
                    token_type, access_token, refresh_token, expires_in, scope_granted, obtained_at,
                    created_at, updated_at)
                VALUES ($key, $server, $endpoint, $scope, $type, $access, $refresh, $expires, $granted, $obtained, $now, $now)
                ON CONFLICT(identity_key) DO UPDATE SET
                    token_type = excluded.token_type,
                    access_token = excluded.access_token,
                    -- RFC 6749 token 响应不带 refresh_token 即沿用旧值；轮换时新值非空直接覆盖。
                    refresh_token = COALESCE(excluded.refresh_token, mcp_oauth_credentials.refresh_token),
                    expires_in = excluded.expires_in,
                    scope_granted = excluded.scope_granted,
                    obtained_at = excluded.obtained_at,
                    updated_at = excluded.updated_at;
                """;
            // Identity columns are supplied by SaveState before the flow; fill placeholders defensively.
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$server", identity.ServerName);
            cmd.Parameters.AddWithValue("$endpoint", identity.EndpointUrl);
            cmd.Parameters.AddWithValue("$scope", identity.Scope);
            cmd.Parameters.AddWithValue("$type", (object?)tokens.TokenType ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$access", (object?)tokens.AccessToken ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$refresh", (object?)tokens.RefreshToken ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$expires", (object?)tokens.ExpiresIn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$granted", (object?)tokens.Scope ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$obtained", tokens.ObtainedAt.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT token_type, access_token, refresh_token, expires_in, scope_granted, obtained_at
                FROM mcp_oauth_credentials
                WHERE identity_key = $key AND access_token IS NOT NULL;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var obtained = ReadString(reader, "obtained_at");
            return new TokenContainer
            {
                TokenType = ReadString(reader, "token_type") ?? "Bearer",
                AccessToken = ReadString(reader, "access_token")!,
                RefreshToken = ReadString(reader, "refresh_token"),
                ExpiresIn = ReadInt(reader, "expires_in"),
                Scope = ReadString(reader, "scope_granted"),
                ObtainedAt = obtained is not null && DateTimeOffset.TryParse(
                    obtained, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed
                    : default,
            };
        }
    }
}
