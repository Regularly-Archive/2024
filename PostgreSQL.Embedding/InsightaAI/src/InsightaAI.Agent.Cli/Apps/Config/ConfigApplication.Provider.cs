using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Models;
using InsightaAI.LLM.Models;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Apps.Config;

public sealed partial class ConfigApplication
{
    #region config provider

    public Task<int> ProviderListAsync(bool json)
    {
        var auth = AuthConfig.Load();
        var items = BuildProviderItems(auth, CliConfig.Load());

        if (json)
        {
            WriteJson(items);
        }
        else
        {
            foreach (var item in items)
            {
                WriteProviderLine(item);
            }
        }

        return Task.FromResult(0);
    }

    public Task<int> ProviderGetAsync(string name, bool json)
    {
        var auth = AuthConfig.Load();
        if (!auth.Providers.TryGetValue(name, out var entry))
        {
            return Task.FromResult(Fail(CliStrings.ConfigProviderNotFoundFormat, name));
        }

        var item = ToProviderJsonItem(name, entry, CliConfig.Load().Models);
        if (json)
        {
            WriteJson(item);
        }
        else
        {
            WriteProviderLine(item);
        }

        return Task.FromResult(0);
    }

    public Task<int> ProviderAddAsync(string name, string adapter, string? baseUrl, string? apiKey, string? apiKeyEnv, string? modelsJson, string? modelsFile)
    {
        var auth = AuthConfig.Load();
        if (auth.Providers.ContainsKey(name))
        {
            return Task.FromResult(Fail(CliStrings.ConfigProviderExistsFormat, name));
        }

        if (!KnownAdapters.Contains(adapter, StringComparer.Ordinal))
        {
            return Task.FromResult(Fail(CliStrings.ConfigAdapterInvalidFormat, adapter, string.Join(", ", KnownAdapters)));
        }

        if (TryResolveApiKey(apiKey, apiKeyEnv, out var resolvedKey) != 0)
        {
            return Task.FromResult(1);
        }

        // 批量模型载荷来源：--models-json 内嵌 / --models-file 文件，二选一（文件避免命令行引号转义）。
        var modelsFromFile = modelsFile is not null;
        if (modelsJson is not null && modelsFile is not null)
        {
            return Task.FromResult(Fail(CliStrings.ConfigProviderModelsFileConflict));
        }

        if (modelsFile is not null)
        {
            try
            {
                modelsJson = File.ReadAllText(modelsFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return Task.FromResult(Fail(CliStrings.ConfigProviderModelsFileReadFailedFormat, modelsFile, ex.Message));
            }
        }

        // 批量模型载荷：解析 + 预校验在一切落盘之前，任一条目失败即整体失败（零落盘，对齐 ProviderSetAsync 校验前置）。
        List<ModelEntry>? batchModels = null;
        CliConfig? config = null;
        if (modelsJson is not null)
        {
            if (!TryParseModelsPayload(modelsJson, modelsFromFile, out batchModels))
            {
                return Task.FromResult(1);
            }

            config = CliConfig.Load();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in batchModels)
            {
                var key = $"{name}/{entry.ModelId}";
                if (!seen.Add(key) || config.Models.ContainsKey(key))
                {
                    return Task.FromResult(Fail(CliStrings.ConfigModelKeyExistsFormat, key));
                }
            }
        }

        auth.Providers[name] = new ProviderEntry
        {
            Adapter = adapter,
            ApiKey = resolvedKey ?? string.Empty,
            BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim()
        };
        auth.Save();

        if (batchModels is { Count: > 0 })
        {
            foreach (var entry in batchModels)
            {
                config!.Models[$"{name}/{entry.ModelId}"] = entry;
            }
            config!.Save();
            AnsiConsole.MarkupLine(CliStrings.Format(CliStrings.ConfigProviderModelsRegisteredFormat, batchModels.Count));
        }

        AnsiConsole.MarkupLine($"[green]{CliStrings.ConfigSaved}[/]");
        AnsiConsole.MarkupLine($"[dim]  Auth: {Markup.Escape(AuthConfig.AuthConfigPath)}[/]");
        return Task.FromResult(0);
    }

