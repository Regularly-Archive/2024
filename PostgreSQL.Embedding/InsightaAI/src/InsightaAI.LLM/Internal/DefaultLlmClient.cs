using System.Runtime.CompilerServices;
using System.Text.Json;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;

namespace InsightaAI.LLM.Internal;

/// <summary>
/// 默认 LLM 客户端实现
/// </summary>
internal class DefaultLlmClient : ILlmClient
{
    private readonly IProviderAdapter _adapter;
    private readonly ProviderConfig _config;
    private readonly IReadOnlyList<ILlmRequestMiddleware> _requestMiddlewares;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger? _logger;
    private bool _disposed;

    public string AdapterName => _adapter.Name;
    public bool SupportsReasoning => _adapter.SupportsReasoning;

    public DefaultLlmClient(
        IProviderAdapter adapter,
        ProviderConfig config,
        HttpClient? httpClient = null,
        IEnumerable<ILlmRequestMiddleware>? requestMiddlewares = null,
        ILogger? logger = null)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _requestMiddlewares = requestMiddlewares?.ToArray() ?? [];
        _ownsHttpClient = httpClient == null;
        _httpClient = httpClient ?? new HttpClient();
        _logger = logger;
    }

    public LlmStream Streaming(LlmRequest request)
    {
        var events = StreamEventsAsync(request);
        return new LlmStreamImpl(events, _logger);
    }

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        request = ProcessRequest(request);
        var httpRequest = _adapter.CreateRequest(request, _config, stream: false);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        var element = JsonSerializer.Deserialize<JsonElement>(json);

        return _adapter.ParseResponse(element);
    }

    private async IAsyncEnumerable<StreamEvent> StreamEventsAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        request = ProcessRequest(request);
        // 创建 HTTP 请求
        var httpRequest = _adapter.CreateRequest(request, _config, stream: request.Stream);

        // 发送请求
        HttpResponseMessage? response = null;
        Exception? requestError = null;

        try
        {
            response = await _httpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (Exception ex)
        {
            requestError = ex;
        }

        // 处理请求错误
        if (requestError != null)
        {
            // 断路器打开是暂时状态（BreakDuration 后自动半开试探），语义上可恢复；
            // 消息改写为人话，原始异常保留为 InnerException 供日志排查。
            if (requestError is BrokenCircuitException)
            {
                _logger?.LogWarning(
                    "LLM request rejected by open circuit breaker (provider={Provider}, model={Model}); " +
                    "the circuit auto-recovers after the break duration",
                    _adapter.Name, request.Model);

                requestError = new HttpRequestException(
                    $"LLM request temporarily rejected by the open circuit breaker " +
                    $"(endpoint failures tripped the circuit); it usually auto-recovers within seconds. " +
                    $"[{_adapter.Name}/{request.Model}]",
                    requestError);
            }

            yield return new ErrorEvent
            {
                Error = requestError,
                Recoverable = requestError is HttpRequestException { InnerException: BrokenCircuitException }
            };
            yield return new DoneEvent { Reason = DoneReason.Error };
            yield break;
        }

        // 处理 HTTP 错误
        if (response == null || !response.IsSuccessStatusCode)
        {
            var errorBody = response != null
                ? await response.Content.ReadAsStringAsync(cancellationToken)
                : "No response received";

            yield return new ErrorEvent
            {
                Error = new HttpRequestException(
                    $"API request failed with status {response?.StatusCode}: {errorBody}"),
                Recoverable = response?.StatusCode is
                    System.Net.HttpStatusCode.TooManyRequests or
                    System.Net.HttpStatusCode.ServiceUnavailable
            };
            yield return new DoneEvent { Reason = DoneReason.Error };
            yield break;
        }

        // 发送开始事件
        yield return new StreamStartEvent
        {
            Model = request.Model,
            Provider = _adapter.Name
        };

        // 解析 SSE 流
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        string? eventType = null;
        var dataBuffer = new System.Text.StringBuilder();

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            Exception? readError = null;

            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                line = null;
                readError = new OperationCanceledException();
            }
            catch (Exception ex)
            {
                line = null;
                readError = ex;
            }

            // 处理读取错误
            if (readError is OperationCanceledException)
            {
                yield return new DoneEvent { Reason = DoneReason.Aborted };
                yield break;
            }
            if (readError != null)
            {
                yield return new DoneEvent { Reason = DoneReason.Error };
                yield break;
            }

            if (line == null)
            {
                // 流结束
                break;
            }

            // 解析 SSE 格式（兼容有无空格: "event: foo" 和 "event:foo"）
            else if (line.StartsWith("event:"))
            {
                eventType = line[(line.IndexOf(':') + 1)..].Trim();
            }
            else if (line.StartsWith("data:"))
            {
                dataBuffer.AppendLine(line[(line.IndexOf(':') + 1)..]);
            }
            else if (string.IsNullOrEmpty(line) && dataBuffer.Length > 0)
            {
                // 空行表示事件结束，处理数据
                var data = dataBuffer.ToString().Trim();
                dataBuffer.Clear();

                if (data == "[DONE]")
                {
                    yield return new DoneEvent { Reason = DoneReason.Complete };
                    yield break;
                }

                StreamEvent? parsedEvent = null;
                try
                {
                    var jsonElement = JsonSerializer.Deserialize<JsonElement>(data);
                    parsedEvent = _adapter.ParseStreamEvent(eventType ?? "message", jsonElement);
                }
                catch (JsonException)
                {
                    // 跳过无法解析的事件
                    eventType = null;
                    continue;
                }

                if (parsedEvent is CompositeStreamEvent composite)
                {
                    // 复合事件（如 Gemini functionCall 的 Start+End 对）在泵边界展开为
                    // 标准事件序列，下游（Agent / CLI / desktop）只消费标准事件。
                    // 复合内按约定不携带 DoneEvent / StreamStartEvent；违规项过滤并告警
                    // （静默吞 Done 会掩盖上游违约，仍转发则绕过 Done 处理产生双 Done）。
                    foreach (var evt in composite.Events)
                    {
                        if (evt is StreamStartEvent or DoneEvent)
                        {
                            _logger?.LogWarning(
                                "CompositeStreamEvent contains {EventType}, violating the composite contract; filtered at pump boundary.",
                                evt.Type);
                            continue;
                        }

                        yield return evt;
                    }

                    eventType = null;
                    continue;
                }

                if (parsedEvent != null)
                {
                    // The client owns the protocol-level start event emitted after the HTTP
                    // response succeeds. Some providers also expose a provider-specific start
                    // frame (Anthropic message_start, Responses response.created); forwarding
                    // both produces duplicate StreamStartEvents for one request.
                    if (parsedEvent is not StreamStartEvent)
                        yield return parsedEvent;

                    if (parsedEvent is DoneEvent)
                    {
                        yield break;
                    }
                }

                eventType = null;
            }
        }

        // 如果循环正常结束但没有 DoneEvent：流被上游提前掐断（网络 EOF/服务器断连），
        // 没有任何 finish 信号。伪装 Complete 保持行为兼容，但必须留痕——此时若流中
        // 有 tool call，其参数极可能残缺（#59 同族）。带内的 DoneEvent.Source 标注
        // （区分 Provider Done vs 本兜底）见设计文档 Phase 1，暂未落地。
        _logger?.LogWarning(
            "LLM stream ended without a DoneEvent (EOF fallback); synthesizing {Reason}. Truncated tool-call arguments are likely if the stream was mid-arguments.",
            nameof(DoneReason.Complete));
        yield return new DoneEvent { Reason = DoneReason.Complete };
    }

    private LlmRequest ProcessRequest(LlmRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var middleware in _requestMiddlewares)
            request = middleware.Invoke(request) ?? throw new InvalidOperationException($"{middleware.GetType().Name} returned a null LLM request.");

        return request;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }
}
