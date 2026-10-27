using System.CommandLine;
using System.CommandLine.Invocation;
using InsightaAI.Agent.Cli.Apps.Config;
using Microsoft.Extensions.DependencyInjection;
using InsightaAI.Agent.Cli.Localization;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// config 命令 - 配置 Provider、Model 和系统设置
/// </summary>
public static class ConfigCommand
{
    /// <summary>
    /// 创建命令对象
    /// </summary>
    public static Command Create(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);

        var command = new Command("config", CliStrings.ConfigDescription);

        var providerCommand = new Command("provider", CliStrings.ConfigProviderDescription);
        providerCommand.SetHandler(() => ExecAsync(scopeFactory, app => app.HandleProviderManagerAsync()));
        foreach (var sub in CreateProviderSubcommands(scopeFactory))
        {
            providerCommand.AddCommand(sub);
        }

        var modelCommand = new Command("model", CliStrings.ConfigModelDescription);
        modelCommand.SetHandler(() => ExecAsync(scopeFactory, app => app.HandleModelManagerAsync()));
        foreach (var sub in CreateModelSubcommands(scopeFactory))
        {
            modelCommand.AddCommand(sub);
        }

        var languageCommand = new Command("language", CliStrings.ConfigLanguageDescription);
        languageCommand.SetHandler(() => ExecAsync(scopeFactory, app => app.HandleLanguageDisplayAsync()));

        command.AddCommand(CreateGetCommand(scopeFactory));
        command.AddCommand(CreateSetCommand(scopeFactory));
        command.AddCommand(providerCommand);
        command.AddCommand(modelCommand);
        command.AddCommand(languageCommand);

