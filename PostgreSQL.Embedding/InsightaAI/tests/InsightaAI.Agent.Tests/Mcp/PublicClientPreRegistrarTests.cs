using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.OAuth;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// PublicClientPreRegistrar 单元测试：
/// 发现链（401 挑战 → 受保护资源元数据 → 授权服务器元数据）→ public client DCR（none）→ client_id 回存。
/// 回退契约：AS 不支持 none / 注册被拒 / 发现链断裂 → 返回 null（调用方回退 SDK 内置 DCR），绝不抛异常。
/// 全部网络行为经 stub HttpMessageHandler 驱动，无真实出口流量。
/// </summary>
public sealed class PublicClientPreRegistrarTests
{
    [Fact]
    public async Task HappyPath_RegistersPublicClient_AndReturnsClientId()
    {
        var handler = new StubHandler(req => req switch
        {
            // 精确匹配 MCP endpoint 路径：PRM URL（/.well-known/oauth-protected-resource/v2/mcp）
            // 同样以 /v2/mcp 结尾，不能用 EndsWith，否则 PRM 请求会误中本分支拿到 401。
            _ when req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/mcp" =>
                Challenge("https://as.test/.well-known/oauth-protected-resource/v2/mcp"),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-protected-resource") =>
                Json(HttpStatusCode.OK, """{"resource":"https://mcp.test/v2/mcp","authorization_servers":["https://as.test/tenant1"]}"""),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-authorization-server") =>
                Json(HttpStatusCode.OK, """{"issuer":"https://as.test/tenant1","registration_endpoint":"https://as.test/tenant1/dcr/register","token_endpoint_auth_methods_supported":["none","client_secret_post"]}"""),
            _ when req.Method == HttpMethod.Post =>
                Json(HttpStatusCode.Created, """{"client_id":"reg-123","redirect_uris":["http://localhost:53747/callback"]}"""),
            _ => throw new InvalidOperationException($"unexpected {req.Method} {req.RequestUri}"),
        });

        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);
        var config = new McpServerConfig
        {
            Name = "atlassian",
            Transport = "http",
            Endpoint = "https://mcp.test/v2/mcp",
            Auth = "oauth",
        };

        var state = await registrar.TryRegisterAsync(config, 53747, CancellationToken.None);

        // RFC 8414 path-insert：issuer 带路径时 well-known 插在 host 与路径之间（Atlassian 形态）。
        Assert.Contains(
            "GET https://as.test/.well-known/oauth-authorization-server/tenant1",
            handler.Calls);

        Assert.NotNull(state);
        Assert.Equal("reg-123", state!.ClientId);
        Assert.Null(state.ClientSecret);

