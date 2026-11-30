using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Tools;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Models;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Apps.Config;

public sealed partial class ConfigApplication
{
    #region config get / set

    public Task<int> HandleGetAsync(string? key, bool json)
    {
        var config = CliConfig.Load();

        if (key == null)
        {
            var item = new ConfigJsonItem(
                config.Language, config.PrimaryModel, config.SecondaryModel, config.VisionModel,
                config.CustomInstructions, config.MaxToolRounds, config.EnableBuiltInTools,
                config.ParallelToolExecution, config.Envs, config.Security, config.ModelDefaults,
                config.Subagent);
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
                AnsiConsole.MarkupLine($"enable_stop_check    = {config.EnableStopCheck}");
                AnsiConsole.MarkupLine($"envs                 = {JsonSerializer.Serialize(config.Envs)}");
                AnsiConsole.MarkupLine($"security             = {JsonSerializer.Serialize(config.Security)}");
                AnsiConsole.MarkupLine($"model_defaults       = {Markup.Escape(FormatModelSelectionSet(config.ModelDefaults))}");
                AnsiConsole.MarkupLine($"subagent             = {JsonSerializer.Serialize(config.Subagent)}");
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
            case "enable_stop_check":
                {
                    if (!bool.TryParse(value, out var flag))
                    {
                        return Task.FromResult(Fail(CliStrings.ConfigInvalidBoolFormat, value));
                    }

                    if (key == "enable_builtin_tools")
                    {
                        config.EnableBuiltInTools = flag;
                    }
                    else if (key == "parallel_tool_execution")
                    {
                        config.ParallelToolExecution = flag;
                    }
                    else
                    {
                        config.EnableStopCheck = flag;
                    }

                    break;
                }

            case "subagent.approval":
                {
                    var trimmed = value.Trim().ToLowerInvariant();
                    if (trimmed is not ("silent" or "passthrough"))
                    {
                        return Task.FromResult(Fail(CliStrings.ConfigInvalidSubagentApprovalFormat, value));
                    }

                    config.Subagent.Approval = trimmed == "passthrough"
                        ? SubagentApprovalPolicy.Passthrough
                        : SubagentApprovalPolicy.Silent;
                    break;
                }

            case "subagent.max_delegations":
                {
                    if (!TryParseInRange(value, 1, DelegateToolDefaults.MaxDelegations, out var delegations))
                    {
                        return Task.FromResult(Fail(
                            CliStrings.ConfigInvalidSubagentRangeFormat, key, value, 1, DelegateToolDefaults.MaxDelegations));
                    }

                    config.Subagent.MaxDelegations = delegations;
                    break;
                }

            case "subagent.max_concurrency":
                {
                    if (!TryParseInRange(value, 1, DelegateToolDefaults.MaxDelegations, out var concurrency))
                    {
                        return Task.FromResult(Fail(
                            CliStrings.ConfigInvalidSubagentRangeFormat, key, value, 1, DelegateToolDefaults.MaxDelegations));
                    }

                    config.Subagent.MaxConcurrency = concurrency;
                    break;
                }

            case "subagent.default_max_tool_rounds":
                {
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rounds) || rounds <= 0)
                    {
                        return Task.FromResult(Fail(CliStrings.ConfigInvalidIntFormat, value));
                    }

                    config.Subagent.DefaultMaxToolRounds = rounds;
                    break;
                }

            case "envs":
            case "security":
            case "models":
                return Task.FromResult(Fail(CliStrings.ConfigUnsupportedSetKeyFormat, key, CliConfig.ConfigPath));

            default:
                return Task.FromResult(Fail(CliStrings.ConfigUnknownKeyFormat, key));
        }

        try
        {
            config.Subagent.Validate();
        }
        catch (InvalidSubagentConfigException ex)
        {
            return Task.FromResult(Fail(ex.Message));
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
            case "enable_stop_check": value = config.EnableStopCheck; return true;
            case "subagent.approval": value = config.Subagent.Approval.ToString().ToLowerInvariant(); return true;
            case "subagent.max_delegations": value = config.Subagent.MaxDelegations; return true;
            case "subagent.max_concurrency": value = config.Subagent.MaxConcurrency; return true;
            case "subagent.default_max_tool_rounds": value = config.Subagent.DefaultMaxToolRounds; return true;
            case "envs": value = config.Envs; return true;
            case "security": value = config.Security; return true;
            default: value = null; return false;
        }
    }

    #endregion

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

    private static bool TryParseInRange(string value, int min, int max, out int parsed)
    {
        parsed = 0;
        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
            && parsed >= min && parsed <= max;
    }

    private static string FormatModelSelectionSet(ModelSelectionSet set) =>
        $"primary={FormatModelSelection(set.Primary)}, secondary={FormatModelSelection(set.Secondary)}, vision={FormatModelSelection(set.Vision)}";

    private static string FormatModelSelection(ModelSelection selection) =>
        selection.Model is null
            ? "-"
            : selection.Thinking is null
                ? selection.Model
                : $"{selection.Model} ({selection.Thinking})";

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    private static string FormatValue(object? value) => value switch
    {
        null => "-",
        SecurityConfig security => JsonSerializer.Serialize(security),
        Dictionary<string, string> envs => JsonSerializer.Serialize(envs),
        _ => value.ToString() ?? "-"
    };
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
        ModelSelectionSet ModelDefaults,
        SubagentConfig Subagent);

    /// <summary>config get &lt;key&gt; 单键投影。</summary>
    public sealed record ConfigKeyJsonItem(string Key, object? Value);
    #endregion
}
