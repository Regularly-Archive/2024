using InsightaAI.Agent.Cli.Localization;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Apps.Config;

/// <summary>
/// 交互式密钥输入抽象：ConfigApplication 经此获取 API key，不再直接依赖 Console 输入状态。
/// </summary>
public interface ISecretPrompter
{
    /// <summary>当前环境是否允许交互式输入（如终端未被重定向）。</summary>
    bool CanPrompt { get; }

    /// <summary>交互式读取机密输入（回显隐藏）。</summary>
    string PromptSecret();
}

/// <summary>默认控制台实现。</summary>
public sealed class ConsoleSecretPrompter : ISecretPrompter
{
    public bool CanPrompt => !Console.IsInputRedirected;

    public string PromptSecret() =>
        AnsiConsole.Prompt(new TextPrompt<string>(CliStrings.ConfigApiKeyPrompt).Secret());
}
