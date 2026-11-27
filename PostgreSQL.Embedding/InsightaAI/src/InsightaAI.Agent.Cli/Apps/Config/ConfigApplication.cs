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

/// <summary>
/// config 命令的非交互子命令（config get/set、config provider CRUD、config model CRUD、config model test）。
/// 裸调 config provider / config model 仍进入交互向导；带子命令时走本类的机器友好入口。
/// JSON 输出契约与 skills/mcp 保持一致：camelCase、缩进、读操作专用。
/// </summary>
public sealed partial class ConfigApplication
{
    private readonly ISecretPrompter _secretPrompter;

    /// <summary>Host 容器提供的 LLM 客户端工厂（AddLlmClientFactory，共享 resilience HttpClient）；测试可空。</summary>
    private readonly InsightaAI.LLM.LlmClientFactory? _llmClientFactory;

    /// <summary>secretPrompter 缺省走控制台实现；测试可注入假实现（应用层不再直接摸 Console）。</summary>
    public ConfigApplication(ISecretPrompter? secretPrompter = null, InsightaAI.LLM.LlmClientFactory? llmClientFactory = null)
    {
        _secretPrompter = secretPrompter ?? new ConsoleSecretPrompter();
        _llmClientFactory = llmClientFactory;
    }
    /// <summary>交互向导与非交互 add/set 共用的合法 adapter 集合（与 SelectAdapter 一致）。</summary>
    internal static readonly string[] KnownAdapters = ["openai", "openai-response", "anthropic", "gemini"];

    /// <summary>config get 支持的键（config.json 偏好字段）。</summary>
    private static readonly string[] KnownKeys =
    [
        "language", "primary_model", "primary_thinking", "secondary_model", "vision_model",
        "custom_instructions", "max_tool_rounds", "enable_builtin_tools",
        "parallel_tool_execution", "enable_stop_check", "envs", "security"
    ];


    #region 共享输出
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
}
