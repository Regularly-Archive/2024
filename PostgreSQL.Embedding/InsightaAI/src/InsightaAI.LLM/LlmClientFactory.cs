using System.Collections.Concurrent;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Internal;
using Microsoft.Extensions.Logging;

namespace InsightaAI.LLM;

/// <summary>
/// LLM 客户端工厂
/// </summary>
public class LlmClientFactory
{
    private readonly ConcurrentDictionary<string, IProviderAdapter> _adapters = new();
    private readonly HttpClient? _sharedHttpClient;
    private readonly ILogger? _logger;

    /// <summary>
    /// 创建工厂实例
    /// </summary>
    /// <param name="httpClient">可选的共享 HttpClient</param>
    /// <param name="logger">可选的客户端日志器（断路器拒绝等请求级事件）</param>
    public LlmClientFactory(HttpClient? httpClient = null, ILogger? logger = null)
    {
        _sharedHttpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// 注册 Provider 适配器
    /// </summary>
    public LlmClientFactory RegisterAdapter(IProviderAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        _adapters[adapter.Name.ToLowerInvariant()] = adapter;
        return this;
    }

    /// <summary>
    /// 根据 Provider 名称创建客户端
    /// </summary>
    public ILlmClient Create(
        string provider,
        ProviderConfig config,
        IEnumerable<ILlmRequestMiddleware>? requestMiddlewares = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(config);

        var key = provider.ToLowerInvariant();
        if (!_adapters.TryGetValue(key, out var adapter))
        {
            throw new ArgumentException(
                $"Provider '{provider}' not registered. Available providers: {string.Join(", ", _adapters.Keys)}");
        }

        return new DefaultLlmClient(adapter, config, _sharedHttpClient, requestMiddlewares, _logger);
    }

    /// <summary>
    /// 根据 "provider/model" 格式创建客户端
    /// </summary>
    public (ILlmClient Client, string Model) FromModel(string modelId, ProviderConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(config);

        var parts = modelId.Split('/', 2);
        if (parts.Length != 2)
        {
            throw new ArgumentException(
                $"Invalid model format '{modelId}'. Expected format: 'provider/model' (e.g., 'openai/gpt-4o')");
        }

        var client = Create(parts[0], config);
        return (client, parts[1]);
    }

    /// <summary>
    /// 获取已注册的 Adapter 名称
    /// </summary>
    public IEnumerable<string> GetRegisteredAdapters() => _adapters.Keys;

    /// <summary>
    /// 检查 Adapter 是否已注册
    /// </summary>
    public bool HasAdapter(string provider) => _adapters.ContainsKey(provider.ToLowerInvariant());
}