        return command;
    }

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

    private static IEnumerable<Command> CreateProviderSubcommands(IServiceScopeFactory scopeFactory)
    {
        var nameArgument = new Argument<string>("name", CliStrings.CommonProviderNameArgumentDescription);
        var jsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        var baseUrlOption = new Option<string?>("--base-url", CliStrings.CommonBaseUrlOptionDescription);
        var apiKeyOption = new Option<string?>("--api-key", CliStrings.CommonApiKeyOptionDescription);
        var apiKeyEnvOption = new Option<string?>("--api-key-env", CliStrings.CommonApiKeyEnvOptionDescription);
        var clearBaseUrlOption = new Option<bool>("--clear-base-url", CliStrings.CommonClearBaseUrlOption);

        var listCommand = Bind(
            new Command("list", CliStrings.ConfigProviderListDescription), jsonOption);
        listCommand.SetHandler((bool json) => ExecAsync(scopeFactory, app => app.ProviderListAsync(json)), jsonOption);

        var getCommand = Bind(
            new Command("get", CliStrings.ConfigProviderGetDescription), nameArgument, jsonOption);
        getCommand.SetHandler((string name, bool json) => ExecAsync(scopeFactory, app => app.ProviderGetAsync(name, json)), nameArgument, jsonOption);

        var addAdapterOption = new Option<string>("--adapter", CliStrings.CommonAdapterOptionDescription);
        var addModelsJsonOption = new Option<string?>("--models-json", CliStrings.CommonModelsJsonOptionDescription);
        var addModelsFileOption = new Option<string?>("--models-file", CliStrings.CommonModelsFileOptionDescription);
        var addCommand = Bind(
            new Command("add", CliStrings.ConfigProviderAddDescription),
            nameArgument, addAdapterOption, baseUrlOption, apiKeyOption, apiKeyEnvOption, addModelsJsonOption, addModelsFileOption);
        addCommand.SetHandler(
            (string name, string adapter, string? baseUrl, string? apiKey, string? apiKeyEnv, string? modelsJson, string? modelsFile) =>
                ExecAsync(scopeFactory, app => app.ProviderAddAsync(name, adapter, baseUrl, apiKey, apiKeyEnv, modelsJson, modelsFile)),
            nameArgument, addAdapterOption, baseUrlOption, apiKeyOption, apiKeyEnvOption, addModelsJsonOption, addModelsFileOption);

        var setAdapterOption = new Option<string?>("--adapter", CliStrings.CommonAdapterOptionDescription);
        var setEnabledOption = new Option<bool?>("--enabled", CliStrings.CommonProviderEnabledOptionDescription);
        var setCommand = Bind(
            new Command("set", CliStrings.ConfigProviderSetDescription),
            nameArgument, setAdapterOption, baseUrlOption, clearBaseUrlOption, apiKeyOption, apiKeyEnvOption, setEnabledOption);
        setCommand.SetHandler(
            (string name, string? adapter, string? baseUrl, bool clearBaseUrl, string? apiKey, string? apiKeyEnv, bool? enabled) =>
                ExecAsync(scopeFactory, app => app.ProviderSetAsync(name, adapter, baseUrl, clearBaseUrl, apiKey, apiKeyEnv, enabled)),
            nameArgument, setAdapterOption, baseUrlOption, clearBaseUrlOption, apiKeyOption, apiKeyEnvOption, setEnabledOption);

        var removeCommand = Bind(
            new Command("remove", CliStrings.ConfigProviderRemoveDescription), nameArgument);
        removeCommand.SetHandler((string name) => ExecAsync(scopeFactory, app => app.ProviderRemoveAsync(name)), nameArgument);

        return [listCommand, getCommand, addCommand, setCommand, removeCommand];
    }

    private static IEnumerable<Command> CreateModelSubcommands(IServiceScopeFactory scopeFactory)
    {
        var keyArgument = new Argument<string>("key", CliStrings.CommonModelKeyArgumentDescription);
        var jsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        var maxTokensOption = new Option<int?>("--max-tokens", CliStrings.CommonMaxTokensOptionDescription);
        var contextWindowOption = new Option<int?>("--context-window", CliStrings.CommonContextWindowOptionDescription);
        var clearMaxTokensOption = new Option<bool>("--clear-max-tokens", CliStrings.CommonClearMaxTokensOption);
        var clearContextWindowOption = new Option<bool>("--clear-context-window", CliStrings.CommonClearContextWindowOption);

        var listCommand = Bind(
            new Command("list", CliStrings.ConfigModelListDescription), jsonOption);
        listCommand.SetHandler((bool json) => ExecAsync(scopeFactory, app => app.ModelListAsync(json)), jsonOption);

        var getCommand = Bind(
            new Command("get", CliStrings.ConfigModelGetDescription), keyArgument, jsonOption);
        getCommand.SetHandler((string key, bool json) => ExecAsync(scopeFactory, app => app.ModelGetAsync(key, json)), keyArgument, jsonOption);

        var addModelIdOption = new Option<string>("--model-id", CliStrings.CommonModelIdOptionDescription);
        var addEnabledOption = new Option<bool>("--enabled", CliStrings.CommonEnabledOptionDescription);
        addEnabledOption.SetDefaultValue(true);
        var addCapabilitiesOption = new Option<string?>("--capabilities", CliStrings.CommonCapabilitiesOptionDescription);
        var addCommand = Bind(
            new Command("add", CliStrings.ConfigModelAddDescription),
            keyArgument, addModelIdOption, maxTokensOption, contextWindowOption, addEnabledOption, addCapabilitiesOption);
        addCommand.SetHandler(
            (string key, string modelId, int? maxTokens, int? contextWindow, bool enabled, string? capabilities) =>
                ExecAsync(scopeFactory, app => app.ModelAddAsync(key, modelId, maxTokens, contextWindow, enabled, capabilities)),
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
            ctx.ExitCode = await ExecAsync(scopeFactory, app => app.ModelSetAsync(
                pr.GetValueForArgument(keyArgument),
                pr.GetValueForOption(setModelIdOption),
                pr.GetValueForOption(maxTokensOption),
                pr.GetValueForOption(clearMaxTokensOption),
                pr.GetValueForOption(contextWindowOption),
                pr.GetValueForOption(clearContextWindowOption),
                pr.GetValueForOption(setEnabledOption),
                pr.GetValueForOption(setCapabilitiesOption),
                pr.GetValueForOption(clearCapabilitiesOption)));
        });

        var removeCommand = Bind(
            new Command("remove", CliStrings.ConfigModelRemoveDescription), keyArgument);
        removeCommand.SetHandler((string key) => ExecAsync(scopeFactory, app => app.ModelRemoveAsync(key)), keyArgument);

        var testTimeoutOption = new Option<int?>("--timeout", CliStrings.ConfigModelTestTimeoutOptionDescription);
        var testCommand = Bind(
            new Command("test", CliStrings.ConfigModelTestDescription), keyArgument, testTimeoutOption, jsonOption);
        testCommand.SetHandler(
            (string key, int? timeout, bool json) => ExecAsync(scopeFactory, app => app.ModelTestAsync(key, timeout, json)),
            keyArgument, testTimeoutOption, jsonOption);

        return [listCommand, getCommand, addCommand, setCommand, testCommand, removeCommand];
    }

    private static Command CreateGetCommand(IServiceScopeFactory scopeFactory)
    {
        var keyArgument = new Argument<string?>("key", () => null, CliStrings.ConfigGetKeyArgumentDescription);
        var jsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);

        var command = Bind(
            new Command("get", CliStrings.ConfigGetDescription), keyArgument, jsonOption);
        command.SetHandler((string? key, bool json) => ExecAsync(scopeFactory, app => app.HandleGetAsync(key, json)), keyArgument, jsonOption);
        return command;
    }

    private static Command CreateSetCommand(IServiceScopeFactory scopeFactory)
    {
        var keyArgument = new Argument<string>("key", CliStrings.ConfigSetKeyArgumentDescription);
        var valueArgument = new Argument<string>("value", CliStrings.ConfigSetValueArgumentDescription);

        var command = Bind(
            new Command("set", CliStrings.ConfigSetDescription), keyArgument, valueArgument);
        command.SetHandler((string key, string value) => ExecAsync(scopeFactory, app => app.HandleSetAsync(key, value)), keyArgument, valueArgument);
        return command;
    }

    #endregion

    /// <summary>在独立 DI Scope 中解析 ConfigApplication 并执行一次命令逻辑（对齐 ChatCommand 的委托模式）。</summary>
    private static async Task<int> ExecAsync(
        IServiceScopeFactory scopeFactory, Func<ConfigApplication, Task<int>> action)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ConfigApplication>());
    }
}