        var post = handler.PostBodies.Single();
        Assert.Contains("\"token_endpoint_auth_method\":\"none\"", post);
        Assert.Contains("\"redirect_uris\":[\"http://localhost:53747/callback\"]", post);
        Assert.Contains("\"grant_types\":[\"authorization_code\",\"refresh_token\"]", post);
        Assert.Contains("\"response_types\":[\"code\"]", post);
        Assert.DoesNotContain("client_secret", post);
    }

    [Fact]
    public async Task AuthorizationServerWithoutNoneSupport_ReturnsNull_WithoutPosting()
    {
        var handler = new StubHandler(req => req switch
        {
            _ when req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/mcp" =>
                Challenge("https://as.test/.well-known/oauth-protected-resource/mcp"),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-protected-resource") =>
                Json(HttpStatusCode.OK, """{"authorization_servers":["https://as.test"]}"""),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-authorization-server") =>
                Json(HttpStatusCode.OK, """{"registration_endpoint":"https://as.test/register","token_endpoint_auth_methods_supported":["client_secret_post"]}"""),
            _ => throw new InvalidOperationException($"unexpected {req.Method} {req.RequestUri}"),
        });

        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);
        var config = HttpOAuthConfig();

        var state = await registrar.TryRegisterAsync(config, 12345, CancellationToken.None);

        // 服务器不支持 public client：留给 SDK 内置 DCR（Datadog 场景），预注册不发注册请求。
        Assert.Null(state);
        Assert.Empty(handler.PostBodies);
    }

    [Fact]
    public async Task RegistrationRejected_ReturnsNull_NotThrowing()
    {
        var handler = new StubHandler(req => req switch
        {
            _ when req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/mcp" =>
                Challenge("https://as.test/.well-known/oauth-protected-resource/mcp"),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-protected-resource") =>
                Json(HttpStatusCode.OK, """{"authorization_servers":["https://as.test"]}"""),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-authorization-server") =>
                Json(HttpStatusCode.OK, """{"registration_endpoint":"https://as.test/register","token_endpoint_auth_methods_supported":["none"]}"""),
            _ when req.Method == HttpMethod.Post =>
                Json(HttpStatusCode.BadRequest, """{"error":"invalid_client_metadata"}"""),
            _ => throw new InvalidOperationException($"unexpected {req.Method} {req.RequestUri}"),
        });

        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);

        var state = await registrar.TryRegisterAsync(HttpOAuthConfig(), 12345, CancellationToken.None);

        // Atlassian 400 形态：预注册失败必须静默回退，不能打断 SDK 建连链路。
        Assert.Null(state);
    }

    [Fact]
    public async Task EndpointWithoutResourceMetadataChallenge_ReturnsNull()
    {
        // 匿名请求不被 401 挑战（或挑战缺 resource_metadata）：发现链无法起步，直接回退。
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"jsonrpc":"2.0"}"""));
        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);

        var state = await registrar.TryRegisterAsync(HttpOAuthConfig(), 12345, CancellationToken.None);

        Assert.Null(state);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task ConfiguredScopes_ArePassedToRegistration()
    {
        string? postBody = null;
        var handler = new StubHandler(req => req switch
        {
            _ when req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/mcp" =>
                Challenge("https://as.test/.well-known/oauth-protected-resource/mcp"),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-protected-resource") =>
                Json(HttpStatusCode.OK, """{"authorization_servers":["https://as.test"]}"""),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-authorization-server") =>
                Json(HttpStatusCode.OK, """{"registration_endpoint":"https://as.test/register","token_endpoint_auth_methods_supported":["none"]}"""),
            _ when req.Method == HttpMethod.Post => CaptureBody(ref postBody, req),
            _ => throw new InvalidOperationException($"unexpected {req.Method} {req.RequestUri}"),
        });

        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);
        var config = HttpOAuthConfig() with { OauthScopes = ["read:jira-work", "offline_access"] };

        var state = await registrar.TryRegisterAsync(config, 12345, CancellationToken.None);

        Assert.NotNull(state);
        Assert.NotNull(postBody);
        Assert.Contains("\"scope\":\"read:jira-work offline_access\"", postBody);
    }

    [Fact]
    public async Task Cancellation_Propagates_DoesNotFallBack()
    {
        var handler = new StubHandler(_ => Challenge("https://as.test/.well-known/oauth-protected-resource/mcp"));
        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // 取消是宿主中止信号，不是注册失败：必须原样抛出，不能被吞成 null 回退。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => registrar.TryRegisterAsync(HttpOAuthConfig(), 12345, cts.Token));
    }

    [Fact]
    public async Task PathedIssuer_PathInsertMiss_FallsBackWithoutHostRootProbe()
    {
        // issuer 带路径但 path-insert 形态 404：候选集与 SDK 对齐——不再回退探 host 根，
        // 直接回退 SDK 内置 DCR（若 host 根发布了与 path-insert 不同的元数据，
        // 在那里预注册可能把经 SDK 可用的服务器翻转为空 secret 请求）。
        var handler = new StubHandler(req => req switch
        {
            _ when req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/mcp" =>
                Challenge("https://as.test/.well-known/oauth-protected-resource/mcp"),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-protected-resource") =>
                Json(HttpStatusCode.OK, """{"authorization_servers":["https://as.test/tenant1"]}"""),
            _ when req.RequestUri!.AbsolutePath == "/.well-known/oauth-authorization-server/tenant1" =>
                Json(HttpStatusCode.NotFound, """{"error":"not found"}"""),
            _ => throw new InvalidOperationException($"unexpected {req.Method} {req.RequestUri}"),
        });

        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);

        var state = await registrar.TryRegisterAsync(HttpOAuthConfig(), 12345, CancellationToken.None);

        Assert.Null(state);
        Assert.DoesNotContain(
            "GET https://as.test/.well-known/oauth-authorization-server",
            handler.Calls);
        Assert.Empty(handler.PostBodies);
    }

    [Fact]
    public async Task PathlessIssuer_UsesHostRootWellKnown()
    {
        // issuer 无路径：host 根形态的 well-known 直接可发现（RFC 8414 无路径形态）。
        var handler = new StubHandler(req => req switch
        {
            _ when req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/mcp" =>
                Challenge("https://as.test/.well-known/oauth-protected-resource/mcp"),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-protected-resource") =>
                Json(HttpStatusCode.OK, """{"authorization_servers":["https://as.test"]}"""),
            _ when req.RequestUri!.AbsolutePath == "/.well-known/oauth-authorization-server" =>
                Json(HttpStatusCode.OK, """{"registration_endpoint":"https://as.test/register","token_endpoint_auth_methods_supported":["none"]}"""),
            _ when req.Method == HttpMethod.Post =>
                Json(HttpStatusCode.Created, """{"client_id":"host-root-1"}"""),
            _ => throw new InvalidOperationException($"unexpected {req.Method} {req.RequestUri}"),
        });

        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);

        var state = await registrar.TryRegisterAsync(HttpOAuthConfig(), 12345, CancellationToken.None);

        Assert.NotNull(state);
        Assert.Equal("host-root-1", state!.ClientId);
        Assert.Contains(
            "GET https://as.test/.well-known/oauth-authorization-server",
            handler.Calls);
    }

    [Fact]
    public async Task NoneNotFirstInAuthMethods_ReturnsNull_WithoutPosting()
    {
        // pi 二轮 Minor 场景：none 在列表里但不排第一。门控必须对齐 SDK 的 First() 选择——
        // 此时预注册会让 SDK 以空 secret 发 token 请求，必须回退 SDK 内置 DCR。
        var handler = new StubHandler(req => req switch
        {
            _ when req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/mcp" =>
                Challenge("https://as.test/.well-known/oauth-protected-resource/mcp"),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-protected-resource") =>
                Json(HttpStatusCode.OK, """{"authorization_servers":["https://as.test"]}"""),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-authorization-server") =>
                Json(HttpStatusCode.OK, """{"registration_endpoint":"https://as.test/register","token_endpoint_auth_methods_supported":["client_secret_post","none"]}"""),
            _ => throw new InvalidOperationException($"unexpected {req.Method} {req.RequestUri}"),
        });

        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);

        var state = await registrar.TryRegisterAsync(HttpOAuthConfig(), 12345, CancellationToken.None);

        Assert.Null(state);
        Assert.Empty(handler.PostBodies);
    }

    [Fact]
    public async Task RegistrationResponseWithoutClientId_ReturnsNull()
    {
        var handler = new StubHandler(req => req switch
        {
            _ when req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/mcp" =>
                Challenge("https://as.test/.well-known/oauth-protected-resource/mcp"),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-protected-resource") =>
                Json(HttpStatusCode.OK, """{"authorization_servers":["https://as.test"]}"""),
            _ when req.RequestUri!.AbsolutePath.Contains("oauth-authorization-server") =>
                Json(HttpStatusCode.OK, """{"registration_endpoint":"https://as.test/register","token_endpoint_auth_methods_supported":["none"]}"""),
            _ when req.Method == HttpMethod.Post =>
                Json(HttpStatusCode.Created, """{"error":"server_error"}"""),
            _ => throw new InvalidOperationException($"unexpected {req.Method} {req.RequestUri}"),
        });

        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);

        // 200 但没有 client_id：预注册产物不可用，必须回退 SDK 内置注册。
        var state = await registrar.TryRegisterAsync(HttpOAuthConfig(), 12345, CancellationToken.None);

        Assert.Null(state);
    }

    [Fact]
    public async Task ChallengeWithoutResourceMetadataMarker_ReturnsNull()
    {
        // 401 但挑战缺 resource_metadata 参数：发现链无法起步，立即回退。
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer"));
        var handler = new StubHandler(_ => response);
        using var http = new HttpClient(handler);
        var registrar = new PublicClientPreRegistrar(http);

        var state = await registrar.TryRegisterAsync(HttpOAuthConfig(), 12345, CancellationToken.None);

        Assert.Null(state);
        Assert.Single(handler.Calls);
    }

    // ---- helpers ----

    private static McpServerConfig HttpOAuthConfig() => new()
    {
        Name = "probe-server",
        Transport = "http",
        Endpoint = "https://mcp.test/v2/mcp",
        Auth = "oauth",
    };

    private static HttpResponseMessage Challenge(string resourceMetadataUri)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Add(
            new AuthenticationHeaderValue("Bearer", $"resource_metadata=\"{resourceMetadataUri}\""));
        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage CaptureBody(ref string? captured, HttpRequestMessage request)
    {
        // 测试 responder 内联读 body：SendAsync stub 的请求内容仍可读（未被缓冲清空）。
        captured = request.Content is null ? null : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return Json(HttpStatusCode.Created, """{"client_id":"scope-1"}""");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        public List<string> PostBodies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add($"{request.Method} {request.RequestUri}");
            if (request.Method == HttpMethod.Post && request.Content is not null)
            {
                PostBodies.Add(request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            }

            return Task.FromResult(responder(request));
        }
    }
}
