using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Context;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Security;
using InsightaAI.Agent.Harness.Local;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace InsightaAI.Agent.Tools;

/// <summary>
/// 工具执行结果
/// </summary>
public sealed record ToolExecutionResult(
    ToolCallBlock ToolCall,
    ToolResult Result,
    ToolResultState State);

public class ToolCallExecutor
{
    private readonly string _agentId;
    private readonly string _sessionId;
    private readonly ToolCallHandler _handler;
    private readonly ToolResultProcessor _resultProcessor;
    private readonly ISecretRedactor _redactor;
    private readonly bool _enableInterception;
    private readonly ToolRegistry _toolRegistry;
    private readonly Microsoft.Extensions.Logging.ILogger<ToolCallExecutor>? _logger;

    // 事件预览带宽默认值（#34 S1-1）：正文型工具（delegate 等）经
    // IToolResultProjector.EventPreviewLength 自声明更大带宽，执行器不认识具体工具。
    private const int DefaultPreviewLength = 100;

    public ToolCallExecutor(string agentId, string sessionId, ToolCallHandler handler,
        IServiceProvider serviceProvider, bool enableInterception = true)
    {
        _agentId = agentId;
        _sessionId = sessionId;
        _handler = handler;
        var toolRegistry = serviceProvider.GetRequiredService<ToolRegistry>();
        _toolRegistry = toolRegistry;
        var fileSystem = serviceProvider.GetService<IFileSystem>() ?? new LocalFileSystem();
        var artifactStore = serviceProvider.GetService<IToolResultArtifactStore>()
            ?? new ToolResultArtifactStore(fileSystem);
        _redactor = serviceProvider.GetService<ISecretRedactor>() ?? SecretRedactionPipeline.CreateDefault();
        _resultProcessor = serviceProvider.GetService<ToolResultProcessor>()
            ?? new ToolResultProcessor(toolRegistry, artifactStore, _redactor);
        _enableInterception = enableInterception;
        _logger = serviceProvider.GetService<Microsoft.Extensions.Logging.ILogger<ToolCallExecutor>>();
    }

    /// <summary>
    /// 最近一次执行的工具结果（在 ExecuteTools*Async 完成后可用）
    /// </summary>
    public IReadOnlyList<ToolExecutionResult> Results { get; private set; } = [];

