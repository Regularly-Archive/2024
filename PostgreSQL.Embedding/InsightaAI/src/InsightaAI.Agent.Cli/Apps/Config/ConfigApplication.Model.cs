using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Models;
using InsightaAI.LLM;
using InsightaAI.LLM.Models;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Apps.Config;

public sealed partial class ConfigApplication
{
    #region config model

    public Task<int> ModelListAsync(bool json)
    {
        var config = CliConfig.Load();
        var items = BuildModelItems(config);

        if (json)
        {
            WriteJson(items);
        }
        else
        {
            foreach (var item in items)
            {
                WriteModelLine(item);
            }
        }

        return Task.FromResult(0);
    }

    public Task<int> ModelGetAsync(string key, bool json)
    {
        var config = CliConfig.Load();
        if (!config.Models.TryGetValue(key, out var entry))
        {
            return Task.FromResult(Fail(CliStrings.ConfigModelKeyNotFoundFormat, key));
        }

        var auth = AuthConfig.Load();
        var catalog = InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault();
        var item = ToModelJsonItem(
            key, entry, config.PrimaryModel,
            ResolveThinkingLevels(key, entry, auth, catalog));
        if (json)
        {
            WriteJson(item);
        }
        else
        {
            WriteModelLine(item);
        }

        return Task.FromResult(0);
    }

    public Task<int> ModelAddAsync(string key, string modelId, int? maxTokens, int? contextWindow, bool enabled, string? capabilities)
    {
        var config = CliConfig.Load();

        if (!key.Contains('/'))
        {
            return Task.FromResult(Fail(CliStrings.ConfigModelKeyInvalidFormat));
        }

        if (config.Models.ContainsKey(key))
        {
            return Task.FromResult(Fail(CliStrings.ConfigModelKeyExistsFormat, key));
        }

        if ((maxTokens.HasValue && maxTokens.Value <= 0) || (contextWindow.HasValue && contextWindow.Value <= 0))
        {
            return Task.FromResult(Fail(CliStrings.ConfigInvalidIntFormat,
                maxTokens.HasValue && maxTokens.Value <= 0 ? maxTokens : contextWindow));
        }

        if (!TryParseCapabilities(capabilities, out var parsedCapabilities))
        {
            return Task.FromResult(1);
        }

        if (string.IsNullOrEmpty(modelId))
        {
            modelId = ModelRef.Parse(key).ModelId;
        }

        config.Models[key] = new ModelEntry
        {
            ModelId = modelId,
            MaxTokens = maxTokens,
            ContextWindow = contextWindow,
            Enabled = enabled,
            Capabilities = parsedCapabilities
        };
        config.Save();
        WriteModelSaved();
        return Task.FromResult(0);
    }

    public Task<int> ModelSetAsync(
        string key, string? modelId, int? maxTokens, bool clearMaxTokens, int? contextWindow, bool clearContextWindow,
        bool? enabled, string? capabilities, bool clearCapabilities)
    {
        var config = CliConfig.Load();
        if (!config.Models.TryGetValue(key, out var entry))
        {
            return Task.FromResult(Fail(CliStrings.ConfigModelKeyNotFoundFormat, key));
        }

        if (maxTokens.HasValue && clearMaxTokens)
        {
            return Task.FromResult(Fail(CliStrings.CommonExclusiveOptionsFormat, "--max-tokens", "--clear-max-tokens"));
        }

        if (contextWindow.HasValue && clearContextWindow)
        {
            return Task.FromResult(Fail(CliStrings.CommonExclusiveOptionsFormat, "--context-window", "--clear-context-window"));
        }

        if (capabilities != null && clearCapabilities)
        {
            return Task.FromResult(Fail(CliStrings.CommonExclusiveOptionsFormat, "--capabilities", "--clear-capabilities"));
        }

        if ((maxTokens.HasValue && maxTokens.Value <= 0) || (contextWindow.HasValue && contextWindow.Value <= 0))
        {
            return Task.FromResult(Fail(CliStrings.ConfigInvalidIntFormat,
                maxTokens.HasValue && maxTokens.Value <= 0 ? maxTokens : contextWindow));
        }

        if (!TryParseCapabilities(capabilities, out var parsedCapabilities))
        {
            return Task.FromResult(1);
        }

        if (modelId != null)
        {
            entry.ModelId = modelId;
        }

        if (maxTokens.HasValue)
        {
            entry.MaxTokens = maxTokens;
        }
        else if (clearMaxTokens)
        {
            entry.MaxTokens = null;
        }

        if (contextWindow.HasValue)
        {
            entry.ContextWindow = contextWindow;
        }
        else if (clearContextWindow)
        {
            entry.ContextWindow = null;
        }

        if (enabled.HasValue)
        {
            entry.Enabled = enabled.Value;
        }

        if (capabilities != null)
        {
            entry.Capabilities = parsedCapabilities;
        }
        else if (clearCapabilities)
        {
            entry.Capabilities = null;
        }

        config.Save();
        WriteModelSaved();
        return Task.FromResult(0);
    }

