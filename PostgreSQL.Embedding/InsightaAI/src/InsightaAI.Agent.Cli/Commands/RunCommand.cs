using InsightaAI.Agent.Cli.Run;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using System.CommandLine;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>Registers the stable non-interactive <c>insighta run</c> process boundary.</summary>
public static class RunCommand
{
    public static Command Create(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);

        var command = new Command("run", "Run a non-interactive Agent task and emit JSONL events.");
        var taskArgument = new Argument<string?>("task", "Task text. Omit it when input is piped through stdin.")
        {
            Arity = ArgumentArity.ZeroOrOne
        };
        var sessionOption = new Option<string?>("--session", "Resume this main session.");
        var profileOption = new Option<string?>("--profile", "Use a global Insighta subagent profile.");
        var allowedToolsOption = new Option<string?>("--allowed-tools",
            "Comma-separated tool names to retain from the selected profile.");
        var permissionModeOption = new Option<string?>("--permission-mode",
            "Tool approval channel: none (default) or ipc. IPC answers approval requests on stdin, so <task> must be an argument.");
        var thinkingOption = new Option<string?>("--thinking",
            "Thinking level: default, fast, off, balance, or deep. Ignored with --profile.");

        command.AddArgument(taskArgument);
        command.AddOption(sessionOption);
        command.AddOption(profileOption);
        command.AddOption(allowedToolsOption);
        command.AddOption(permissionModeOption);
        command.AddOption(thinkingOption);
        command.SetHandler(
            (task, sessionId, profileId, allowedTools, permissionMode, thinking) => ExecuteAsync(
                scopeFactory, task, sessionId, profileId, ParseAllowedTools(allowedTools), permissionMode, thinking),
            taskArgument,
            sessionOption,
            profileOption,
            allowedToolsOption,
            permissionModeOption,
            thinkingOption);

        return command;
    }

    private static async Task<int> ExecuteAsync(
        IServiceScopeFactory scopeFactory,
        string? task,
        string? sessionId,
        string? profileId,
        IReadOnlyList<string>? allowedTools,
        string? permissionMode,
        string? thinking)
    {
        var permission = ParsePermissionMode(permissionMode);
        if (permission is null)
            return await WriteUsageFailureAsync(
                $"Unknown --permission-mode '{permissionMode}'. Expected none or ipc.");

        if (!TryParseThinking(thinking, out var thinkingPreference))
            return await WriteUsageFailureAsync(
                $"Unknown --thinking '{thinking}'. Expected default, fast, off, balance, or deep.");

        if (string.IsNullOrWhiteSpace(task))
        {
            if (permission == RunPermissionMode.Ipc)
                return await WriteUsageFailureAsync(
                    "IPC permission mode reserves standard input for approval responses; <task> must be an argument.");
            if (!Console.IsInputRedirected)
                return await WriteUsageFailureAsync("Task text is required. Provide <task> or pipe it through standard input.");
            task = await Console.In.ReadToEndAsync();
        }

        if (string.IsNullOrWhiteSpace(task))
            return await WriteUsageFailureAsync("Task text read from standard input is empty.");

        await using var scope = scopeFactory.CreateAsyncScope();
        var application = scope.ServiceProvider.GetRequiredService<RunApplication>();
        var result = await application.ExecuteAsync(new RunRequest
        {
            Input = task.Trim(),
            SessionId = sessionId,
            ProfileId = profileId,
            AllowedToolNames = allowedTools,
            Permission = permission.Value,
            Thinking = thinkingPreference
        }, Console.Out);
        return result.ExitCode;
    }

    /// <summary>
    /// Parses the thinking level. Returns false for an unknown value; sets
    /// <paramref name="preference"/> to null when omitted or "default" (model default).
    /// </summary>
    private static bool TryParseThinking(string? thinking, out ReasoningPreference? preference)
    {
        preference = null;
        if (string.IsNullOrWhiteSpace(thinking) || thinking.Equals("default", StringComparison.OrdinalIgnoreCase))
            return true;

        preference = thinking.ToLowerInvariant() switch
        {
            "fast" => ReasoningPreference.Fast,
            "off" => ReasoningPreference.Off,
            "balance" => ReasoningPreference.Balance,
            "deep" => ReasoningPreference.Deep,
            _ => null
        };
        return preference is not null;
    }

    private static RunPermissionMode? ParsePermissionMode(string? permissionMode)
    {
        if (string.IsNullOrWhiteSpace(permissionMode) || permissionMode.Equals("none", StringComparison.OrdinalIgnoreCase))
            return RunPermissionMode.None;
        return permissionMode.Equals("ipc", StringComparison.OrdinalIgnoreCase)
            ? RunPermissionMode.Ipc
            : null;
    }

    private static IReadOnlyList<string>? ParseAllowedTools(string? allowedTools)
    {
        if (allowedTools is null)
            return null;

        var names = allowedTools.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return names.Length > 0 ? names : [];
    }

    private static async Task<int> WriteUsageFailureAsync(string message)
    {
        await new RunJsonlWriter(Console.Out)
            .RunFailedAsync(null, message, exitCode: 2, CancellationToken.None);
        return 2;
    }
}
