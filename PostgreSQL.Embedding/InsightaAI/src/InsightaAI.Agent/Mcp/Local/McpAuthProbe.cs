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

    /// <summary>
    /// 失败 message 的拼接格式（契约 mcp-cli-contract.md §8.4）。
    /// 生产（McpCommand.TestAsync）与测试共用此常量，杜绝格式串双写漂移（pi review 2026-12-14 M5）。
    /// </summary>
    public const string Initial401MessageFormat = "initial HTTP 401: {0}; then: {1}";

    private volatile string? _initial401Body;

    /// <summary>
    /// 第一次 401 的响应正文（截断到 <see cref="MaxBodyLength"/>）。取 FIRST 而非 LAST：
    /// 首个 401 来自受保护资源本身（如 /mcp），是「令牌无效」的根因答复；发现链后续跳
    /// （/.well-known/*、token endpoint）若也返回 401 属于协商过程噪音，不得覆盖根因
    /// （pi review 2026-12-14 M2）。
    /// </summary>
    public string? InitialUnauthorizedBody => _initial401Body;

    public bool HasUnauthorizedFailure => _initial401Body is not null;

    internal void RecordUnauthorized(string body)
    {
        // keep-first：根因语义，见 InitialUnauthorizedBody 注释。
        if (_initial401Body is null)
        {
            _initial401Body = Truncate(body);
        }
    }

    /// <summary>把捕获的原始 401 拼进最终异常消息；未捕获到 401 时原样返回。</summary>
    public string RenderFailureMessage(string fallbackMessage)
    {
        return HasUnauthorizedFailure
            ? string.Format(Initial401MessageFormat, _initial401Body, fallbackMessage)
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

        var originalContent = response.Content;
        try
        {
            var body = await originalContent.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            response.Content = new StringContent(
                body,
                Encoding.UTF8,
                originalContent.Headers.ContentType?.MediaType ?? "text/plain");
            // 原引用 dispose：归还底层连接流，避免悬挂到 GC（pi review 2026-12-14 M4）。
            originalContent.Dispose();
            _probe.RecordUnauthorized(body);
        }
        catch
        {
            // 读取失败不干扰响应透传；诊断信息缺失可接受。
            // 未替换成功时保留原 Content（不 dispose——SDK 仍要消费它）。
        }

        // 保真度边界（pi review 2026-12-14 N7，有意为之不补齐）：重装的 Content 只保留
        // Media Type（charset 归一 utf-8），其余 content headers（Content-Encoding 等）不复制。
        // 401 响应以明文 JSON/HTML 为主，gzip 压缩的 401 极罕见且 handler 无自动解压——
        // 若未来出现，ReadAsStringAsync 的产物本就不可读，SDK 侧拿到重装正文不会更糟。

        return response;
    }
}