    public Task<int> ModelRemoveAsync(string key)
    {
        var config = CliConfig.Load();
        if (!config.Models.ContainsKey(key))
        {
            return Task.FromResult(Fail(CliStrings.ConfigModelKeyNotFoundFormat, key));
        }

        (string Key, string? Value)[] references =
        [
            ("primary_model", config.PrimaryModel),
            ("secondary_model", config.SecondaryModel),
            ("vision_model", config.VisionModel)
        ];
        foreach (var (refKey, refValue) in references)
        {
            if (refValue == key)
            {
                return Task.FromResult(Fail(CliStrings.ConfigModelReferencedFormat, key, refKey));
            }
        }

        config.Models.Remove(key);
        config.Save();
        WriteModelSaved();
        return Task.FromResult(0);
    }

    private static List<ModelJsonItem> BuildModelItems(CliConfig config)
    {
        var auth = AuthConfig.Load();
        var catalog = InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault();
        return config.Models
            .Select(kvp => ToModelJsonItem(
                kvp.Key, kvp.Value, config.PrimaryModel,
                ResolveThinkingLevels(kvp.Key, kvp.Value, auth, catalog)))
            .OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 模型支持的思考档位（小写，恒含 default）。与运行时 ModelReasoningMiddleware 同一判定来源；
    /// provider 未配置或能力目录无条目时收敛为 ["default"]。
    /// </summary>
    private static List<string> ResolveThinkingLevels(
        string key, ModelEntry entry, AuthConfig auth,
        InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog catalog)
    {
        InsightaAI.LLM.Models.ReasoningPreference[] order =
        [
            InsightaAI.LLM.Models.ReasoningPreference.Default,
            InsightaAI.LLM.Models.ReasoningPreference.Fast,
            InsightaAI.LLM.Models.ReasoningPreference.Off,
            InsightaAI.LLM.Models.ReasoningPreference.Balance,
            InsightaAI.LLM.Models.ReasoningPreference.Deep,
        ];

        var (providerName, _) = CliConfig.ParseModelReference(key);
        if (!auth.Providers.TryGetValue(providerName, out var provider))
        {
            return ["default"];
        }

        var resolver = new InsightaAI.Agent.Cli.Services.AgentHost.ModelReasoningResolver(key, provider.Adapter, entry, catalog);
        return order
            .Where(resolver.Supports)
            .Select(p => p.ToString().ToLowerInvariant())
            .ToList();
    }

    public static ModelJsonItem ToModelJsonItem(string key, ModelEntry entry, string? primaryModel, List<string>? thinkingLevels = null) => new(
        key,
        entry.ModelId,
        entry.MaxTokens,
        entry.ContextWindow,
        entry.Reasoning != null,
        key == primaryModel,
        CliConfig.ParseModelReference(key).ProviderName,
        entry.Enabled,
        entry.Capabilities,
        thinkingLevels ?? ["default"]);

    private static void WriteModelLine(ModelJsonItem item)
    {
        var tags = new List<string>();
        if (item.IsPrimary)
        {
            tags.Add("[green]primary[/]");
        }

        if (item.HasReasoning)
        {
            tags.Add("[dim]reasoning override[/]");
        }

        if (item.ThinkingLevels is { Count: > 0 })
        {
            tags.Add($"[dim]thinking: {Markup.Escape(string.Join("/", item.ThinkingLevels))}[/]");
        }

        if (!item.Enabled)
        {
            tags.Add("[red]disabled[/]");
        }

        if (item.Capabilities is { Count: > 0 })
        {
            tags.Add($"[dim]{Markup.Escape(string.Join(",", item.Capabilities))}[/]");
        }

        var suffix = tags.Count > 0 ? "  " + string.Join(" ", tags) : string.Empty;
        AnsiConsole.MarkupLine($"[green]{Markup.Escape(item.Key)}[/] [dim]→[/] {Markup.Escape(item.ModelId)}{suffix}");
    }

    private static void WriteModelSaved()
    {
        AnsiConsole.MarkupLine($"[green]{CliStrings.ConfigSaved}[/]");
        AnsiConsole.MarkupLine($"[dim]  Config: {Markup.Escape(CliConfig.ConfigPath)}[/]");
        AnsiConsole.MarkupLine($"[dim]  Models: {Markup.Escape(CliConfig.ModelsPath)}[/]");
    }

    #endregion

    /// <summary>
    /// 解析 --capabilities 逗号列表（值域 = ModelEntry.KnownCapabilities）。
    /// 未知值报错并返回 false；未提供（null）返回 true 且列表为 null（= 不修改）。
    /// </summary>
    private static bool TryParseCapabilities(string? raw, out List<string>? capabilities)
    {
        capabilities = null;
        if (raw is null)
        {
            return true;
        }

        var parsed = new List<string>();
        foreach (var piece in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ModelEntry.KnownCapabilities.Contains(piece, StringComparer.OrdinalIgnoreCase))
            {
                Fail(CliStrings.ConfigModelCapabilityInvalidFormat,
                    piece, string.Join(", ", ModelEntry.KnownCapabilities));
                return false;
            }

            if (!parsed.Contains(piece, StringComparer.OrdinalIgnoreCase))
            {
                parsed.Add(piece);
            }
        }

        capabilities = parsed.Count > 0 ? parsed : null;
        return true;
    }
    #region model test
    /// <summary>
    /// config model test —— 模型连通性测试（docs/insighta-model-test.md §4）。
    /// 对单个模型发一条最小真实请求，验证 apiKey / baseUrl / model id 完整链路。
    /// 契约：status 三态（ok/timeout/failed）零猜测，不做错误原因精细分类；
    /// message 为 sanitize 后错误原文；durationMs = 请求-响应墙钟毫秒（不含进程启动）。
    /// </summary>
    /// <summary>测试请求固定内容（拍板：真实发一条消息看能否正常返回，不做 /models 探测）。</summary>
    private const string TestPrompt = "ping";

