using InsightaAI.Agent.Mcp.OAuth;
using Microsoft.Extensions.Logging;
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
    private static readonly TimeSpan DisposeWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, ConnectionEntry> _connections = new();
    private readonly ConcurrentDictionary<string, IList<McpClientTool>> _toolCache = new();

    // 建连失败时若捕获到原始 401（auto 协商发现链遮蔽根因，见 McpAuthProbe），按连接键留存
    // 供 mcp test 等诊断方读取；下次建连成功时移除。上限 = 失败过的 server 数，无需额外清理。
    private readonly ConcurrentDictionary<string, McpAuthProbe> _authProbes = new();
    private readonly IMcpTokenCacheFactory? _tokenCacheFactory;
    private readonly IMcpOAuthStateStore? _oauthStateStore;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly Lazy<PublicClientPreRegistrar> _preRegistrar;
    private readonly bool _ownsOAuthHttpClient;
    private HttpClient? _oauthHttpClient;

    public SimpleMcpConnectionPool(
        IMcpTokenCacheFactory? tokenCacheFactory = null,
        IMcpOAuthStateStore? oauthStateStore = null,
        HttpClient? oauthHttpClient = null,
        ILoggerFactory? loggerFactory = null)
    {
        _tokenCacheFactory = tokenCacheFactory;
        _oauthStateStore = oauthStateStore;
        _loggerFactory = loggerFactory;
        _ownsOAuthHttpClient = oauthHttpClient is null;
        _oauthHttpClient = oauthHttpClient;
        _preRegistrar = new Lazy<PublicClientPreRegistrar>(CreatePreRegistrar);
    }

    private PublicClientPreRegistrar CreatePreRegistrar()
    {
        if (_oauthHttpClient is null)
        {
            _oauthHttpClient = new HttpClient();
        }

        return new PublicClientPreRegistrar(_oauthHttpClient, _loggerFactory);
    }

    public async Task<McpClient> GetConnectionAsync(McpServerConfig config, CancellationToken cancellationToken = default)
    {
        ValidateOAuthConfig(config);

        // 键 = name + endpoint + scope：同名服务器在不同 scope/endpoint 下各自独立连接。
        // 建连必须发生在 Lazy factory 内：ConcurrentDictionary.GetOrAdd 的 value factory 允许被并发
        // 执行多次（只保留一个结果），在里面启动建连会给同一 server spawn 多个 transport / 浏览器授权。
        // ExecutionAndPublication 保证同一 Lazy 只执行一次，并发冷启动因此只有一个建连者。
        var key = ConnectionKey(config);
        var entry = _connections.GetOrAdd(key, _ => new ConnectionEntry(this, key, config));

        // 调用方预算只约束「等待」，取消不移除、不取消共享建连：建连预算归 ClearAsync/RemoveAsync 管。
        // 否则 list_mcp_tools 的短超时会把在途 OAuth 授权踢掉并触发重复建连。
        return await entry.Connection.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 建连任务自持生命周期：登记 CTS、失败毒丸自清、终态释放 CTS。
    /// 所有等待者（含首个调用方）取消都不改变这里的清理路径。
    /// </summary>
    private async Task<McpClient> CreateTrackedAsync(string key, McpServerConfig config, ConnectionEntry entry)
    {
        var creationCts = new CancellationTokenSource();
        entry.AttachCreationCts(creationCts);
        try
        {
            var client = await CreateClientAsync(config, creationCts.Token).ConfigureAwait(false);

            // 建连期间条目被 Clear/Remove 摘掉时不得把 client 留在无人持有的缓存里，直接释放。
            if (!_connections.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw new OperationCanceledException("MCP connection was cleared while being established.");
            }

            return client;
        }
        catch
        {
            // 毒丸自清：一次 OAuth 超时/绑定失败不得在进程内永久缓存；KVP 重载保证只移除本条目，
            // 不会误删并发新建的健康条目。
            _connections.TryRemove(KeyValuePair.Create(key, entry));
            throw;
        }
        finally
        {
            // 只有真正摘下 CTS 的一方负责释放；ClearAsync 已取走时由它取消并释放。
            entry.TakeCreationCts()?.Dispose();
        }
    }

    /// <summary>
    /// 启动建连并挂一个只观察异常的 continuation：等待者可能全部取消（如 --timeout），
    /// 没有它时任务的 fault 会成为 UnobservedTaskException。
    /// </summary>
    private Task<McpClient> StartAndObserve(string key, McpServerConfig config, ConnectionEntry entry)
    {
        var task = CreateTrackedAsync(key, config, entry);
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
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

    private async Task DisposeEntryAsync(ConnectionEntry entry)
    {
        // 先摘 CTS 再取消：建连侧的 finally 通过同一门户取走并释放，保证恰好一次 Dispose，
        // 不会出现「Cancel 撞上已释放的 CTS」。
        var creationCts = entry.TakeCreationCts();
        if (creationCts is null)
        {
            // CTS 为 null：建连尚未开始（factory 未执行）或已结束。
            // 前者无可清理；后者按终态释放——注意不能用 Lazy.IsValueCreated 判「已开始」，
            // 它在 factory 执行期间仍为 false，会误把在途建连当成未开始。
            if (entry.HasCompleted && entry.Connection.IsCompletedSuccessfully)
            {
                await entry.Connection.Result.DisposeAsync();
            }
            return;
        }

        try
        {
            creationCts.Cancel();
        }
        catch (AggregateException)
        {
            // 取消回调异常不影响清理，取消信号已发出。
        }

        // CTS 非 null 说明 factory 已执行，读取 Connection 不会触发新的建连。
        var task = entry.Connection;
        try
        {
            if (task.IsCompleted)
            {
                // 已失败/已取消：无 client 可释放。
                if (task.IsCompletedSuccessfully)
                {
                    await task.Result.DisposeAsync();
                }
                return;
            }

            var client = await task.WaitAsync(DisposeWaitTimeout);
            await client.DisposeAsync();
        }
        catch (TimeoutException)
        {
            // 建连不响应取消：不能让 DisposeAsync 无限挂住，也不能让随后成功的 client 泄漏。
            _ = DisposeWhenCompletedAsync(task);
        }
        catch
        {
            // 清理路径吞掉建连异常；该异常已由 GetConnectionAsync 的调用方观察。
        }
        finally
        {
            creationCts.Dispose();
        }
    }

    private static async Task DisposeWhenCompletedAsync(Task<McpClient> task)
    {
        try
        {
            var client = await task.ConfigureAwait(false);
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // 建连失败/取消：无可释放资源。
        }
    }

    public async Task RemoveAsync(string serverName)
    {
        foreach (var kvp in _connections)
        {
            if (!kvp.Key.StartsWith($"{serverName}|", StringComparison.Ordinal)) continue;
            if (_connections.TryRemove(kvp.Key, out var entry))
            {
                await DisposeEntryAsync(entry);
            }
            _toolCache.TryRemove(kvp.Key, out _);
            _authProbes.TryRemove(kvp.Key, out _);
        }
    }

    public async Task ClearAsync()
    {
        foreach (var kvp in _connections)
        {
            if (_connections.TryRemove(kvp.Key, out var entry))
            {
                await DisposeEntryAsync(entry);
            }
        }
        _toolCache.Clear();
        _authProbes.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await ClearAsync();

        // 仅释放池自建的 HttpClient；调用方注入的归调用方所有。
        if (_ownsOAuthHttpClient)
        {
            _oauthHttpClient?.Dispose();
            _oauthHttpClient = null;
        }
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

    private async Task<McpClient> CreateClientAsync(McpServerConfig config, CancellationToken cancellationToken)
    {
        // OAuth 授权码流程的浏览器往返会消耗 SDK 默认 60s initialize 窗口，给握手独立预算。
        var options = new McpClientOptions
        {
            InitializationTimeout = TimeSpan.FromMinutes(5),
        };

        // Loopback listener 的生命周期必须覆盖全部退出路径：
        // 缓存 token 有效（委托不被调用）/ 构造中途失败 / 授权完成后，监听器都要释放。
        // auto 协商（mcp-oauth-auth-design.md §7）：HTTP 传输一律装配 OAuth provider——
        // 缓存命中直连、401 由 SDK 内建协商升级；auth 配置字段已移除（元培拍板 2026-12-14）。
        var isOAuth = McpOAuthValidation.IsOAuthCapable(config);
        OAuthListenerLease? lease = isOAuth ? await AcquireOAuthLeaseAsync(config, cancellationToken).ConfigureAwait(false) : null;
        HttpClient? probeHttpClient = null;
        var probe = new McpAuthProbe();
        try
        {
            IClientTransport transport;
            if (isOAuth)
            {
                // 401 探测 handler 只挂在 OAuth 路径：auto 协商下发现链失败会遮蔽原始 401，
                // stdio / 无 OAuth 路径没有 401 语义，保持 SDK 默认行为零开销。
                probeHttpClient = new HttpClient(new McpAuthProbeHandler(probe));
                transport = CreateHttpTransport(config, lease, probeHttpClient);
            }
            else
            {
                transport = config.Transport.ToLower() switch
                {
                    "stdio" => CreateStdioTransport(config),
                    "http" or "sse" => CreateHttpTransport(config, lease, probeHttpClient),
                    _ => throw new ArgumentException($"Unsupported transport type: {config.Transport}")
                };
            }

            var client = await McpClient.CreateAsync(transport, options, cancellationToken: cancellationToken);
            _authProbes.TryRemove(ConnectionKey(config), out _);
            return client;
        }
        catch
        {
            if (probe.HasUnauthorizedFailure)
            {
                _authProbes[ConnectionKey(config)] = probe;
            }

            // 建连失败时 SDK 尚未接管 ownsHttpClient:true 的实例；显式释放（幂等）。
            probeHttpClient?.Dispose();
            throw;
        }
        finally
        {
            lease?.DisposeIfNotConsumed();
        }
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

    private IClientTransport CreateHttpTransport(
        McpServerConfig config, OAuthListenerLease? lease, HttpClient? httpClient)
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
        if (lease is not null)
        {
            options.OAuth = lease.Options;
        }

        // ownsHttpClient:true：连接成功后由 SDK 随 transport 释放；建连失败的释放由 CreateClientAsync 兜底。
        // httpClient 为 null 时保持 SDK 默认构造（无 401 探测路径不经过此参数）。
        return httpClient is not null
            ? new HttpClientTransport(options, httpClient, loggerFactory: null, ownsHttpClient: true)
            : new HttpClientTransport(options);
    }

    /// <summary>
    /// 读取建连失败时捕获的原始 401 上下文（auto 协商发现链会遮蔽根因，见 <see cref="McpAuthProbe"/>）。
    /// 供 mcp test 等诊断方在 catch 中调用；连接成功后记录即被清除。
    /// </summary>
    public bool TryGetInitialAuthFailure(McpServerConfig config, out string? initial401Body)
    {
        initial401Body = null;
        if (_authProbes.TryGetValue(ConnectionKey(config), out var probe) && probe.HasUnauthorizedFailure)
        {
            initial401Body = probe.InitialUnauthorizedBody;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 绑定 loopback 监听器并组装 OAuth 选项。监听器的所有权归 lease：
    /// 授权委托完成后由委托方释放，否则由 <see cref="CreateClientAsync"/> 的 finally 兜底。
    /// </summary>
    private async Task<OAuthListenerLease> AcquireOAuthLeaseAsync(McpServerConfig config, CancellationToken cancellationToken)
    {
        if (_tokenCacheFactory is null || _oauthStateStore is null)
        {
            throw new InvalidOperationException(
                $"Server '{config.Name}' requires OAuth support (auto negotiation), but no OAuth support is registered " +
                "(IMcpTokenCacheFactory / IMcpOAuthStateStore). Register them at the host layer.");
        }

        var identity = McpOAuthValidation.CreateIdentity(config);
        var state = _oauthStateStore.LoadState(identity);

        // 取消已发生：不再绑定端口/弹浏览器。提前失败也避免异常路径遗留监听器。
        cancellationToken.ThrowIfCancellationRequested();

        // 绑定时机提前到 client 构造阶段：授权回调发生在几十秒甚至几分钟后，
        // 若那时才绑定，探测过的端口可能已被占用（并行 login 场景直接绑定失败）。
        LoopbackAuthListener? reservedListener = null;
        try
        {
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

            // SDK 内置 DCR 硬编码 token_endpoint_auth_method=client_secret_post（csharp-sdk #1611），
            // Atlassian 等只接受 public client（PKCE + none）的授权服务器会 400 拒绝，整条授权链路起不来。
            // 无凭据时先按 public client 预注册并把 client_id 存入状态——SDK 见到 ClientId 即跳过内置注册；
            // 预注册失败（发现链断裂 / 服务器不支持 none / 注册被拒）回退 SDK 内置 DCR，
            // Datadog 等接受 client_secret_post 的服务器维持现状。
            if (string.IsNullOrWhiteSpace(newState.ClientId))
            {
                var preRegistered = await _preRegistrar.Value
                    .TryRegisterAsync(config, port.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (preRegistered is not null)
                {
                    // 预注册的 redirect_uris 绑定本次绑定的端口，端口复用语义与 CaptureRegistration 一致。
                    newState = preRegistered with { RedirectPort = port };
                }
            }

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

            var listener = reservedListener!;
            var lease = new OAuthListenerLease(listener);
            // SDK 可能只把建连 token 传进 transport，不保证透传到授权委托。
            // 这里以建连 token 为准注册委托；若取消已发生，立即终止，不再打开浏览器。
            cancellationToken.ThrowIfCancellationRequested();
            AuthorizationRedirectDelegate authorize = async (authorizationUri, _, delegateToken) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, delegateToken);
                return await AuthorizeViaBrowserAsync(config.Name, lease, authorizationUri, linked.Token);
            };

            var oauthOptions = new ClientOAuthOptions
            {
                RedirectUri = new Uri($"http://localhost:{port}/callback"),
                // 必须取合并后的 newState（预注册成功时 state 仍为 null / 旧值）。
                ClientId = newState.ClientId,
                ClientSecret = newState.ClientSecret,
                Scopes = config.OauthScopes,
                TokenCache = _tokenCacheFactory.CreateTokenCache(identity),
                DynamicClientRegistration = new DynamicClientRegistrationOptions
                {
                    ResponseDelegate = CaptureRegistration,
                },
                AuthorizationRedirectDelegate = authorize,
            };
            lease.Options = oauthOptions;
            return lease;
        }
        catch
        {
            // 绑定成功但后续失败（取消 / 状态写失败等）：lease 尚未交给 CreateClientAsync，
            // 这里必须兜底释放监听器，否则端口泄漏到进程结束。
            reservedListener?.Dispose();
            throw;
        }
    }

    private static async Task<string?> AuthorizeViaBrowserAsync(
        string serverName,
        OAuthListenerLease lease,
        Uri authorizationUri,
        CancellationToken cancellationToken)
    {
        try
        {
            LoopbackAuthListener.OpenBrowser(authorizationUri);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(LoopbackAuthListener.DefaultTimeoutSeconds));

            return await lease.Listener.WaitForCodeAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Timed out waiting for OAuth authorization of server '{serverName}' " +
                $"({LoopbackAuthListener.DefaultTimeoutSeconds}s). Complete the authorization in the browser and retry, " +
                $"or run 'insighta mcp login {serverName}' to authorize proactively.");
        }
        finally
        {
            // 监听器使命随授权等待结束（成功/超时/取消）；标记已消费让 CreateClientAsync
            // 的兜底释放跳过，保证恰好释放一次。
            lease.MarkConsumed();
        }
    }

    /// <summary>
    /// OAuth loopback 监听器的生命周期租约：<see cref="AcquireOAuthLeaseAsync"/> 绑定监听器后创建。
    /// 授权委托完成时 <see cref="OAuthListenerLease.MarkConsumed"/>（内部释放）；
    /// 委托未被调用（缓存 token 有效 / 构造失败）时由 <see cref="CreateClientAsync"/> 的 finally 兜底。
    /// 所有路径恰好释放一次。
    /// </summary>
    private sealed class OAuthListenerLease : IDisposable
    {
        private LoopbackAuthListener? _listener;
        private bool _disposed;

        public OAuthListenerLease(LoopbackAuthListener listener) => _listener = listener;

        public ClientOAuthOptions Options { get; set; } = null!;

        public LoopbackAuthListener Listener => _listener!;

        public void MarkConsumed() => Dispose();

        public void DisposeIfNotConsumed()
        {
            if (!_disposed)
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            _listener?.Dispose();
            _listener = null;
            _disposed = true;
        }
    }

    /// <summary>
    /// 单个 key 的连接条目：Lazy 持有建连任务（并发只执行一次），并独占建连 CTS 的生命周期。
    /// CTS 只能在「创建侧 finally」或「清理侧」其中一方被取走并释放，避免 Cancel/Dispose 竞争。
    /// </summary>
    private sealed class ConnectionEntry
    {
        private readonly Lazy<Task<McpClient>> _lazy;
        private CancellationTokenSource? _creationCts;

        public ConnectionEntry(SimpleMcpConnectionPool pool, string key, McpServerConfig config)
        {
            _lazy = new Lazy<Task<McpClient>>(
                () => pool.StartAndObserve(key, config, this),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <summary>
        /// Lazy factory 已执行（值已产生）。注意 factory 返回的是热任务，因此它不代表建连已完成；
        /// 执行期间该值为 false，也不能当「已开始」用——判断在途请用 CTS 是否存在。
        /// </summary>
        public bool HasCompleted => _lazy.IsValueCreated;

        public Task<McpClient> Connection => _lazy.Value;

        /// <summary>建连仍在途且持有 CTS（供测试断言；运行时只通过 Attach/Take 操作）。</summary>
        public bool HasActiveCreation => Volatile.Read(ref _creationCts) is not null;

        public void AttachCreationCts(CancellationTokenSource cts)
            => Interlocked.Exchange(ref _creationCts, cts);

        public CancellationTokenSource? TakeCreationCts()
            => Interlocked.Exchange(ref _creationCts, null);
    }
}
