using InsightaAI.Agent.Mcp.Local;
using System.Net;
using System.Text;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// McpAuthProbe / McpAuthProbeHandler 单元测试：
/// 401 记录与正文透传（buffer 重装）、200 不记录、多次 401 取最后一次、正文截断、
/// RenderFailureMessage 拼接（原始 401 前置，最终异常原文保留）。
/// 请求经 HttpClient 发送（DelegatingHandler.SendAsync 为 protected）。
/// </summary>
public sealed class McpAuthProbeTests
{
    [Fact]
    public async Task Unauthorized_Records_Body_And_Passes_Response_Through()
    {
        var probe = new McpAuthProbe();
        var response = JsonUnauthorized("""{"message":"oauth token is invalid (cached)"}""");
        using var client = ProbedClient(probe, _ => response);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test/mcp");

        using var actual = await client.SendAsync(request);

        // 透传完整性：SDK 侧拿到的是重新 buffer 的同正文、同 Content-Type、同状态码。
        Assert.Equal(HttpStatusCode.Unauthorized, actual.StatusCode);
        Assert.NotNull(actual.Content);
        var reread = await actual.Content.ReadAsStringAsync();
        Assert.Equal("""{"message":"oauth token is invalid (cached)"}""", reread);
        Assert.Equal("application/json", actual.Content.Headers.ContentType?.MediaType);

        Assert.True(probe.HasUnauthorizedFailure);
        Assert.Equal("""{"message":"oauth token is invalid (cached)"}""", probe.InitialUnauthorizedBody);
    }

    [Fact]
    public async Task Success_Response_Does_Not_Record()
    {
        var probe = new McpAuthProbe();
        using var client = ProbedClient(probe, _ => new HttpResponseMessage(HttpStatusCode.OK));

        using var actual = await client.GetAsync("https://example.test/mcp");

        Assert.Equal(HttpStatusCode.OK, actual.StatusCode);
        Assert.False(probe.HasUnauthorizedFailure);
        Assert.Null(probe.InitialUnauthorizedBody);
    }

    [Fact]
    public async Task Multiple_Unauthorized_Responses_Keep_First()
    {
        // keep-first：首个 401 来自受保护资源（根因答复），发现链后续 401 不得覆盖（pi review M2）。
        var probe = new McpAuthProbe();
        using var client = ProbedClient(probe, path => JsonUnauthorized(
            path.Contains("second")
                ? """{"error":"second"}"""
                : """{"error":"first"}"""));

        using (var first = await client.GetAsync("https://example.test/.well-known/first"))
        {
            Assert.Equal("""{"error":"first"}""", (await first.Content.ReadAsStringAsync()).Trim());
        }

        using (var second = await client.GetAsync("https://example.test/.well-known/second"))
        {
            Assert.Equal("""{"error":"second"}""", (await second.Content.ReadAsStringAsync()).Trim());
        }

        Assert.Equal("""{"error":"first"}""", probe.InitialUnauthorizedBody);
    }

    [Fact]
    public void Render_Failure_Prepends_Initial_401()
    {
        var probe = new McpAuthProbe();
        probe.RecordUnauthorized("""{"message":"访问令牌无效或已过期"}""");

        var message = probe.RenderFailureMessage("Response status code does not indicate success: 403 (Forbidden)");

        Assert.Equal(
            """initial HTTP 401: {"message":"访问令牌无效或已过期"}; """ +
            "then: Response status code does not indicate success: 403 (Forbidden)",
            message);
    }

    [Fact]
    public void Render_Without_401_Returns_Fallback_Unchanged()
    {
        var probe = new McpAuthProbe();

        var message = probe.RenderFailureMessage("No connection could be made");

        Assert.Equal("No connection could be made", message);
    }

    [Fact]
    public void Record_Truncates_Long_Body()
    {
        var probe = new McpAuthProbe();
        probe.RecordUnauthorized(new string('x', 600));

        var recorded = probe.InitialUnauthorizedBody;

        Assert.NotNull(recorded);
        Assert.Equal(501, recorded.Length); // 500 + 尾部省略号
        Assert.EndsWith("…", recorded);
    }

    private static HttpResponseMessage JsonUnauthorized(string body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        return response;
    }

    /// <summary>probe handler 必须真实挂进管道（DelegatingHandler.SendAsync 为 protected，借 HttpClient 驱动）。</summary>
    private static HttpClient ProbedClient(McpAuthProbe probe, Func<string, HttpResponseMessage> responder)
        => new(new McpAuthProbeHandler(new StubHandler(responder), probe));

    /// <summary>按请求 URI 选择响应，便于同一实例服务多个请求。</summary>
    private sealed class StubHandler(Func<string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request.RequestUri?.PathAndQuery ?? string.Empty));
    }
}
