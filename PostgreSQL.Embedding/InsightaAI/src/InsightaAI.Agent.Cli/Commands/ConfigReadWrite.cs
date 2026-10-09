using System.CommandLine;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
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
        var setCommand = Bind(
            new Command("set", CliStrings.ConfigProviderSetDescription),
            nameArgument, setAdapterOption, baseUrlOption, clearBaseUrlOption, apiKeyOption, apiKeyEnvOption);
        setCommand.SetHandler(
            (string name, string? adapter, string? baseUrl, bool clearBaseUrl, string? apiKey, string? apiKeyEnv) =>
                ProviderSetAsync(name, adapter, baseUrl, clearBaseUrl, apiKey, apiKeyEnv),
            nameArgument, setAdapterOption, baseUrlOption, clearBaseUrlOption, apiKeyOption, apiKeyEnvOption);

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
        var addCommand = Bind(
            new Command("add", CliStrings.ConfigModelAddDescription),
            keyArgument, addModelIdOption, maxTokensOption, contextWindowOption);
        addCommand.SetHandler(
            (string key, string modelId, int? maxTokens, int? contextWindow) =>
                ModelAddAsync(key, modelId, maxTokens, contextWindow),
            keyArgument, addModelIdOption, maxTokensOption, contextWindowOption);

        var setModelIdOption = new Option<string?>("--model-id", CliStrings.CommonModelIdOptionDescription);
        var setCommand = Bind(
            new Command("set", CliStrings.ConfigModelSetDescription),
            keyArgument, setModelIdOption, maxTokensOption, clearMaxTokensOption, contextWindowOption, clearContextWindowOption);
        setCommand.SetHandler(
            (string key, string? modelId, int? maxTokens, bool clearMaxTokens, int? contextWindow, bool clearContextWindow) =>
                ModelSetAsync(key, modelId, maxTokens, clearMaxTokens, contextWindow, clearContextWindow),
            keyArgument, setModelIdOption, maxTokensOption, clearMaxTokensOption, contextWindowOption, clearContextWindowOption);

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
                config.ParallelToolExecution, config.Envs, config.Security);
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
        var items = BuildProviderItems(auth);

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

        var item = ToProviderJsonItem(name, entry);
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
        string name, string? adapter, string? baseUrl, bool clearBaseUrl, string? apiKey, string? apiKeyEnv)
    {
        var auth = AuthConfig.Load();
        if (!auth.Providers.TryGetValue(name, out var entry))
        {
            return Task.FromResult(Fail(CliStrings.ConfigProviderNotFoundFormat, name));
        }

        if (baseUrl != null && clearBaseUrl)
        {
            return Task.FromResult(Fail(CliStrings.CommonExclusiveOptionsFormat, "--base-url", "--clear-base-url"));
        }

        if (adapter != null)
        {
            if (!KnownAdapters.Contains(adapter, StringComparer.Ordinal))
            {
                return Task.FromResult(Fail(CliStrings.ConfigAdapterInvalidFormat, adapter, string.Join(", ", KnownAdapters)));
            }

            entry.Adapter = adapter;
        }

        if (baseUrl != null)
        {
            entry.BaseUrl = baseUrl.Trim();
        }
        else if (clearBaseUrl)
        {
            entry.BaseUrl = null;
        }

        if (apiKey != null || apiKeyEnv != null)
        {
            if (TryResolveApiKey(apiKey, apiKeyEnv, out var resolvedKey) != 0)
            {
                return Task.FromResult(1);
            }

            entry.ApiKey = resolvedKey ?? string.Empty;
        }

        auth.Save();

        AnsiConsole.MarkupLine($"[green]{CliStrings.ConfigSaved}[/]");
        AnsiConsole.MarkupLine($"[dim]  Auth: {Markup.Escape(AuthConfig.AuthConfigPath)}[/]");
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

    private static List<ProviderJsonItem> BuildProviderItems(AuthConfig auth)
    {
        return auth.Providers
            .Select(kvp => ToProviderJsonItem(kvp.Key, kvp.Value))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static ProviderJsonItem ToProviderJsonItem(string name, ProviderEntry entry) => new(
        name,
        entry.Adapter,
        entry.BaseUrl,
        string.IsNullOrWhiteSpace(entry.ApiKey) ? null : entry.ApiKey);

    private static void WriteProviderLine(ProviderJsonItem item)
    {
        var keyDisplay = string.IsNullOrEmpty(item.ApiKey)
            ? "-"
            : $"***{item.ApiKey[^Math.Min(4, item.ApiKey.Length)..]}";
        AnsiConsole.MarkupLine(
            $"[green]{Markup.Escape(item.Name)}[/] [dim]({Markup.Escape(item.Adapter)})[/] {Markup.Escape(item.BaseUrl ?? "-")} key:{keyDisplay}");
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

    private static Task<int> ModelAddAsync(string key, string modelId, int? maxTokens, int? contextWindow)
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

        if ((maxTokens is <= 0) || (contextWindow is <= 0))
        {
            return Task.FromResult(Fail(CliStrings.ConfigInvalidIntFormat, maxTokens is <= 0 ? maxTokens : contextWindow));
        }

        config.Models[key] = new ModelEntry
        {
            ModelId = modelId,
            MaxTokens = maxTokens,
            ContextWindow = contextWindow
        };
        config.Save();

        WriteModelSaved();
        return Task.FromResult(0);
    }

    private static Task<int> ModelSetAsync(
        string key, string? modelId, int? maxTokens, bool clearMaxTokens, int? contextWindow, bool clearContextWindow)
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

        if (maxTokens is <= 0 || contextWindow is <= 0)
        {
            return Task.FromResult(Fail(CliStrings.ConfigInvalidIntFormat, maxTokens is <= 0 ? maxTokens : contextWindow));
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

        foreach (var (field, current) in new (string Field, string? Current)[]
                 {
                     ("primary_model", config.PrimaryModel),
                     ("secondary_model", config.SecondaryModel),
                     ("vision_model", config.VisionModel)
                 })
        {
            if (current == key)
            {
                return Task.FromResult(Fail(CliStrings.ConfigModelReferencedFormat, key, field));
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
        key == primaryModel);

    private static void WriteModelLine(ModelJsonItem item)
    {
        var extras = new List<string>();
        if (item.IsPrimary)
        {
            extras.Add("[green]primary[/]");
        }

        if (item.HasReasoning)
        {
            extras.Add("[dim]reasoning override[/]");
        }

        var suffix = extras.Count > 0 ? $"  [{string.Join(" ", extras)}]" : string.Empty;
        AnsiConsole.MarkupLine(
            $"[green]{Markup.Escape(item.Key)}[/] [dim]→[/] {Markup.Escape(item.ModelId)}{suffix}");
    }

    private static void WriteModelSaved()
    {
        AnsiConsole.MarkupLine($"[green]{CliStrings.ConfigSaved}[/]");
        AnsiConsole.MarkupLine($"[dim]  Config: {Markup.Escape(CliConfig.ConfigPath)}[/]");
        AnsiConsole.MarkupLine($"[dim]  Models: {Markup.Escape(CliConfig.ModelsPath)}[/]");
    }

    #endregion

    #region 共用工具

    /// <summary>
    /// 解析 API key：--api-key 与 --api-key-env 互斥；env 变量缺失时报错；
    /// 两者都未提供时，交互终端回退到 secret prompt，非交互 stdin 报错。
    /// 返回 0 表示成功，非 0 表示已输出错误。
    /// </summary>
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

    private static string FormatNullable(string? value) => value ?? "-";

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
        SecurityConfig Security);

    /// <summary>config get &lt;key&gt; 单键投影。</summary>
    public sealed record ConfigKeyJsonItem(string Key, object? Value);

    /// <summary>config provider list/get 投影；apiKey 只输出掩码信息。</summary>
    public sealed record ProviderJsonItem(
        string Name,
        string Adapter,
        string? BaseUrl,
        string? ApiKey);

    /// <summary>config model list/get 投影。</summary>
    public sealed record ModelJsonItem(
        string Key,
        string ModelId,
        int? MaxTokens,
        int? ContextWindow,
        bool HasReasoning,
        bool IsPrimary);

    #endregion
}
