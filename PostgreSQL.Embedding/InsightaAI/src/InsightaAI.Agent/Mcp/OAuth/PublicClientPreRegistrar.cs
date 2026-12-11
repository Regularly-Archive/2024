using InsightaAI.Agent.Mcp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Mcp.OAuth;

/// <summary>
/// Public client 预注册器：对「授权服务器支持 <c>token_endpoint_auth_method=none</c>」的服务器，
/// 在 SDK 建连前按 RFC 7591 自行完成动态注册，把 client_id 回存状态供 SDK 复用，让 SDK 跳过其内置 DCR。
/// </summary>
/// <remarks>
/// 动机：MCP C# SDK（1.3.0）的内置 DCR 硬编码 <c>token_endpoint_auth_method=client_secret_post</c>
/// （csharp-sdk issue #1611），而 Atlassian 等授权服务器对 MCP 客户端只接受 public client
/// （PKCE + none）——SDK 内置注册被服务端 400 拒绝，整条授权链路无法启动。
/// 预注册成功后 SDK 以已有 ClientId 建连，token 认证方法取服务器元数据
/// <c>TokenEndpointAuthMethodsSupported.First()</c>（1.3.0 无 options 指定口，缺失列表时 SDK 默认
/// client_secret_post）；本类只在 First() 恰为 "none" 时才注册，保证预注册与 SDK 的实际选择一致——
/// "none" 不在首位的服务器必须回退 SDK 内置 DCR，否则空 secret 的 token 请求会破坏原本可用的服务器。
/// 任何一步失败（网络、发现链断裂、注册被拒）都返回 null，调用方回退 SDK 内置 DCR
/// ——Datadog 等接受 client_secret_post 的服务器维持现状不受影响。
/// </remarks>
public sealed class PublicClientPreRegistrar
{
    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;

    /// <remarks>注入的 HttpClient 由调用方所有并释放；自建实例随实例废弃（短生命周期场景）。</remarks>
    public PublicClientPreRegistrar(HttpClient? httpClient = null, ILoggerFactory? loggerFactory = null)
    {
        _httpClient = httpClient ?? new HttpClient();
        _logger = loggerFactory is null
            ? NullLogger.Instance
            : loggerFactory.CreateLogger<PublicClientPreRegistrar>();
    }

