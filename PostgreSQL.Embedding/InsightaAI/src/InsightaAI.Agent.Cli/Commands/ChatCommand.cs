using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Apps.Chat;
using Microsoft.Extensions.DependencyInjection;
using System.CommandLine;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// chat 命令适配器。
/// 只负责定义命令行参数，并把执行委托给当前 Scope 中的 IChatApplication。
/// </summary>
public static class ChatCommand
{
    public static Command Create(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);

        var command = new Command("chat", CliStrings.ChatDescription);
        var sessionOption = new Option<string?>("--session", CliStrings.ChatSessionOption);
        var continueOption = new Option<bool>(new[] { "-c", "--continue" }, CliStrings.ChatContinueOption);
        var workdirOption = new Option<string?>("--workdir", CliStrings.ChatWorkdirOption);
        var policyOption = new Option<string?>("--permission-policy",
            "Tool permission policy: default (per-call approval) or full-access (unattended, deny_list still applies).");
        command.AddOption(sessionOption);
        command.AddOption(continueOption);
        command.AddOption(workdirOption);
        command.AddOption(policyOption);
        command.SetHandler(
            (sessionId, continueLast, workDir, policyValue) => ExecuteInScopeAsync(scopeFactory, sessionId, continueLast, workDir, policyValue),
            sessionOption,
            continueOption,
            workdirOption,
            policyOption);
        return command;
    }

    private static async Task<int> ExecuteInScopeAsync(
        IServiceScopeFactory scopeFactory,
        string? sessionId,
        bool continueLast,
        string? workDir,
        string? policyValue)
    {
        if (!PermissionPolicyParser.TryParse(policyValue, out var policyOverride))
        {
            Console.Error.WriteLine($"Unknown --permission-policy '{policyValue}'. Expected default or full-access.");
            return 2;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var application = scope.ServiceProvider.GetRequiredService<IChatApplication>();
        return await application.RunAsync(sessionId, continueLast, workDir, policyOverride);
    }
}
