using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Models;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Apps.Config;

/// <summary>
/// config 命令的非交互子命令（config get/set、config provider CRUD、config model CRUD）。
/// 裸调 config provider / config model 仍进入交互向导；带子命令时走本类的机器友好入口。
/// JSON 输出契约与 skills/mcp 保持一致：camelCase、缩进、读操作专用。
/// </summary>
public sealed partial class ConfigApplication
{
    private readonly ISecretPrompter _secretPrompter;

    /// <summary>secretPrompter 缺省走控制台实现；测试可注入假实现（应用层不再直接摸 Console）。</summary>
    public ConfigApplication(ISecretPrompter? secretPrompter = null)
    {
        _secretPrompter = secretPrompter ?? new ConsoleSecretPrompter();
    }
    /// <summary>交互向导与非交互 add/set 共用的合法 adapter 集合（与 SelectAdapter 一致）。</summary>
    internal static readonly string[] KnownAdapters = ["openai", "openai-response", "anthropic", "gemini"];

    /// <summary>config get 支持的键（config.json 偏好字段）。</summary>
    private static readonly string[] KnownKeys =
    [
        "language", "primary_model", "primary_thinking", "secondary_model", "vision_model",
        "custom_instructions", "max_tool_rounds", "enable_builtin_tools",
        "parallel_tool_execution", "envs", "security"
    ];



    #region config get / set

    public Task<int> HandleGetAsync(string? key, bool json)
    {
        var config = CliConfig.Load();

        if (key == null)
        {
            var item = new ConfigJsonItem(
                config.Language, config.PrimaryModel, config.SecondaryModel, config.VisionModel,
                config.CustomInstructions, config.MaxToolRounds, config.EnableBuiltInTools,
                config.ParallelToolExecution, config.Envs, config.Security, config.ModelDefaults);
            if (json)
            {
                WriteJson(item);
            }
            else
            {
                AnsiConsole.MarkupLine($"language             = {Markup.Escape(config.Language)}");
                AnsiConsole.MarkupLine($"primary_model        = {Markup.Escape(config.PrimaryModel)}");
                AnsiConsole.MarkupLine($"secondary_model      = {FormatNullable(config.SecondaryModel)}");
                AnsiConsole.MarkupLine($"vision_model         = {FormatNullable(config.VisionModel)}");
                AnsiConsole.MarkupLine($"custom_instructions  = {FormatNullable(EmptyToNull(config.CustomInstructions))}");
                AnsiConsole.MarkupLine($"max_tool_rounds      = {config.MaxToolRounds}");
                AnsiConsole.MarkupLine($"enable_builtin_tools = {config.EnableBuiltInTools}");
                AnsiConsole.MarkupLine($"parallel_tool_execution = {config.ParallelToolExecution}");
                AnsiConsole.MarkupLine($"envs                 = {JsonSerializer.Serialize(config.Envs)}");
                AnsiConsole.MarkupLine($"security             = {JsonSerializer.Serialize(config.Security)}");
                AnsiConsole.MarkupLine($"model_defaults       = {Markup.Escape(FormatModelSelectionSet(config.ModelDefaults))}");
            }

            return Task.FromResult(0);
        }

        if (!TryGetPreference(config, key, out var value))
        {
            return Task.FromResult(Fail(CliStrings.ConfigUnknownKeyFormat, key));
        }

        if (json)
        {
            WriteJson(new ConfigKeyJsonItem(key, value));
        }
        else
        {
            AnsiConsole.MarkupLine($"{Markup.Escape(key)} = {Markup.Escape(FormatValue(value))}");
        }

        return Task.FromResult(0);
    }

    public Task<int> HandleSetAsync(string key, string value)
    {
        var config = CliConfig.Load();

        switch (key)
        {
            case "language":
            {
                var lang = value.Trim().ToLowerInvariant() switch
                {
                    "auto" => CliCulture.Auto,
                    "en" or "en-us" => CliCulture.English,
                    "zh" or "zh-cn" => CliCulture.Chinese,
                    _ => null
                };
                if (lang == null)
                {
                    return Task.FromResult(Fail(CliStrings.ConfigInvalidLanguageFormat, value));
                }

                config.Language = lang;
                break;
            }

            case "primary_model":
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return Task.FromResult(Fail(CliStrings.ConfigValueRequiredFormat, key));
                }

                if (!config.Models.ContainsKey(value))
                {
                    return Task.FromResult(Fail(CliStrings.ConfigModelKeyNotFoundFormat, value));
                }

                config.PrimaryModel = value;
                WarnIfModelDisabled(config, value);
                break;
            }

            case "primary_thinking":
            {
                if (!RunCommand.TryParseThinking(value, out var thinking))
                {
                    return Task.FromResult(Fail(CliStrings.ConfigInvalidThinkingFormat, value));
                }

                // "" 与显式 default 同语义：清除槽位思考档位，回落模型默认（与 run --thinking 一致）
                config.ModelDefaults.Primary.Thinking = thinking;
                break;
            }

            case "secondary_model":
            case "vision_model":
            {
                var trimmed = value.Trim();
                if (trimmed.Length > 0 && !config.Models.ContainsKey(trimmed))
                {
                    return Task.FromResult(Fail(CliStrings.ConfigModelKeyNotFoundFormat, trimmed));
                }

                if (key == "secondary_model")
                {
                    config.SecondaryModel = trimmed.Length == 0 ? null : trimmed;
                }
                else
                {
                    config.VisionModel = trimmed.Length == 0 ? null : trimmed;
                }

                WarnIfModelDisabled(config, trimmed);
                break;
            }

