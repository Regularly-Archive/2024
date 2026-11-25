using System.Collections.Concurrent;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Abstractions;

/// <summary>
/// 工具注册表 - 管理和执行工具
/// </summary>
public class ToolRegistry
{
    private readonly ConcurrentDictionary<string, ITool> _executors = new();
    private readonly ConcurrentDictionary<string, byte> _excludedToolNames = new(StringComparer.Ordinal);

    /// <summary>
    /// Marks tool names as unavailable to the current Agent. Registration is retained so a
    /// host can reuse its registry, but excluded names are neither exposed nor executable.
    /// </summary>
    public ToolRegistry Exclude(IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        foreach (var toolName in toolNames)
        {
            if (string.IsNullOrWhiteSpace(toolName))
                throw new ArgumentException("Excluded tool names must not be empty.", nameof(toolNames));

            _excludedToolNames.TryAdd(toolName, 0);
        }

        return this;
    }

    /// <summary>
    /// 注册工具执行器
    /// </summary>
    public ToolRegistry Register(ITool executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        _executors[executor.Name] = executor;
        return this;
    }

    /// <summary>
    /// 批量注册工具执行器
    /// </summary>
    public ToolRegistry RegisterAll(IEnumerable<ITool> executors)
    {
        foreach (var executor in executors)
        {
            Register(executor);
        }
        return this;
    }

    /// <summary>
    /// 注册委托工具
    /// </summary>
    public ToolRegistry RegisterFunction(
        string name,
        string description,
        System.Text.Json.JsonElement schema,
        Func<IDictionary<string, object>, ToolExecutionContext, Task<ToolResult>> handler)
    {
        var executor = new DelegateToolExecutor(name, description, schema, handler);
        return Register(executor);
    }

    /// <summary>
    /// 获取所有工具定义
    /// </summary>
    public ToolDefinition[] GetDefinitions()
    {
        return _executors.Values
            .Where(executor => !IsExcluded(executor.Name))
            .Select(e => e.Definition)
            .OrderBy(e => e.Name)
            .ToArray();
    }

    /// <summary>
    /// 执行工具调用
    /// </summary>
    public async Task<ToolResult> ExecuteAsync(
        ToolCallBlock toolCall,
        ToolExecutionContext context)
    {
        if (IsExcluded(toolCall.Name))
        {
            return ToolResult.FromError($"Tool '{toolCall.Name}' is excluded for this agent.");
        }

        if (!_executors.TryGetValue(toolCall.Name, out var executor))
        {
            return ToolResult.FromError($"Tool '{toolCall.Name}' not found.");
        }

        try
        {
            // 解析参数
            var args = ParseArguments(toolCall.Arguments);
            return await executor.ExecuteAsync(args, context);
        }
        catch (Exception ex)
        {
            return ToolResult.FromError($"Tool execution failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 检查工具是否已注册
    /// </summary>
    public bool HasTool(string name) => !IsExcluded(name) && _executors.ContainsKey(name);

    /// <summary>
    /// 获取工具执行器（用于调用 Intercept 等方法）
    /// </summary>
    public ITool? GetExecutor(string name) =>
        !IsExcluded(name) && _executors.TryGetValue(name, out var executor) ? executor : null;

    /// <summary>
    /// 移除已注册的工具
    /// </summary>
    public bool Unregister(string name)
    {
        return _executors.TryRemove(name, out _);
    }

    /// <summary>
    /// 获取已注册的工具名称
    /// </summary>
    public IEnumerable<string> GetRegisteredToolNames() => _executors.Keys;

    /// <summary>Returns whether a tool name is unavailable for this Agent.</summary>
    public bool IsExcluded(string name) => _excludedToolNames.ContainsKey(name);

    private static IDictionary<string, object> ParseArguments(System.Text.Json.JsonElement arguments)
    {
        var result = new Dictionary<string, object>();

        // 处理 null 或 undefined
        if (arguments.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined)
        {
            return result;
        }

        // 必须是对象类型
        if (arguments.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new InvalidOperationException(
                $"Expected arguments to be a JSON object, but got {arguments.ValueKind}");
        }

        foreach (var property in arguments.EnumerateObject())
        {
            result[property.Name] = ConvertJsonElement(property.Value);
        }

        return result;
    }

    private static object ConvertJsonElement(System.Text.Json.JsonElement element)
    {
        return element.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => element.GetString()!,
            System.Text.Json.JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Null => null!,
            System.Text.Json.JsonValueKind.Array => element.EnumerateArray().Select(ConvertJsonElement).ToArray(),
            System.Text.Json.JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(p => p.Name, p => ConvertJsonElement(p.Value)),
            _ => element.GetRawText()
        };
    }
}

/// <summary>
/// 委托工具执行器
/// </summary>
internal class DelegateToolExecutor : ITool
{
    private readonly Func<IDictionary<string, object>, ToolExecutionContext, Task<ToolResult>> _handler;

    public string Name { get; }
    public ToolDefinition Definition { get; }

    public DelegateToolExecutor(
        string name,
        string description,
        System.Text.Json.JsonElement schema,
        Func<IDictionary<string, object>, ToolExecutionContext, Task<ToolResult>> handler)
    {
        Name = name;
        Definition = new ToolDefinition
        {
            Name = name,
            Description = description,
            Schema = schema
        };
        _handler = handler;
    }

    public Task<ToolResult> ExecuteAsync(
        IDictionary<string, object> args,
        ToolExecutionContext context)
    {
        return _handler(args, context);
    }
}