    /// <summary>默认超时秒数（推理模型/慢中转首 token 可能偏慢，--timeout 可调）。</summary>
    private const int DefaultTestTimeoutSeconds = 30;

    /// <summary>脱敏掩码（对齐 MCP 域惯例）。</summary>
    private const string SecretMask = "••••••";

    /// <summary>测试注入点：替代「构建真实 client 并发请求」，单测用；null 时走真实链路。</summary>
    internal Func<LlmRequest, CancellationToken, Task<LlmResponse>>? CompleteOverride { get; set; }

    public async Task<int> ModelTestAsync(string key, int? timeoutSeconds, bool json)
    {
        var config = CliConfig.Load();
        if (!config.Models.TryGetValue(key, out var entry))
        {
            return Fail(CliStrings.ConfigModelKeyNotFoundFormat, key);
        }

        // enabled=false 照测：测试即诊断，禁用不代表配置坏（拍板 2026-10-27）。
        var timeout = TimeSpan.FromSeconds(
            Math.Clamp(timeoutSeconds ?? DefaultTestTimeoutSeconds, 1, 600));
        var auth = AuthConfig.Load();
        var secrets = CollectProviderSecrets(config, auth, key);

        var sw = Stopwatch.StartNew();
        string status;
        string message = string.Empty;
        try
        {
            // maxTokens 与推理强度均不设置（拍板）：走模型默认行为，测试按真实使用路径来。
            var request = new LlmRequest
            {
                Model = entry.ModelId,
                Messages = [Message.FromUser(TestPrompt)],
                Stream = false,
            };
            await SendTestRequestAsync(config, auth, key, request, timeout).ConfigureAwait(false);
            status = "ok";
        }
        catch (OperationCanceledException)
        {
            // CTS 仅由我们的超时触发；外部 ctrl+c 直接退进程，无需区分。
            status = "timeout";
            message = CliStrings.Format(
                CliStrings.ConfigModelTestTimedOutFormat, (int)timeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            status = "failed";
            message = SanitizeSecrets(ex.Message, secrets);
        }

        sw.Stop();

        var result = new ModelTestResultJson(status, key, sw.ElapsedMilliseconds, message);
        if (json)
        {
            WriteJson(result);
        }
        else
        {
            WriteTestResultLine(result);
        }

        return status == "ok" ? 0 : 1;
    }

    /// <summary>构建真实 client 并发送测试请求；测试场景走 <see cref="CompleteOverride"/>。</summary>
    private async Task SendTestRequestAsync(
        CliConfig config, AuthConfig auth, string key, LlmRequest request, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        if (CompleteOverride is not null)
        {
            await CompleteOverride(request, cts.Token).ConfigureAwait(false);
            return;
        }

        if (_llmClientFactory is null)
        {
            throw new InvalidOperationException(
                "LlmClientFactory not injected; cannot run a real connectivity test.");
        }

        using var client = InsightaAI.Agent.Cli.Services.AgentHost.LlmClientFactory.Create(_llmClientFactory, auth, config, key);
        await client.CompleteAsync(request, cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// 收集当前 provider 可能出现在错误文本里的秘密值（apiKey 明文 / 自定义 header 值），
    /// 供 <see cref="SanitizeSecrets"/> 替换。收集失败不影响测试本身。
    /// </summary>
    private List<string> CollectProviderSecrets(CliConfig config, AuthConfig auth, string key)
    {
        var secrets = new List<string>();
        try
        {
            var (providerName, _) = CliConfig.ParseModelReference(key);
            var provider = config.GetProvider(auth, providerName);
            if (provider.ApiKey is { Length: > 0 })
            {
                secrets.Add(provider.ApiKey);
            }

            if (provider.Headers is not null)
            {
                secrets.AddRange(provider.Headers.Values.Where(v => v is { Length: >= 6 }));
            }
        }
        catch
        {
            // provider 记录缺失等情形：测试照跑，仅少了脱敏素材。
        }

        return secrets;
    }

    /// <summary>把消息中出现的秘密值替换为掩码；过短的值（&lt;6 字符）不处理以防误伤。</summary>
    private static string SanitizeSecrets(string message, IReadOnlyList<string> secrets)
    {
        var result = message;
        foreach (var secret in secrets)
        {
            result = result.Replace(secret, SecretMask, StringComparison.Ordinal);
        }

        return result;
    }

    private static void WriteTestResultLine(ModelTestResultJson result)
    {
        if (result.Status == "ok")
        {
            AnsiConsole.MarkupLine(
                $"[green]✓[/] {Markup.Escape(CliStrings.Format(CliStrings.ConfigModelTestOkFormat, result.Model, result.DurationMs))}");
        }
        else
        {
            // 失败行走 stderr（exit 1），对齐 mcp test 惯例；--json 时结构化结果走 stdout。
            Console.Error.WriteLine(CliStrings.Format(
                CliStrings.ConfigModelTestFailedFormat, result.Model, result.Status, result.Message));
        }
    }

    /// <summary>config model test 输出契约（camelCase，成功与失败都输出，失败 exit 1）。</summary>
    public sealed record ModelTestResultJson(string Status, string Model, long DurationMs, string Message);
    #endregion
    #region JSON 投影（CLI 输出契约）
    /// <summary>config model list/get 投影。</summary>
    public sealed record ModelJsonItem(
        string Key,
        string ModelId,
        int? MaxTokens,
        int? ContextWindow,
        bool HasReasoning,
        bool IsPrimary,
        string Provider,
        bool Enabled,
        List<string>? Capabilities,
        List<string>? ThinkingLevels = null);
    #endregion
}
