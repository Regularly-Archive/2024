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
        ValidateOAuthConfig(config);

        // 键 = name + endpoint + scope：同名服务器在不同 scope/endpoint 下各自独立连接。
        var key = ConnectionKey(config);
        var lazyTask = _connections.GetOrAdd(key, _ => new Lazy<Task<McpClient>>(() => CreateClientAsync(config)));

        try
        {
            return await lazyTask.Value;
        }
        catch
        {
            // 故障自清：一次 OAuth 超时/绑定失败不得在进程内永久缓存为毒丸。
            _connections.TryRemove(key, out _);
            throw;
        }
    }

    public async Task<IList<McpClientTool>> ListToolsAsync(McpServerConfig config, CancellationToken cancellationToken = default)
    {
        var key = ConnectionKey(config);
        if (_toolCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var client = await GetConnectionAsync(config, cancellationToken);
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        _toolCache[key] = tools;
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
        foreach (var kvp in _connections)
        {
            if (!kvp.Key.StartsWith($"{serverName}|", StringComparison.Ordinal)) continue;
            if (_connections.TryRemove(kvp.Key, out var lazyTask) &&
                lazyTask.IsValueCreated && lazyTask.Value.IsCompletedSuccessfully)
            {
                await lazyTask.Value.Result.DisposeAsync();
            }
            _toolCache.TryRemove(kvp.Key, out _);
        }
    }

    public async Task ClearAsync()
    {
        foreach (var kvp in _connections)
        {
            if (kvp.Value.IsValueCreated && kvp.Value.Value.IsCompletedSuccessfully)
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

    private static string ConnectionKey(McpServerConfig config)
    {
        var scope = string.IsNullOrWhiteSpace(config.Scope) ? "global" : config.Scope.Trim().ToLowerInvariant();
        return $"{config.Name}|{config.Endpoint ?? string.Empty}|{scope}";
    }

    /// <summary>
    /// 纵深防御：即使调用方绕过 CLI 命令面直接构造 pool，非法 transport × auth 组合也硬失败，
    /// 绝不静默降级为静态 headers 或制造「假成功」。
    /// </summary>
    private static void ValidateOAuthConfig(McpServerConfig config)
    {
        var error = McpOAuthValidation.Validate(config);
        if (error is not null)
        {
            throw new ArgumentException(error, nameof(config));
        }
    }

    private async Task<McpClient> CreateClientAsync(McpServerConfig config)
    {
        IClientTransport transport = config.Transport.ToLower() switch
        {
            "stdio" => CreateStdioTransport(config),
            "http" or "sse" => CreateHttpTransport(config),
            _ => throw new ArgumentException($"Unsupported transport type: {config.Transport}")
        };

        // OAuth 授权码流程的浏览器往返会消耗 SDK 默认 60s initialize 窗口，给握手独立预算。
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

        // 显式配置驱动：auth 缺省/null = 静态 Headers；"oauth" = OAuth 授权码 + PKCE。
        if (string.Equals(config.Auth, McpOAuthValidation.OAuthAuthValue, StringComparison.OrdinalIgnoreCase))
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

        var identity = McpOAuthValidation.CreateIdentity(config);
        var state = _oauthStateStore.LoadState(identity);

        // 绑定时机提前到 client 构造阶段：授权回调发生在几十秒甚至几分钟后，
        // 若那时才绑定，探测过的端口可能已被占用（并行 login 场景直接绑定失败）。
        LoopbackAuthListener? reservedListener = null;
        var port = state?.RedirectPort;
        if (port is not null)
        {
            if (!LoopbackAuthListener.TryCreate(port.Value, out reservedListener))
            {
                // 端口被占：丢弃旧注册，换端口重新 DCR（mcp-remote 同款策略）。
                state = null;
            }
        }
        if (reservedListener is null)
        {
            port = LoopbackAuthListener.FindAvailablePort();
            while (!LoopbackAuthListener.TryCreate(port.Value, out reservedListener))
            {
                port = LoopbackAuthListener.FindAvailablePort();
            }
        }

        var newState = (state ?? new McpOAuthServerState()) with { RedirectPort = port };
        _oauthStateStore.SaveState(identity, newState);

        // 存注册凭据的通道回写：SDK DCR 成功后立即回存 client_id/secret，
        // 下次复用跳过动态注册（Datadog 预注册客户端场景会写入 SDK 提供的 id）。
        async Task CaptureRegistration(DynamicClientRegistrationResponse response, CancellationToken _)
        {
            var merged = newState with
            {
                ClientId = string.IsNullOrWhiteSpace(response.ClientId) ? newState.ClientId : response.ClientId,
                ClientSecret = string.IsNullOrWhiteSpace(response.ClientSecret) ? newState.ClientSecret : response.ClientSecret,
            };
            if (!string.Equals(merged.ClientId, newState.ClientId, StringComparison.Ordinal) ||
                !string.Equals(merged.ClientSecret, newState.ClientSecret, StringComparison.Ordinal))
            {
                _oauthStateStore.SaveState(identity, merged);
            }
        }

        return new ClientOAuthOptions
        {
            RedirectUri = new Uri($"http://localhost:{port}/callback"),
            ClientId = state?.ClientId,
            ClientSecret = state?.ClientSecret,
            Scopes = config.OauthScopes,
            TokenCache = _tokenCacheFactory.CreateTokenCache(identity),
            DynamicClientRegistration = new DynamicClientRegistrationOptions
            {
                ResponseDelegate = CaptureRegistration,
            },
            AuthorizationRedirectDelegate = (authorizationUri, _, cancellationToken) =>
                AuthorizeViaBrowserAsync(config.Name, reservedListener, authorizationUri, cancellationToken),
        };
    }

    private static async Task<string?> AuthorizeViaBrowserAsync(
        string serverName,
        LoopbackAuthListener listener,
        Uri authorizationUri,
        CancellationToken cancellationToken)
    {
        LoopbackAuthListener.OpenBrowser(authorizationUri);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(LoopbackAuthListener.DefaultTimeoutSeconds));

        try
        {
            return await listener.WaitForCodeAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Timed out waiting for OAuth authorization of server '{serverName}' " +
                $"({LoopbackAuthListener.DefaultTimeoutSeconds}s). Complete the authorization in the browser and retry, " +
                $"or run 'insighta mcp login {serverName}' to authorize proactively.");
        }
    }
}