    public async IAsyncEnumerable<AgentEvent> ExecuteToolsParallelAsync(
        ToolCallBlock[] toolCalls,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var evt in ExecuteToolsParallelCoreAsync(toolCalls, cancellationToken))
            yield return evt;
    }

    public async IAsyncEnumerable<AgentEvent> ExecuteToolsSequentialAsync(
        ToolCallBlock[] toolCalls,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var evt in ExecuteToolsSequentialCoreAsync(toolCalls, cancellationToken))
            yield return evt;
    }

    private async IAsyncEnumerable<AgentEvent> ExecuteToolsParallelCoreAsync(
        ToolCallBlock[] toolCalls,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var toolEvents = CreateToolEventsChannel();
        var toolResults = new ConcurrentDictionary<string, ToolExecutionResult>();

        // 同文件分桶（tool-args-and-file-serialization-design.md §2 问题 B 层 1）：并行
        // 批次中同一文件的 edit/write/read 调用按规范化路径串行化——并行 edit 同文件会
        // 互相基于旧快照覆盖、静默丢改动（AGENTS.md 记录的真实事故）。桶间保持
        // Task.WhenAll 并发；解析不出 file_path 的调用（如截断产生的空参调用）独立成
        // 桶不强行归并，由工具层 FileMutationGate 兜底跨批竞态。
        var buckets = BucketByFile(toolCalls);

        var producer = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(buckets.Select(bucket => RunBucketAsync(
                    bucket, toolEvents.Writer, toolResults, cancellationToken)));
                toolEvents.Writer.TryComplete();
            }
            catch (Exception exception)
            {
                toolEvents.Writer.TryComplete(exception);
            }
        });

        await foreach (var evt in toolEvents.Reader.ReadAllAsync(cancellationToken))
            yield return evt;

        await producer;
        Results = toolCalls.Select(toolCall => toolResults[toolCall.Id]).ToArray();
    }

    /// <summary>
    /// 并行批次按文件分桶：同一规范化路径的文件工具调用进同一桶（桶内按原始顺序串行），
    /// 其余调用各自独立桶（桶间并发不受影响）。Results 仍按原始 toolCalls 顺序重建。
    /// </summary>
    internal static List<List<ToolCallBlock>> BucketByFile(IReadOnlyList<ToolCallBlock> toolCalls)
    {
        var buckets = new List<List<ToolCallBlock>>();
        var bucketsByPath = new Dictionary<string, List<ToolCallBlock>>(StringComparer.OrdinalIgnoreCase);

        foreach (var toolCall in toolCalls)
        {
            var path = TryResolveFilePath(toolCall);
            if (path is null)
            {
                buckets.Add([toolCall]);
                continue;
            }

            if (!bucketsByPath.TryGetValue(path, out var bucket))
            {
                bucket = new List<ToolCallBlock>();
                bucketsByPath[path] = bucket;
                buckets.Add(bucket);
            }

            bucket.Add(toolCall);
        }

        return buckets;
    }

    /// <summary>
    /// 文件工具（edit/write/read）从已解析参数中提取规范化路径；其余工具或参数不可解析
    /// （空参/非对象/非法路径）返回 null——不强行归桶。
    /// </summary>
    internal static string? TryResolveFilePath(ToolCallBlock toolCall)
    {
        if (toolCall.Name is not ("edit_file" or "write_file" or "read_file"))
        {
            return null;
        }

        if (toolCall.Arguments.ValueKind != JsonValueKind.Object
            || !toolCall.Arguments.TryGetProperty("file_path", out var pathElement)
            || pathElement.ValueKind != JsonValueKind.String
            || pathElement.GetString() is not { Length: > 0 } path)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>桶内按原始顺序串行执行；事件直接写入共享 channel，桶间事件允许交错。</summary>
    private async Task RunBucketAsync(
        List<ToolCallBlock> bucket,
        ChannelWriter<AgentEvent> toolEvents,
        ConcurrentDictionary<string, ToolExecutionResult> toolResults,
        CancellationToken cancellationToken)
    {
        foreach (var toolCall in bucket)
        {
            await RunToolAsync(toolCall, toolEvents, toolResults, cancellationToken);
        }
    }

    private async IAsyncEnumerable<AgentEvent> ExecuteToolsSequentialCoreAsync(
        ToolCallBlock[] toolCalls,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var toolResults = new ConcurrentDictionary<string, ToolExecutionResult>();

        foreach (var toolCall in toolCalls)
        {
            var toolEvents = CreateToolEventsChannel();
            var execution = Task.Run(async () =>
            {
                try
                {
                    await RunToolAsync(toolCall, toolEvents.Writer, toolResults, cancellationToken);
                    toolEvents.Writer.TryComplete();
                }
                catch (Exception exception)
                {
                    toolEvents.Writer.TryComplete(exception);
                }
            });

            // The iterator pauses at each yield until the consumer asks for the next event.
            // Consequently the next Tool Call cannot begin until the consumer has processed this
            // tool's ToolEnd event and advances the stream past this per-tool channel.
            await foreach (var evt in toolEvents.Reader.ReadAllAsync(cancellationToken))
                yield return evt;

            await execution;
        }

        Results = toolCalls.Select(toolCall => toolResults[toolCall.Id]).ToArray();
    }

    private static Channel<AgentEvent> CreateToolEventsChannel() =>
        Channel.CreateBounded<AgentEvent>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    private async Task RunToolAsync(
        ToolCallBlock toolCall,
        ChannelWriter<AgentEvent> toolEvents,
        ConcurrentDictionary<string, ToolExecutionResult> toolResults,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var arguments = toolCall.Arguments.GetRawText();
        await toolEvents.WriteAsync(new AgentToolStartEvent
        {
            AgentId = _agentId,
            ToolCallId = toolCall.Id,
            ToolName = toolCall.Name,
            Arguments = arguments
        }, cancellationToken);

        var request = new ToolCallRequest
        {
            ToolCall = toolCall,
            SessionId = _sessionId,
            Arguments = arguments,
            ProgressReporter = new ToolCallProgressReporter(_agentId, toolCall, toolEvents, _redactor, _logger),
            EventEmitter = new ToolCallEventEmitter(_agentId, toolEvents)
        };
        var response = await _handler.Invoke(request, cancellationToken);
        var processed = await _resultProcessor.ProcessAsync(
            _sessionId, toolCall, response.ToolResult, _enableInterception, cancellationToken);
        var resultText = processed.Result.Content.OfType<TextBlock>().FirstOrDefault()?.Text;
        var previewLength = (_toolRegistry.GetExecutor(toolCall.Name) as IToolResultProjector)?.EventPreviewLength
            ?? DefaultPreviewLength;
        await toolEvents.WriteAsync(new AgentToolEndEvent
        {
            AgentId = _agentId,
            ToolCallId = toolCall.Id,
            ToolName = toolCall.Name,
            IsError = processed.Result.IsError,
            ResultPreview = resultText?.Length > previewLength ? resultText[..previewLength] + "..." : resultText,
            Artifact = processed.State.Artifact,
            Details = RedactToolDetails(processed.Result.Details, new RedactionContext { ToolName = toolCall.Name }, _redactor, _logger, _agentId)
        }, cancellationToken);

        toolResults[toolCall.Id] = new ToolExecutionResult(toolCall, processed.Result, processed.State);
    }

    /// <summary>
    /// 工具作用域的一等事件发射器（#35 路线 D+：write_todo 等工具向事件流发布权威变更事件）。
    /// 使用 TryWrite：channel 满或已关闭时丢弃事件，不阻塞工具执行。
    /// </summary>
    private sealed class ToolCallEventEmitter(string agentId, ChannelWriter<AgentEvent> writer) : IToolEventEmitter
    {
        public void Emit(AgentEvent evt)
        {
            ArgumentNullException.ThrowIfNull(evt);
            writer.TryWrite(evt with { AgentId = agentId });
        }
    }

    private sealed class ToolCallProgressReporter : IToolProgressReporter
    {
        private readonly string _agentId;
        private readonly ToolCallBlock _toolCall;
        private readonly ChannelWriter<AgentEvent> _writer;
        private readonly ISecretRedactor _redactor;
        private readonly Microsoft.Extensions.Logging.ILogger? _logger;

        public ToolCallProgressReporter(
            string agentId,
            ToolCallBlock toolCall,
            ChannelWriter<AgentEvent> writer,
            ISecretRedactor redactor,
            Microsoft.Extensions.Logging.ILogger? logger = null)
        {
            _agentId = agentId;
            _toolCall = toolCall;
            _writer = writer;
            _redactor = redactor;
            _logger = logger;
        }

        public ValueTask ReportAsync(ToolProgressUpdate update, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(update);
            var context = new RedactionContext
            {
                ToolName = _toolCall.Name,
                Format = SecretContentFormat.PlainText
            };
            var progress = update with
            {
                Message = update.Message is null ? null : _redactor.Redact(update.Message, context).Content,
                Text = update.Text is null ? null : _redactor.Redact(update.Text, context).Content,
                Details = RedactDetails(update.Details, context)
            };
            _writer.TryWrite(new AgentToolProgressEvent
            {
                AgentId = _agentId,
                ToolCallId = _toolCall.Id,
                ToolName = _toolCall.Name,
                Progress = progress
            });
            return ValueTask.CompletedTask;
        }

        private object? RedactDetails(object? details, RedactionContext context)
            => RedactToolDetails(details, context, _redactor, _logger, _agentId);
    }

    /// <summary>
    /// 结构化 Details 脱敏（handoff §3.4）：序列化为 JSON → redactor 同等策略 → JsonElement。
    /// task/error 文本可能含敏感串；路径类字段按现行预览脱敏口径。
    /// 序列化选项与事件通道同形（camelCase enum converter），保证 progress 快照字段形状一致。
    /// progress 与 ToolEnd 事件两条通道共用，脱敏姿态一致；脱敏破坏 JSON 结构时降级为丢弃
    /// （Details 是 UI 旁路载荷，不让展示层问题拖垮工具执行）。
    /// </summary>
    internal static object? RedactToolDetails(
        object? details,
        RedactionContext context,
        ISecretRedactor redactor,
        Microsoft.Extensions.Logging.ILogger? logger,
        string agentId)
    {
        if (details is null) return null;
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(details, DetailsJsonOptions);
            var redacted = redactor.Redact(json, context).Content;
            return System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(redacted);
        }
        catch (System.Text.Json.JsonException ex)
        {
            // LoggerExtensions 对 null logger 会直接 NRE，反而炸掉工具执行——先判空。
            if (logger is not null)
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, ex, "[{AgentId}] Details redaction produced invalid JSON; details dropped.", agentId);
            return null;
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions DetailsJsonOptions = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) }
    };

}

#region
public record ToolCallRequest
{
    public ToolCallBlock ToolCall { get; set; }
    public string Arguments { get; set; }
    public string SessionId { get; set; }
    public IToolProgressReporter ProgressReporter { get; set; } = NullToolProgressReporter.Instance;
    public IToolEventEmitter? EventEmitter { get; set; }
}

public record ToolCallResponse(bool IsAllowed, ToolResult ToolResult);

public delegate Task<ToolCallResponse> ToolCallHandler(ToolCallRequest request, CancellationToken cancellationToken);
#endregion
