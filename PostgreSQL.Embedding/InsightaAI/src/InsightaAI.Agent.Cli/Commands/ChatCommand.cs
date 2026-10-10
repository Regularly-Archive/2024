using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Services;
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
        command.AddOption(sessionOption);
        command.AddOption(continueOption);
        command.AddOption(workdirOption);
        command.SetHandler(
            (sessionId, continueLast, workDir) => ExecuteInScopeAsync(scopeFactory, sessionId, continueLast, workDir),
            sessionOption,
            continueOption,
            workdirOption);
        return command;
    }

    private static async Task<int> ExecuteInScopeAsync(
        IServiceScopeFactory scopeFactory,
        string? sessionId,
        bool continueLast,
        string? workDir)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var application = scope.ServiceProvider.GetRequiredService<IChatApplication>();
        return await application.RunAsync(sessionId, continueLast, workDir);
    }
}
