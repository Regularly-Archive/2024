using System.CommandLine;
using System.CommandLine.Invocation;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Models;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// config 命令的非交互子命令（config get/set、config provider CRUD、config model CRUD）。
/// 裸调 config provider / config model 仍进入交互向导；带子命令时走本类的机器友好入口。
/// JSON 输出契约与 skills/mcp 保持一致：camelCase、缩进、读操作专用。
/// </summary>
public static class ConfigReadWrite
{
    /// <summary>交互向导与非交互 add/set 共用的合法 adapter 集合（与 SelectAdapter 一致）。</summary>
    internal static readonly string[] KnownAdapters = ["openai", "openai-response", "anthropic", "gemini"];

    /// <summary>config get 支持的键（config.json 偏好字段）。</summary>
    private static readonly string[] KnownKeys =
    [
        "language", "primary_model", "secondary_model", "vision_model",
        "custom_instructions", "max_tool_rounds", "enable_builtin_tools",
        "parallel_tool_execution", "envs", "security"
    ];

    #region 装配

    /// <summary>beta4 中 SetHandler(handler, symbol) 只绑定不注册，option/argument 必须显式 Add。</summary>
    private static Command Bind(Command command, params Symbol[] symbols)
    {
        foreach (var symbol in symbols)
        {
            switch (symbol)
            {
                case Option option:
                    command.AddOption(option);
                    break;
                case Argument argument:
                    command.AddArgument(argument);
                    break;
            }
        }

        return command;
    }

    public static IEnumerable<Command> CreateProviderSubcommands()
    {
        var nameArgument = new Argument<string>("name", CliStrings.CommonProviderNameArgumentDescription);
        var jsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        var baseUrlOption = new Option<string?>("--base-url", CliStrings.CommonBaseUrlOptionDescription);
        var apiKeyOption = new Option<string?>("--api-key", CliStrings.CommonApiKeyOptionDescription);
        var apiKeyEnvOption = new Option<string?>("--api-key-env", CliStrings.CommonApiKeyEnvOptionDescription);
        var clearBaseUrlOption = new Option<bool>("--clear-base-url", CliStrings.CommonClearBaseUrlOption);

        var listCommand = Bind(
            new Command("list", CliStrings.ConfigProviderListDescription), jsonOption);
        listCommand.SetHandler((bool json) => ProviderListAsync(json), jsonOption);

        var getCommand = Bind(
            new Command("get", CliStrings.ConfigProviderGetDescription), nameArgument, jsonOption);
        getCommand.SetHandler((string name, bool json) => ProviderGetAsync(name, json), nameArgument, jsonOption);

        var addAdapterOption = new Option<string>("--adapter", CliStrings.CommonAdapterOptionDescription);
        var addCommand = Bind(
            new Command("add", CliStrings.ConfigProviderAddDescription),
            nameArgument, addAdapterOption, baseUrlOption, apiKeyOption, apiKeyEnvOption);
        addCommand.SetHandler(
            (string name, string adapter, string? baseUrl, string? apiKey, string? apiKeyEnv) =>
                ProviderAddAsync(name, adapter, baseUrl, apiKey, apiKeyEnv),
            nameArgument, addAdapterOption, baseUrlOption, apiKeyOption, apiKeyEnvOption);

        var setAdapterOption = new Option<string?>("--adapter", CliStrings.CommonAdapterOptionDescription);
        var setEnabledOption = new Option<bool?>("--enabled", CliStrings.CommonProviderEnabledOptionDescription);
        var setCommand = Bind(
            new Command("set", CliStrings.ConfigProviderSetDescription),
            nameArgument, setAdapterOption, baseUrlOption, clearBaseUrlOption, apiKeyOption, apiKeyEnvOption, setEnabledOption);
        setCommand.SetHandler(
            (string name, string? adapter, string? baseUrl, bool clearBaseUrl, string? apiKey, string? apiKeyEnv, bool? enabled) =>
                ProviderSetAsync(name, adapter, baseUrl, clearBaseUrl, apiKey, apiKeyEnv, enabled),
            nameArgument, setAdapterOption, baseUrlOption, clearBaseUrlOption, apiKeyOption, apiKeyEnvOption, setEnabledOption);

        var removeCommand = Bind(
            new Command("remove", CliStrings.ConfigProviderRemoveDescription), nameArgument);
        removeCommand.SetHandler((string name) => ProviderRemoveAsync(name), nameArgument);

        return [listCommand, getCommand, addCommand, setCommand, removeCommand];
    }