    public Task<int> ProviderSetAsync(
        string name, string? adapter, string? baseUrl, bool clearBaseUrl, string? apiKey, string? apiKeyEnv, bool? enabled)
    {
        if (baseUrl != null && clearBaseUrl)
        {
            return Task.FromResult(Fail(CliStrings.CommonExclusiveOptionsFormat, "--base-url", "--clear-base-url"));
        }

        var auth = AuthConfig.Load();
        auth.Providers.TryGetValue(name, out var entry);

        // Auth 字段变更要求 auth.json 中存在 provider 条目（派生 provider 只有 models.json 模型键）
        var touchesAuth = adapter != null || baseUrl != null || clearBaseUrl ||
            apiKey != null || apiKeyEnv != null;
        if (touchesAuth && entry is null)
        {
            return Task.FromResult(Fail(CliStrings.ConfigProviderNotFoundFormat, name));
        }

        // 校验前置：任何失败都不落盘
        if (adapter != null && !KnownAdapters.Contains(adapter, StringComparer.Ordinal))
        {
            return Task.FromResult(Fail(CliStrings.ConfigAdapterInvalidFormat, adapter, string.Join(", ", KnownAdapters)));
        }

        string? resolvedKey = null;
        if (apiKey != null || apiKeyEnv != null)
        {
            if (TryResolveApiKey(apiKey, apiKeyEnv, out resolvedKey) != 0)
            {
                return Task.FromResult(1);
            }
        }

        var modelsConfig = CliConfig.Load();
        var matchedModels = false;
        var modelsChanged = false;
        if (enabled.HasValue)
        {
            // 批量开关：一次读写 models.json，覆盖该 provider 下全部模型（设计 §4.2）
            var providerPrefix = name + "/";
            foreach (var modelEntry in modelsConfig.Models
                .Where(kvp => kvp.Key.StartsWith(providerPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(kvp => kvp.Value))
            {
                matchedModels = true;
                if (modelEntry.Enabled != enabled.Value)
                {
                    modelEntry.Enabled = enabled.Value;
                    modelsChanged = true;
                }
            }
        }

        // 既无 auth 条目又无模型键：provider 不存在
        if (entry is null && !matchedModels)
        {
            return Task.FromResult(Fail(CliStrings.ConfigProviderNotFoundFormat, name));
        }

        if (touchesAuth)
        {
            if (adapter != null)
            {
                entry!.Adapter = adapter;
            }

            if (baseUrl != null)
            {
                entry!.BaseUrl = baseUrl.Trim();
            }
            else if (clearBaseUrl)
            {
                entry!.BaseUrl = null;
            }

            if (apiKey != null || apiKeyEnv != null)
            {
                entry!.ApiKey = resolvedKey ?? string.Empty;
            }

            auth.Save();
            AnsiConsole.MarkupLine($"[green]{CliStrings.ConfigSaved}[/]");
            AnsiConsole.MarkupLine($"[dim]  Auth: {Markup.Escape(AuthConfig.AuthConfigPath)}[/]");
        }

        if (enabled.HasValue && modelsChanged)
        {
            modelsConfig.Save();
        }

        if (enabled.HasValue)
        {
            AnsiConsole.MarkupLine($"[dim]  Models: {Markup.Escape(CliConfig.ModelsPath)}[/]");
        }

        return Task.FromResult(0);
    }

    public Task<int> ProviderRemoveAsync(string name)
    {
        var auth = AuthConfig.Load();
        if (!auth.Providers.ContainsKey(name))
        {
            return Task.FromResult(Fail(CliStrings.ConfigProviderNotFoundFormat, name));
        }

        var config = CliConfig.Load();
        var usedBy = config.Models.Keys
            .Where(k => k.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (usedBy.Count > 0)
        {
            return Task.FromResult(Fail(CliStrings.ConfigProviderInUseFormat, name, string.Join(", ", usedBy)));
        }

        auth.Providers.Remove(name);
        auth.Save();

        AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(name)}");
        AnsiConsole.MarkupLine($"[dim]  Auth: {Markup.Escape(AuthConfig.AuthConfigPath)}[/]");
        return Task.FromResult(0);
    }

    private static List<ProviderJsonItem> BuildProviderItems(AuthConfig auth, CliConfig config)
    {
        return auth.Providers
            .Select(kvp => ToProviderJsonItem(kvp.Key, kvp.Value, config.Models))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static ProviderJsonItem ToProviderJsonItem(string name, ProviderEntry entry, IReadOnlyDictionary<string, ModelEntry> models)
    {
        var usedBy = models.Keys
            .Where(k => k.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var entries = usedBy.Select(k => models[k]).ToList();

        var state = entries.Count == 0 || entries.All(m => m.Enabled)
            ? "enabled"
            : entries.All(m => !m.Enabled) ? "disabled" : "partial";

        return new ProviderJsonItem(
            name,
            entry.Adapter,
            entry.BaseUrl,
            string.IsNullOrWhiteSpace(entry.ApiKey) ? null : entry.ApiKey,
            usedBy,
            state);
    }

    private static void WriteProviderLine(ProviderJsonItem item)
    {
        var keyDisplay = string.IsNullOrEmpty(item.ApiKey)
            ? "-"
            : $"***{item.ApiKey[^Math.Min(4, item.ApiKey.Length)..]}";
        var stateSuffix = item.State switch
        {
            "enabled" => string.Empty,
            "disabled" => "  [red]disabled[/]",
            _ => "  [yellow]partial[/]"
        };
        AnsiConsole.MarkupLine(
            $"[green]{Markup.Escape(item.Name)}[/] [dim]({Markup.Escape(item.Adapter)})[/] {Markup.Escape(item.BaseUrl ?? "-")} key:{keyDisplay} [dim]models:{item.UsedBy.Count}[/]{stateSuffix}");
    }

    #endregion
    private int TryResolveApiKey(string? apiKey, string? apiKeyEnv, out string? resolved)
    {
        resolved = null;

        if (apiKey != null && apiKeyEnv != null)
        {
            return Fail(CliStrings.CommonExclusiveOptionsFormat, "--api-key", "--api-key-env");
        }

        if (apiKey != null)
        {
            resolved = apiKey;
            return 0;
        }

        if (apiKeyEnv != null)
        {
            var value = Environment.GetEnvironmentVariable(apiKeyEnv);
            if (string.IsNullOrEmpty(value))
            {
                return Fail(CliStrings.ConfigApiKeyEnvMissingFormat, apiKeyEnv);
            }

            resolved = value;
            return 0;
        }

        if (_secretPrompter.CanPrompt)
        {
            resolved = _secretPrompter.PromptSecret();
            return 0;
        }

        return Fail(CliStrings.ConfigApiKeyRequired);
    }

    /// <summary>
    /// config provider add --models-json 单条模型定义（camelCase；未知字段拒绝，防拼写静默丢失）。
    /// schema 与 ModelEntry 可设置子集对齐，pi 语义字段（name/reasoning:boolean/imageInput）不收，转换在桌面服务层。
    /// </summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class ProviderModelPayload
    {
        [JsonPropertyName("modelId")]
        public string? ModelId { get; set; }

        [JsonPropertyName("maxTokens")]
        public int? MaxTokens { get; set; }

        [JsonPropertyName("contextWindow")]
        public int? ContextWindow { get; set; }

        [JsonPropertyName("capabilities")]
        public List<string>? Capabilities { get; set; }

        [JsonPropertyName("enabled")]
        public bool? Enabled { get; set; }
    }

    /// <summary>
    /// 解析 --models-json / --models-file 批量模型载荷（设计 provider-models-batch-design §3.3）：坏 JSON / 条目非法直接报错；
    /// 条目级校验文案与单条 model add 同款（能力白名单 / 正整数）；key 冲突由调用方连同 models.json 一并判定。
    /// fromFile 决定错误文案指向哪个参数（--models-file 的错误不应让用户去查 --models-json）。
    /// </summary>
    private static bool TryParseModelsPayload(string json, bool fromFile, out List<ModelEntry> entries)
    {
        entries = [];

        List<ProviderModelPayload>? items;
        try
        {
            items = JsonSerializer.Deserialize<List<ProviderModelPayload>>(json);
        }
        catch (JsonException ex)
        {
            Fail(fromFile ? CliStrings.ConfigProviderModelsFileInvalidFormat : CliStrings.ConfigProviderModelsJsonInvalidFormat, ex.Message);
            return false;
        }

        if (items is null)
        {
            Fail(fromFile ? CliStrings.ConfigProviderModelsFileInvalidFormat : CliStrings.ConfigProviderModelsJsonInvalidFormat, "payload must be a JSON array");
            return false;
        }

        foreach (var item in items)
        {
            var modelId = item.ModelId?.Trim();
            if (string.IsNullOrEmpty(modelId))
            {
                Fail(CliStrings.ConfigModelKeyInvalidFormat);
                return false;
            }

            if ((item.MaxTokens is <= 0) || (item.ContextWindow is <= 0))
            {
                Fail(CliStrings.ConfigInvalidIntFormat,
                    item.MaxTokens is <= 0 ? item.MaxTokens : item.ContextWindow);
                return false;
            }

            List<string>? capabilities = null;
            if (item.Capabilities is not null)
            {
                foreach (var capability in item.Capabilities)
                {
                    if (!ModelEntry.KnownCapabilities.Contains(capability, StringComparer.OrdinalIgnoreCase))
                    {
                        Fail(CliStrings.ConfigModelCapabilityInvalidFormat,
                            capability, string.Join(", ", ModelEntry.KnownCapabilities));
                        return false;
                    }
                }

                capabilities = item.Capabilities;
            }

            entries.Add(new ModelEntry
            {
                ModelId = modelId,
                MaxTokens = item.MaxTokens,
                ContextWindow = item.ContextWindow,
                Enabled = item.Enabled ?? true,
                Capabilities = capabilities
            });
        }

        return true;
    }
    #region JSON 投影（CLI 输出契约）
    /// <summary>config provider list/get 投影；apiKey 只输出掩码信息。</summary>
    public sealed record ProviderJsonItem(
        string Name,
        string Adapter,
        string? BaseUrl,
        string? ApiKey,
        List<string> UsedBy,
        string State);
    #endregion
}
