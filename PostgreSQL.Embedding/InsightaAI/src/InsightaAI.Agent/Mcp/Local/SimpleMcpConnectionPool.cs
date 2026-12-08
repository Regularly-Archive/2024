using InsightaAI.Agent.Mcp.OAuth;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using System.Collections.Concurrent;

namespace InsightaAI.Agent.Mcp.Local;

/// <summary>
/// 简单的 MCP 连接池实现（CLI 场景）
/// 按需连接，无后台清理线程
/// </summary>
public class SimpleMcpConnectionPool : IMcpConnectionPool
{
    private readonly ConcurrentDictionary<string, Lazy<Task<McpClient>>> _connections = new();
    private readonly ConcurrentDictionary<string, IList<McpClientTool>> _toolCache = new();
    private readonly IMcpTokenCacheFactory? _tokenCacheFactory;
    private readonly IMcpOAuthStateStore? _oauthStateStore;

    public SimpleMcpConnectionPool(
        IMcpTokenCacheFactory? tokenCacheFactory = null,
        IMcpOAuthStateStore? oauthStateStore = null)
    {
        _tokenCacheFactory = tokenCacheFactory;
        _oauthStateStore = oauthStateStore;
    }

    public async Task<McpClient> GetConnectionAsync(McpServerConfig config, CancellationToken cancellationToken = default)
    {
        var lazyTask = _connections.GetOrAdd(config.Name, _ => new Lazy<Task<McpClient>>(() => CreateClientAsync(config)));
        return await lazyTask.Value;
    }

    public async Task<IList<McpClientTool>> ListToolsAsync(McpServerConfig config, CancellationToken cancellationToken = default)
    {
        if (_toolCache.TryGetValue(config.Name, out var cached))
        {
            return cached;
        }

        var client = await GetConnectionAsync(config, cancellationToken);
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        _toolCache[config.Name] = tools;
        return tools;
    }

    public async Task<McpToolCallResult> CallToolAsync(McpServerConfig config, string toolName, Dictionary<string, object> arguments, CancellationToken cancellationToken = default)
    {
        var client = await GetConnectionAsync(config, cancellationToken);
        var args = arguments.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value);
        var result = await client.CallToolAsync(toolName, args, cancellationToken: cancellationToken);

        var text = string.Join("\n", result.Content.Where(c => c.Type == "text").Select(c => c.ToString()));

        var metadata = new Dictionary<string, object?>
        {
            ["mcp.session.id"] = client.SessionId,
            ["mcp.server.name"] = client.ServerInfo?.Name,
            ["mcp.server.version"] = client.ServerInfo?.Version,
            ["mcp.server.title"] = client.ServerInfo?.Title,
            ["mcp.server.description"] = client.ServerInfo?.Description,
        };