            case "custom_instructions":
                config.CustomInstructions = value;
                break;

            case "max_tool_rounds":
            {
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rounds) || rounds <= 0)
                {
                    return Task.FromResult(Fail(CliStrings.ConfigInvalidIntFormat, value));
                }

                config.MaxToolRounds = rounds;
                break;
            }

            case "enable_builtin_tools":
            case "parallel_tool_execution":
            {
                if (!bool.TryParse(value, out var flag))
                {
                    return Task.FromResult(Fail(CliStrings.ConfigInvalidBoolFormat, value));
                }

                if (key == "enable_builtin_tools")
                {
                    config.EnableBuiltInTools = flag;
                }
                else
                {
                    config.ParallelToolExecution = flag;
                }

                break;
            }

            case "envs":
            case "security":
            case "models":
                return Task.FromResult(Fail(CliStrings.ConfigUnsupportedSetKeyFormat, key, CliConfig.ConfigPath));

            default:
                return Task.FromResult(Fail(CliStrings.ConfigUnknownKeyFormat, key));
        }

        config.Save();
        AnsiConsole.MarkupLine($"[green]✓[/] {CliStrings.Format("ConfigValueSetFormat", key, value)}");
        AnsiConsole.MarkupLine($"[dim]  Config: {Markup.Escape(CliConfig.ConfigPath)}[/]");

        if (key == "language")
        {
            CliCulture.Configure(config.Language);
        }

        return Task.FromResult(0);
    }

    public static bool TryGetPreference(CliConfig config, string key, out object? value)
    {
        switch (key)
        {
            case "language": value = config.Language; return true;
            case "primary_model": value = config.PrimaryModel; return true;
            case "primary_thinking": value = config.ModelDefaults.Primary.Thinking is { } t ? t.ToString().ToLowerInvariant() : ""; return true;
            case "secondary_model": value = config.SecondaryModel; return true;
            case "vision_model": value = config.VisionModel; return true;
            case "custom_instructions": value = config.CustomInstructions; return true;
            case "max_tool_rounds": value = config.MaxToolRounds; return true;
            case "enable_builtin_tools": value = config.EnableBuiltInTools; return true;
            case "parallel_tool_execution": value = config.ParallelToolExecution; return true;
            case "envs": value = config.Envs; return true;
            case "security": value = config.Security; return true;
            default: value = null; return false;
        }
    }

    #endregion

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

        var resolver = new InsightaAI.Agent.Cli.Services.ModelReasoningResolver(key, provider.Adapter, entry, catalog);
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

    #region config helpers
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
    /// config set *_model 指向已禁用模型时警告不拒绝（设计 §4.4：批量操作顺序自由）。
    /// </summary>
    private static void WarnIfModelDisabled(CliConfig config, string? modelKey)
    {
        if (string.IsNullOrWhiteSpace(modelKey))
        {
            return;
        }

        if (config.Models.TryGetValue(modelKey.Trim(), out var entry) && !entry.Enabled)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]{Markup.Escape(string.Format(CliStrings.ConfigModelDisabledWarningFormat, modelKey.Trim()))}[/]");
        }
    }

    private static string FormatNullable(string? value) => value ?? "-";

    private static string FormatModelSelectionSet(ModelSelectionSet set) =>
        $"primary={FormatModelSelection(set.Primary)}, secondary={FormatModelSelection(set.Secondary)}, vision={FormatModelSelection(set.Vision)}";

    private static string FormatModelSelection(ModelSelection selection) =>
        selection.Model is null
            ? "-"
            : selection.Thinking is null
                ? selection.Model
                : $"{selection.Model} ({selection.Thinking})";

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

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    private static string FormatValue(object? value) => value switch
    {
        null => "-",
        SecurityConfig security => JsonSerializer.Serialize(security),
        Dictionary<string, string> envs => JsonSerializer.Serialize(envs),
        _ => value.ToString() ?? "-"
    };

    private static void WriteJson(object payload)
    {
        Console.Out.WriteLine(
            JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }));
    }

    private static int Fail(string messageKey, params object?[] args)
    {
        Console.Error.WriteLine(
            args.Length == 0 ? CliStrings.Get(messageKey) : CliStrings.Format(messageKey, args));
        return 1;
    }

    #endregion

    #region JSON 投影（CLI 输出契约）

    /// <summary>config get 全量偏好投影（camelCase，与 skills/mcp 输出契约一致）。</summary>
    public sealed record ConfigJsonItem(
        string Language,
        string PrimaryModel,
        string? SecondaryModel,
        string? VisionModel,
        string CustomInstructions,
        int MaxToolRounds,
        bool EnableBuiltinTools,
        bool ParallelToolExecution,
        Dictionary<string, string> Envs,
        SecurityConfig Security,
        ModelSelectionSet ModelDefaults);

    /// <summary>config get &lt;key&gt; 单键投影。</summary>
    public sealed record ConfigKeyJsonItem(string Key, object? Value);

    /// <summary>config provider list/get 投影；apiKey 只输出掩码信息。</summary>
    public sealed record ProviderJsonItem(
        string Name,
        string Adapter,
        string? BaseUrl,
        string? ApiKey,
        List<string> UsedBy,
        string State);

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
