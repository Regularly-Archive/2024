using InsightaAI.LLM.Abstractions;
using InsightaAI.Agent.Abstractions;
using InsightaAI.LLM.Models;

namespace InsightaAI.Tests.Shared;

/// <summary>
/// Mock LLM Client for testing
/// </summary>
public class MockLlmClient : ILlmClient
{
    public void Dispose() { GC.SuppressFinalize(this); }
    private readonly string? _response;
    private readonly ToolCallBlock[]? _firstResponseToolCalls;
    private readonly string? _secondResponse;
    private readonly ToolCallBlock[]? _alwaysToolCalls;
    private readonly DoneReason _firstFinishReason;
    private readonly DoneReason _secondFinishReason;
    private readonly bool _shortCircuitTitleRequests;
    private readonly DoneReason? _toolCallsFinishReason;
    private readonly bool _omitUsage;
    private int _callCount = 0;

    public int CallCount => _callCount;
    public List<LlmRequest> Requests { get; } = [];

    public string AdapterName => "mock";
    public bool SupportsReasoning => false;

    public MockLlmClient(
        string? response = null,
        ToolCallBlock[]? firstResponseToolCalls = null,
        string? secondResponse = null,
        ToolCallBlock[]? alwaysToolCalls = null,
        DoneReason firstFinishReason = DoneReason.Complete,
        DoneReason secondFinishReason = DoneReason.Complete,
        bool shortCircuitTitleRequests = false,
        DoneReason? toolCallsFinishReason = null,
        bool omitUsage = false)
    {
        _response = response ?? "Default response";
        _firstResponseToolCalls = firstResponseToolCalls;
        _secondResponse = secondResponse;
        _alwaysToolCalls = alwaysToolCalls;
        _firstFinishReason = firstFinishReason;
        _secondFinishReason = secondFinishReason;
        _shortCircuitTitleRequests = shortCircuitTitleRequests;
        _toolCallsFinishReason = toolCallsFinishReason;
        _omitUsage = omitUsage;
    }

    public LlmStream Streaming(LlmRequest request)
    {
        Requests.Add(request);

        // Title-generation calls ride the same client; when short-circuiting is on they
        // must not consume the scripted main-turn sequence (_callCount drives
        // firstResponseToolCalls / second responses).
        if (_shortCircuitTitleRequests && IsTitleGenerationRequest(request))
            return new MockLlmStream(_response ?? "Default response");

        _callCount++;

        ToolCallBlock[]? toolCalls = null;
        string text;
        DoneReason finishReason;

        if (_alwaysToolCalls != null)
        {
            toolCalls = _alwaysToolCalls;
            text = "";
            finishReason = DoneReason.ToolCalls;
        }
        else if (_callCount == 1 && _firstResponseToolCalls != null)
        {
            toolCalls = _firstResponseToolCalls;
            text = "";
            finishReason = _toolCallsFinishReason ?? DoneReason.ToolCalls;
        }
        else
        {
            text = _callCount == 1 ? _response : (_secondResponse ?? _response);
            finishReason = _callCount == 1 ? _firstFinishReason : _secondFinishReason;
        }

        return new MockLlmStream(text, toolCalls, finishReason);
    }

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);

        if (_shortCircuitTitleRequests && IsTitleGenerationRequest(request))
        {
            var titleText = _response ?? "Default response";
            return Task.FromResult(new LlmResponse
            {
                Model = request.Model,
                Content = [new TextBlock { Text = titleText }],
                FinishReason = DoneReason.Complete,
                Usage = _omitUsage ? null : new TokenUsage { InputTokens = 10, OutputTokens = 20 }
            });
        }

        _callCount++;
        var text = _callCount == 1 ? _response : (_secondResponse ?? _response);

        var content = new List<ContentBlock> { new TextBlock { Text = text } };

        if (_firstResponseToolCalls != null && _callCount == 1)
        {
            content.AddRange(_firstResponseToolCalls);
        }

        return Task.FromResult(new LlmResponse
        {
            Model = request.Model,
            Content = content.ToArray(),
            FinishReason = _firstResponseToolCalls != null && _callCount == 1
                ? (_toolCallsFinishReason ?? DoneReason.ToolCalls)
                : (_callCount == 1 ? _firstFinishReason : _secondFinishReason),
            Usage = _omitUsage ? null : new TokenUsage { InputTokens = 10, OutputTokens = 20 }
        });
    }

    private static bool IsTitleGenerationRequest(LlmRequest request) =>
        request.Messages.Any(message => message.Content.Any(block =>
            block is TextBlock { Text: not null } text &&
            text.Text.Contains("<initial-user-message>", StringComparison.Ordinal)));
}

/// <summary>
/// Mock LLM Stream for testing
/// </summary>
public class MockLlmStream : LlmStream
{
    public void Dispose() { GC.SuppressFinalize(this); }
    private readonly string _text;
    private readonly ToolCallBlock[]? _toolCalls;
    private readonly DoneReason _finishReason;

    public bool IsCompleted { get; private set; }
    public bool IsAborted { get; private set; }

    public MockLlmStream(string text, ToolCallBlock[]? toolCalls = null, DoneReason? finishReason = null)
    {
        _text = text;
        _toolCalls = toolCalls;
        // 未显式指定时保持历史推导：有工具调用即 ToolCalls，否则 Complete
        _finishReason = finishReason ?? (toolCalls?.Length > 0 ? DoneReason.ToolCalls : DoneReason.Complete);
    }

    public void Abort()
    {
        IsAborted = true;
    }

    public async IAsyncEnumerable<StreamEvent> GetStreamEventsAsync()
    {
        yield return new StreamStartEvent { Model = "test-model", Provider = "mock" };

        if (!string.IsNullOrEmpty(_text))
        {
            yield return new TextDeltaEvent { Delta = _text, ContentIndex = 0 };
        }

        if (_toolCalls != null)
        {
            foreach (var toolCall in _toolCalls)
            {
                yield return new ToolCallStartEvent
                {
                    ContentIndex = 0,
                    ToolName = toolCall.Name,
                    ToolCallId = toolCall.Id
                };
                yield return new ToolCallDeltaEvent
                {
                    ContentIndex = 0,
                    ArgumentsDelta = toolCall.Arguments.GetRawText()
                };
            }
        }

        yield return new DoneEvent
        {
            Reason = _finishReason
        };

        IsCompleted = true;
    }

    public IAsyncEnumerator<StreamEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        return GetStreamEventsAsync().GetAsyncEnumerator(cancellationToken);
    }

    public Task<LlmResponse> GetResponseAsync(CancellationToken cancellationToken = default)
    {
        var content = new List<ContentBlock>();

        if (!string.IsNullOrEmpty(_text))
        {
            content.Add(new TextBlock { Text = _text });
        }

        if (_toolCalls != null)
        {
            content.AddRange(_toolCalls);
        }

        return Task.FromResult(new LlmResponse
        {
            Model = "test-model",
            Content = content.ToArray(),
            FinishReason = _finishReason,
            Usage = new TokenUsage { InputTokens = 10, OutputTokens = 20 }
        });
    }
}