        return new McpToolCallResult
        {
            Text = text,
            IsError = result.IsError.HasValue ? result.IsError.Value : false,
            Metadata = metadata,
        };
    }

    public async Task RemoveAsync(string serverName)
    {
        if (_connections.TryRemove(serverName, out var lazyTask))
        {
            if (lazyTask.IsValueCreated && lazyTask.Value.IsCompletedSuccessfully == true)
            {
                await lazyTask.Value.Result.DisposeAsync();
            }
        }
        _toolCache.TryRemove(serverName, out _);
    }

    public async Task ClearAsync()
    {
        foreach (var kvp in _connections)
        {
            if (kvp.Value.IsValueCreated && kvp.Value.Value.IsCompletedSuccessfully == true)
            {
                await kvp.Value.Value.Result.DisposeAsync();
            }
        }
        _connections.Clear();
        _toolCache.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await ClearAsync();
    }

    private async Task<McpClient> CreateClientAsync(McpServerConfig config)
    {
        IClientTransport transport = config.Transport.ToLower() switch
        {
            "stdio" => CreateStdioTransport(config),
            "http" or "sse" => CreateHttpTransport(config),
            _ => throw new ArgumentException($"Unsupported transport type: {config.Transport}")
        };

        // OAuth authorization-code flow can spend minutes in the browser before the MCP
        // initialize handshake starts. SDK's default 60s initialization timeout counts from
        // transport creation, so keep a generous budget for this lazy client creation.
        var options = new McpClientOptions
        {
            InitializationTimeout = TimeSpan.FromMinutes(5),
        };
        return await McpClient.CreateAsync(transport, options);
    }

    private static IClientTransport CreateStdioTransport(McpServerConfig config)
    {
        if (string.IsNullOrEmpty(config.Command))
        {
            throw new ArgumentException("Command is required for stdio transport");
        }

        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = config.Name,
            Command = config.Command,
            Arguments = config.Args ?? [],
            EnvironmentVariables = config.Env
        });
    }

    private IClientTransport CreateHttpTransport(McpServerConfig config)
    {
        if (string.IsNullOrEmpty(config.Endpoint))
        {
            throw new ArgumentException("Endpoint is required for http transport");
        }

        var options = new HttpClientTransportOptions
        {
            Name = config.Name,
            Endpoint = new Uri(config.Endpoint),
            AdditionalHeaders = config.Headers
        };

        // 显式配置驱动：auth 缺省/null = 非认证场景（静态 Headers）；"oauth" = OAuth 授权码 + PKCE。
        // 不做自动探测——headers 服务器的 401 多半是 API key 配错，自动切 OAuth 会把排障引向歧途。
        if (string.Equals(config.Auth, "oauth", StringComparison.OrdinalIgnoreCase))
        {
            options.OAuth = BuildOAuthOptions(config);
        }

        return new HttpClientTransport(options);
    }

    private ClientOAuthOptions BuildOAuthOptions(McpServerConfig config)
    {
        if (_tokenCacheFactory is null || _oauthStateStore is null)
        {
            throw new InvalidOperationException(
                $"Server '{config.Name}' is configured with auth=oauth, but no OAuth support is registered " +
                "(IMcpTokenCacheFactory / IMcpOAuthStateStore). Register them at the host layer.");
        }

        // 端口必须跨进程稳定：授权服务器按 client 登记 redirect_uris，换端口导致授权回调失败。
        // 首次授权选定后立即持久化（授权完成前进程崩溃也能保证端口一致）。
        var state = _oauthStateStore.LoadState(config.Name);
        var port = state?.RedirectPort;
        if (port is null)
        {
            port = LoopbackAuthListener.FindAvailablePort();
            _oauthStateStore.SaveState(config.Name, (state ?? new McpOAuthServerState()) with { RedirectPort = port });
        }

        return new ClientOAuthOptions
        {
            RedirectUri = new Uri($"http://localhost:{port}/callback"),
            // 有 DCR 回存凭据则复用（跳过重复动态注册）；不填由 SDK 自动走 DCR
            ClientId = state?.ClientId,
            ClientSecret = state?.ClientSecret,
            // 不填 Scopes 时 SDK 使用 protected resource 元数据广告的 scopes
            Scopes = config.OauthScopes,
            TokenCache = _tokenCacheFactory.CreateTokenCache(config.Name),
            AuthorizationRedirectDelegate = (authorizationUri, _, cancellationToken) =>
                AuthorizeViaBrowserAsync(config.Name, port.Value, authorizationUri, cancellationToken),
        };
    }

    private static async Task<string?> AuthorizeViaBrowserAsync(string serverName, int port, Uri authorizationUri, CancellationToken cancellationToken)
    {
        LoopbackAuthListener.OpenBrowser(authorizationUri);

        using var listener = new LoopbackAuthListener(port);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(LoopbackAuthListener.DefaultTimeoutSeconds));

        try
        {
            return await listener.WaitForCodeAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 授权等待超时（外部未取消）：转为引导性错误，避免宿主中止语义（OCE）被滥用为业务超时
            throw new InvalidOperationException(
                $"Timed out waiting for OAuth authorization of server '{serverName}' " +
                $"({LoopbackAuthListener.DefaultTimeoutSeconds}s). Complete the authorization in the browser and retry, " +
                $"or run 'insighta mcp login {serverName}' to authorize proactively.");
        }
    }
}