    public static IEnumerable<Command> CreateModelSubcommands()
    {
        var keyArgument = new Argument<string>("key", CliStrings.CommonModelKeyArgumentDescription);
        var jsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        var maxTokensOption = new Option<int?>("--max-tokens", CliStrings.CommonMaxTokensOptionDescription);
        var contextWindowOption = new Option<int?>("--context-window", CliStrings.CommonContextWindowOptionDescription);
        var clearMaxTokensOption = new Option<bool>("--clear-max-tokens", CliStrings.CommonClearMaxTokensOption);
        var clearContextWindowOption = new Option<bool>("--clear-context-window", CliStrings.CommonClearContextWindowOption);

        var listCommand = Bind(
            new Command("list", CliStrings.ConfigModelListDescription), jsonOption);
        listCommand.SetHandler((bool json) => ModelListAsync(json), jsonOption);

        var getCommand = Bind(
            new Command("get", CliStrings.ConfigModelGetDescription), keyArgument, jsonOption);
        getCommand.SetHandler((string key, bool json) => ModelGetAsync(key, json), keyArgument, jsonOption);

        var addModelIdOption = new Option<string>("--model-id", CliStrings.CommonModelIdOptionDescription);
        var addEnabledOption = new Option<bool>("--enabled", CliStrings.CommonEnabledOptionDescription);
        var addCapabilitiesOption = new Option<string?>("--capabilities", CliStrings.CommonCapabilitiesOptionDescription);
        var addCommand = Bind(
            new Command("add", CliStrings.ConfigModelAddDescription),
            keyArgument, addModelIdOption, maxTokensOption, contextWindowOption, addEnabledOption, addCapabilitiesOption);
        addCommand.SetHandler(
            (string key, string modelId, int? maxTokens, int? contextWindow, bool enabled, string? capabilities) =>
                ModelAddAsync(key, modelId, maxTokens, contextWindow, enabled, capabilities),
            keyArgument, addModelIdOption, maxTokensOption, contextWindowOption, addEnabledOption, addCapabilitiesOption);

        var setModelIdOption = new Option<string?>("--model-id", CliStrings.CommonModelIdOptionDescription);
        var setEnabledOption = new Option<bool?>("--enabled", CliStrings.CommonKeepEnabledOptionDescription);
        var setCapabilitiesOption = new Option<string?>("--capabilities", CliStrings.CommonCapabilitiesOptionDescription);
        var clearCapabilitiesOption = new Option<bool>("--clear-capabilities", CliStrings.CommonClearCapabilitiesOption);
        var setCommand = Bind(
            new Command("set", CliStrings.ConfigModelSetDescription),
            keyArgument, setModelIdOption, maxTokensOption, clearMaxTokensOption, contextWindowOption, clearContextWindowOption,
            setEnabledOption, setCapabilitiesOption, clearCapabilitiesOption);
        // model set 的 9 个绑定参数超出 SetHandler 泛型重载上限（8），改用 InvocationContext 手动取值。
        setCommand.SetHandler(async (InvocationContext ctx) =>
        {
            var pr = ctx.ParseResult;
            ctx.ExitCode = await ModelSetAsync(
                pr.GetValueForArgument(keyArgument),
                pr.GetValueForOption(setModelIdOption),
                pr.GetValueForOption(maxTokensOption),
                pr.GetValueForOption(clearMaxTokensOption),
                pr.GetValueForOption(contextWindowOption),
                pr.GetValueForOption(clearContextWindowOption),
                pr.GetValueForOption(setEnabledOption),
                pr.GetValueForOption(setCapabilitiesOption),
                pr.GetValueForOption(clearCapabilitiesOption));
        });

        var removeCommand = Bind(
            new Command("remove", CliStrings.ConfigModelRemoveDescription), keyArgument);
        removeCommand.SetHandler((string key) => ModelRemoveAsync(key), keyArgument);

        return [listCommand, getCommand, addCommand, setCommand, removeCommand];
    }