    /// <summary>
    /// 尝试为 <paramref name="config"/> 完成 public client 预注册。
    /// 返回携带 ClientId 的状态；返回 null 表示不应/未能预注册（调用方回退 SDK 内置 DCR）。
    /// 取消（<see cref="OperationCanceledException"/>）照常传播，不视为失败。
    /// </summary>
    public async Task<McpOAuthServerState?> TryRegisterAsync(
        McpServerConfig config, int redirectPort, CancellationToken cancellationToken)
    {
        try
        {
            var registration = await DiscoverRegistrationEndpointAsync(config, cancellationToken).ConfigureAwait(false);
            if (registration is null)
            {
                LogFallback(config.Name, "authorization server discovery found no DCR endpoint whose first advertised auth method is 'none'");
                return null;
            }

            var (registrationEndpoint, scope) = registration.Value;
            var clientId = await RegisterPublicClientAsync(config.Name, registrationEndpoint, redirectPort, scope, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(clientId))
            {
                LogFallback(config.Name, "public client registration did not yield a client_id");
                return null;
            }

            _logger.LogInformation(
                "Pre-registered public OAuth client for MCP server '{ServerName}' (client_id={ClientId}).",
                config.Name, clientId);
            return new McpOAuthServerState { ClientId = clientId };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogFallback(config.Name, $"pre-registration failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>MCP 资源 → 授权服务器发现链：401 挑战 → 受保护资源元数据 → 授权服务器元数据。</summary>
    private async Task<(Uri RegistrationEndpoint, string? Scope)?> DiscoverRegistrationEndpointAsync(
        McpServerConfig config, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(config.Endpoint))
        {
            return null;
        }

        var probe = await ProbeResourceMetadataUriAsync(config, cancellationToken).ConfigureAwait(false);
        if (probe is null)
        {
            LogFallback(config.Name, "no WWW-Authenticate resource_metadata challenge from the MCP endpoint");
            return null;
        }

        var (resourceMetadataUri, challengeScope) = probe.Value;
        var resourceMetadata = await GetJsonAsync<ProtectedResourceMetadataDoc>(resourceMetadataUri, cancellationToken)
            .ConfigureAwait(false);
        if (resourceMetadata?.AuthorizationServers is not { Length: > 0 } servers)
        {
            LogFallback(config.Name,
                $"could not fetch or no authorization servers in protected resource metadata at '{resourceMetadataUri}'");
            return null;
        }

        foreach (var issuer in servers)
        {
            foreach (var wellKnownUri in GetWellKnownUris(issuer))
            {
                var metadata = await GetJsonAsync<AuthorizationServerMetadataDoc>(wellKnownUri, cancellationToken)
                    .ConfigureAwait(false);
                if (metadata?.RegistrationEndpoint is not { Length: > 0 } registrationEndpoint)
                {
                    continue;
                }

                // SDK 跳过 DCR 后按 TokenEndpointAuthMethodsSupported.First() 选认证方法（缺失列表时
                // 默认 client_secret_post）。门控必须对齐 SDK 的实际选择：只有 First() 恰为 none 时
                // 预注册才安全——"none" 排在后面的服务器上预注册会让 SDK 以空 secret 发 token 请求，
                // 把原本经 SDK DCR（client_secret_post）可用的服务器弄坏。
                var first = metadata.TokenEndpointAuthMethodsSupported?.FirstOrDefault();
                if (!string.Equals(first, PublicAuthMethod, StringComparison.Ordinal))
                {
                    LogFallback(config.Name,
                        $"authorization server '{issuer}' would have the SDK fall back to '{first ?? "client_secret_post (SDK default)"}' " +
                        $"token endpoint auth; leaving registration to the SDK");
                    continue;
                }

                // 镜像 SDK GetScopeParameter 优先级：challenge scope → PRM scopes_supported → 显式配置，
                // 避免预注册 scope 与 SDK 后续授权请求 scope 不一致（AS 强制 scope ⊆ registered 时会失败）。
                var scope = challengeScope
                    ?? (resourceMetadata.ScopesSupported is { Length: > 0 } supported
                        ? string.Join(" ", supported)
                        : null)
                    ?? (config.OauthScopes is { Length: > 0 } configured
                        ? string.Join(" ", configured)
                        : null);
                return (new Uri(registrationEndpoint), scope);
            }
        }

        return null;
    }

    private const string PublicAuthMethod = "none";

    /// <summary>
    /// 对 MCP 端点发匿名 GET，期待 401 挑战中的
    /// <c>WWW-Authenticate: Bearer resource_metadata="..."</c>（RFC 9728 / MCP 授权规范），
    /// 顺手提取挑战中的 <c>scope="..."</c>（SDK 的 scope 优先级第一级）。
    /// 非 401 或头缺失时返回 null（回退信号）。
    /// </summary>
    private async Task<(Uri MetadataUri, string? ChallengeScope)?> ProbeResourceMetadataUriAsync(
        McpServerConfig config, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, config.Endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
        {
            return null;
        }

        var challenge = response.Headers.WwwAuthenticate.ToString();
        const string marker = "resource_metadata=\"";
        var start = challenge.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = challenge.IndexOf('"', start);
        if (end < 0 || !Uri.TryCreate(challenge[start..end], UriKind.Absolute, out var metadataUri))
        {
            return null;
        }

        const string scopeMarker = "scope=\"";
        var scopeStart = challenge.IndexOf(scopeMarker, StringComparison.OrdinalIgnoreCase);
        string? challengeScope = null;
        if (scopeStart >= 0)
        {
            scopeStart += scopeMarker.Length;
            var scopeEnd = challenge.IndexOf('"', scopeStart);
            if (scopeEnd > scopeStart)
            {
                challengeScope = challenge[scopeStart..scopeEnd];
            }
        }

        return (metadataUri, challengeScope);
    }

    /// <summary>
    /// RFC 8414：issuer 含路径时 well-known 插在 host 与路径之间（Atlassian 形态）；
    /// issuer 无路径时探 host 根形态。候选集刻意与 SDK 的探测面对齐（pi 二轮 Nit）：
    /// 带路径 issuer 不回退 host 根——若在那里发布了与 path-insert 不同的元数据，
    /// 预注册可能把经 SDK DCR 可用的 confidential 服务器翻转为空 secret 的 public 请求。
    /// </summary>
    private static IEnumerable<Uri> GetWellKnownUris(string issuer)
    {
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri) ||
            issuerUri.Scheme is not ("http" or "https"))
        {
            yield break;
        }

        var hostRoot = issuerUri.GetLeftPart(UriPartial.Authority);
        var path = issuerUri.AbsolutePath.TrimEnd('/');
        if (path.Length > 0)
        {
            yield return new Uri($"{hostRoot}/.well-known/oauth-authorization-server{path}");
        }
        else
        {
            yield return new Uri($"{hostRoot}/.well-known/oauth-authorization-server");
        }
    }

