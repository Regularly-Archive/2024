using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>Registers the stable non-interactive <c>insighta run</c> process boundary.</summary>
public static class RunCommand
{
    public static Command Create(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);

        var command = new Command("run", "Run a non-interactive Agent task and emit JSONL events.");
        var taskArgument = new Argument<string?>("task",
            "Task text. Under the full-access policy it may be piped through stdin; the default policy reserves stdin for approval responses.")
        {
            Arity = ArgumentArity.ZeroOrOne
        };
        var sessionOption = new Option<string?>("--session", "Resume this main session.");
        var profileOption = new Option<string?>("--profile", "Use a global Insighta subagent profile.");
        var taskFileOption = new Option<string?>("--task-file",
            "Read the task text from a file instead of <task>. Avoids shell escaping and the 32K Windows command-line limit.");
        var allowedToolsOption = new Option<string?>("--allowed-tools",
            "Comma-separated tool names to retain from the selected profile.");
        var permissionPolicyOption = new Option<string?>("--permission-policy",
            "Tool permission policy: default (per-call approval) or full-access (unattended, deny_list still applies).");
        var thinkingOption = new Option<string?>("--thinking",
            "Thinking level: default, fast, off, balance, or deep. Ignored with --profile.");
        var workdirOption = new Option<string?>("--workdir",
            "Working directory for a new session. Cannot be combined with --session.");
        var modelOption = new Option<string?>("--model",
            "Override the primary model for this run only (provider/model). Cannot be combined with --profile.");
        var secondaryModelOption = new Option<string?>("--secondary-model",
            "Override the secondary model for this run only (provider/model). Cannot be combined with --profile.");
        var visionModelOption = new Option<string?>("--vision-model",
            "Override the vision model for this run only (provider/model). Cannot be combined with --profile.");

        command.AddArgument(taskArgument);
        command.AddOption(sessionOption);
        command.AddOption(profileOption);
        command.AddOption(taskFileOption);
        command.AddOption(allowedToolsOption);
        command.AddOption(permissionPolicyOption);
        command.AddOption(thinkingOption);
        command.AddOption(workdirOption);
        command.AddOption(modelOption);
        command.AddOption(secondaryModelOption);
        command.AddOption(visionModelOption);

        // 11 个绑定参数超出 SetHandler 泛型重载上限（8），改用 InvocationContext 手动取值。
        command.SetHandler(async (InvocationContext ctx) =>
        {
            var pr = ctx.ParseResult;
            ctx.ExitCode = await ExecuteAsync(
                scopeFactory,
                pr.GetValueForArgument(taskArgument),
                pr.GetValueForOption(sessionOption),
                pr.GetValueForOption(profileOption),
                pr.GetValueForOption(taskFileOption),
                ParseAllowedTools(pr.GetValueForOption(allowedToolsOption)),
                pr.GetValueForOption(permissionPolicyOption),
                pr.GetValueForOption(thinkingOption),
                pr.GetValueForOption(workdirOption),
                pr.GetValueForOption(modelOption),
                pr.GetValueForOption(secondaryModelOption),
                pr.GetValueForOption(visionModelOption));
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        IServiceScopeFactory scopeFactory,
        string? task,
        string? sessionId,
        string? profileId,
        string? taskFile,
        IReadOnlyList<string>? allowedTools,
        string? permissionPolicyValue,
        string? thinking,
        string? workDir,
        string? model,
        string? secondaryModel,
        string? visionModel)
    {
        if (!PermissionPolicyParser.TryParse(permissionPolicyValue, out var permissionPolicy))
            return await WriteUsageFailureAsync(
                $"Unknown --permission-policy '{permissionPolicyValue}'. Expected default or full-access.");

        if (!TryParseThinking(thinking, out var thinkingPreference))
            return await WriteUsageFailureAsync(
                $"Unknown --thinking '{thinking}'. Expected default, fast, off, balance, or deep.");

        // Explicit --thinking default must be distinguishable from an omitted flag: persistence
        // normalizes Default to "clear the override" (same as sessions update --thinking default).
        if (thinking is not null && thinkingPreference is null)
            thinkingPreference = ReasoningPreference.Default;

        if (taskFile is not null && !string.IsNullOrWhiteSpace(task))
            return await WriteUsageFailureAsync("Provide either <task> or --task-file, not both.");

        if (taskFile is not null)
        {
            if (!File.Exists(taskFile))
                return await WriteUsageFailureAsync($"--task-file '{taskFile}' does not exist.");
            task = await File.ReadAllTextAsync(taskFile);
        }

        if (string.IsNullOrWhiteSpace(task))
        {
            // stdin ownership follows the policy (design D5): Default parks the approval
            // reader on stdin, so the task must arrive via <task> or --task-file;
            // FullAccess never reads stdin and keeps the pipe-the-task habit.
            if (permissionPolicy == PermissionPolicy.Default)
                return await WriteUsageFailureAsync(
                    "The default permission policy reserves standard input for approval responses; provide <task> or --task-file.");
            if (!Console.IsInputRedirected)
                return await WriteUsageFailureAsync("Task text is required. Provide <task> or pipe it through standard input.");
            // 显式 UTF-8：Console.In 在 Windows 中文系统按 CP936 解码管道字节，见 RunApplication。
            task = await new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: false)
                .ReadToEndAsync();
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
            PermissionPolicy = permissionPolicy,
            Thinking = thinkingPreference,
            WorkDir = workDir,
            Model = model,
            SecondaryModel = secondaryModel,
            VisionModel = visionModel
        }, Console.Out);
        return result.ExitCode;
    }

    /// <summary>
    /// Parses the thinking level. Returns false for an unknown value; sets
    /// <paramref name="preference"/> to null when omitted or "default" (model default).
    /// </summary>
    internal static bool TryParseThinking(string? thinking, out ReasoningPreference? preference)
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