    public static Command CreateGetCommand()
    {
        var keyArgument = new Argument<string?>("key", () => null, CliStrings.ConfigGetKeyArgumentDescription);
        var jsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);

        var command = Bind(
            new Command("get", CliStrings.ConfigGetDescription), keyArgument, jsonOption);
        command.SetHandler((string? key, bool json) => HandleGetAsync(key, json), keyArgument, jsonOption);
        return command;
    }

    public static Command CreateSetCommand()
    {
        var keyArgument = new Argument<string>("key", CliStrings.ConfigSetKeyArgumentDescription);
        var valueArgument = new Argument<string>("value", CliStrings.ConfigSetValueArgumentDescription);

        var command = Bind(
            new Command("set", CliStrings.ConfigSetDescription), keyArgument, valueArgument);
        command.SetHandler((string key, string value) => HandleSetAsync(key, value), keyArgument, valueArgument);
        return command;
    }

    #endregion

    #region config get / set

    private static Task<int> HandleGetAsync(string? key, bool json)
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

    private static Task<int> HandleSetAsync(string key, string value)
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

    private static Task<int> ProviderListAsync(bool json)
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

    private static Task<int> ProviderGetAsync(string name, bool json)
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

    private static Task<int> ProviderAddAsync(string name, string adapter, string? baseUrl, string? apiKey, string? apiKeyEnv)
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

        auth.Providers[name] = new ProviderEntry
        {
            Adapter = adapter,
            ApiKey = resolvedKey ?? string.Empty,
            BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim()
        };
        auth.Save();

        AnsiConsole.MarkupLine($"[green]{CliStrings.ConfigSaved}[/]");
        AnsiConsole.MarkupLine($"[dim]  Auth: {Markup.Escape(AuthConfig.AuthConfigPath)}[/]");
        return Task.FromResult(0);
    }

    private static Task<int> ProviderSetAsync(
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

    private static Task<int> ProviderRemoveAsync(string name)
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

    private static Task<int> ModelListAsync(bool json)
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

    private static Task<int> ModelGetAsync(string key, bool json)
    {
        var config = CliConfig.Load();
        if (!config.Models.TryGetValue(key, out var entry))
        {
            return Task.FromResult(Fail(CliStrings.ConfigModelKeyNotFoundFormat, key));
        }

        var item = ToModelJsonItem(key, entry, config.PrimaryModel);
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

    private static Task<int> ModelAddAsync(string key, string modelId, int? maxTokens, int? contextWindow, bool enabled, string? capabilities)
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

    private static Task<int> ModelSetAsync(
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

    private static Task<int> ModelRemoveAsync(string key)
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
        return config.Models
            .Select(kvp => ToModelJsonItem(kvp.Key, kvp.Value, config.PrimaryModel))
            .OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static ModelJsonItem ToModelJsonItem(string key, ModelEntry entry, string? primaryModel) => new(
        key,
        entry.ModelId,
        entry.MaxTokens,
        entry.ContextWindow,
        entry.Reasoning != null,
        key == primaryModel,
        CliConfig.ParseModelReference(key).ProviderName,
        entry.Enabled,
        entry.Capabilities);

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
    private static int TryResolveApiKey(string? apiKey, string? apiKeyEnv, out string? resolved)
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

        if (!Console.IsInputRedirected)
        {
            resolved = AnsiConsole.Prompt(
                new TextPrompt<string>(CliStrings.ConfigApiKeyPrompt).Secret());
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
        List<string>? Capabilities);

    #endregion
}