    /// <summary>按 RFC 7591 注册 public client；与 SDK 内置请求的唯一语义差异就是 auth method = none。</summary>
    private async Task<string?> RegisterPublicClientAsync(
        string serverName, Uri registrationEndpoint, int redirectPort, string? scope, CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["client_name"] = "insighta-cli",
            ["redirect_uris"] = new[] { $"http://localhost:{redirectPort}/callback" },
            ["grant_types"] = new[] { "authorization_code", "refresh_token" },
            ["response_types"] = new[] { "code" },
            ["token_endpoint_auth_method"] = PublicAuthMethod,
            ["scope"] = scope,
        };

        using var content = new StringContent(
            JsonSerializer.Serialize(payload, WriteOptions),
            new MediaTypeHeaderValue("application/json"));
        using var response = await _httpClient.PostAsync(registrationEndpoint, content, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            LogFallback(serverName, $"registration endpoint '{registrationEndpoint}' returned {(int)response.StatusCode}");
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var registered = await JsonSerializer.DeserializeAsync<RegistrationResponseDoc>(stream, ReadOptions, cancellationToken)
            .ConfigureAwait(false);
        return registered?.ClientId;
    }

    private async Task<T?> GetJsonAsync<T>(Uri uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return default;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(stream, ReadOptions, cancellationToken).ConfigureAwait(false);
    }

    private void LogFallback(string? serverName, string reason)
    {
        if (serverName is null)
        {
            _logger.LogDebug("Public client pre-registration skipped: {Reason}.", reason);
        }
        else
        {
            _logger.LogDebug(
                "Public client pre-registration skipped for MCP server '{ServerName}': {Reason}. Falling back to SDK dynamic client registration.",
                serverName, reason);
        }
    }

    private sealed record ProtectedResourceMetadataDoc(
        [property: JsonPropertyName("authorization_servers")] string[]? AuthorizationServers,
        [property: JsonPropertyName("scopes_supported")] string[]? ScopesSupported);

    private sealed record AuthorizationServerMetadataDoc(
        [property: JsonPropertyName("registration_endpoint")] string? RegistrationEndpoint,
        [property: JsonPropertyName("token_endpoint_auth_methods_supported")] string[]? TokenEndpointAuthMethodsSupported);

    private sealed record RegistrationResponseDoc(
        [property: JsonPropertyName("client_id")] string? ClientId);
}
