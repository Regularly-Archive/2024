using System.Net;
using System.Text;

namespace InsightaAI.Agent.Mcp.Local;

/// <summary>
/// 建连期间捕获的 HTTP 401 上下文（原始认证失败的正文），供失败诊断透出。
/// auto 协商（mcp-oauth-auth-design.md §7）下 401 触发 SDK 内建发现链，最终异常往往只剩
/// 发现链的最后一跳——如 WAF 对 /.well-known/* 探测的 403——服务器关于「令牌无效」的
/// 原始答复被遮蔽（瑞幸 token 过期事件实证，2026-12-14）。
/// </summary>
public sealed class McpAuthProbe
{
    private const int MaxBodyLength = 500;

    private volatile string? _initial401Body;

    /// <summary>最近一次 401 响应正文（截断到 <see cref="MaxBodyLength"/>）；多次 401 取最后一次。</summary>
    public string? InitialUnauthorizedBody => _initial401Body;

    public bool HasUnauthorizedFailure => _initial401Body is not null;

    internal void RecordUnauthorized(string body)
    {
        _initial401Body = Truncate(body);
    }

    /// <summary>把捕获的原始 401 拼进最终异常消息；未捕获到 401 时原样返回。</summary>
    public string RenderFailureMessage(string fallbackMessage)
    {
        return HasUnauthorizedFailure
            ? $"initial HTTP 401: {_initial401Body}; then: {fallbackMessage}"
            : fallbackMessage;
    }

    private static string Truncate(string body)
    {
        body = body.Trim();
        return body.Length <= MaxBodyLength ? body : body[..MaxBodyLength] + "…";
    }
}

/// <summary>
/// 透传型 DelegatingHandler：记录 401 响应正文后原样返回。401 正文读出后重新 buffer——
/// HTTP content 流只能消费一次，不重装会让 SDK 侧拿到空响应。只观察不拦截，绝不改变请求/响应行为。
/// </summary>
public sealed class McpAuthProbeHandler : DelegatingHandler
{
    private readonly McpAuthProbe _probe;

    /// <summary>生产构造：自建 HttpClientHandler 链。</summary>
    public McpAuthProbeHandler(McpAuthProbe probe)
        : base(new HttpClientHandler())
    {
        _probe = probe;
    }

    /// <summary>测试构造：注入假 inner handler。</summary>
    public McpAuthProbeHandler(HttpMessageHandler innerHandler, McpAuthProbe probe)
        : base(innerHandler)
    {
        _probe = probe;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || response.Content is null)
        {
            return response;
        }

        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            response.Content = new StringContent(
                body,
                Encoding.UTF8,
                response.Content.Headers.ContentType?.MediaType ?? "text/plain");
            _probe.RecordUnauthorized(body);
        }
        catch
        {
            // 读取失败不干扰响应透传；诊断信息缺失可接受。
        }

        return response;
    }
}
