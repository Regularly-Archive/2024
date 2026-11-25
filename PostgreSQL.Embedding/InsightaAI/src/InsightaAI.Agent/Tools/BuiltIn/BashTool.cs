using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Harness.Local;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Tools.BuiltIn;

/// <summary>
/// Shell 命令执行工具
/// 通过 IShellExecutor 接口支持多种执行环境（本地、Docker、远程等）
/// </summary>
public class BashTool : ITool, IToolResultProjector
{
    private readonly IShellExecutor _shellExecutor;

    public string Name => "bash";

    public ToolDefinition Definition { get; }

    public BashTool(IShellExecutor shellExecutor)
    {
        _shellExecutor = shellExecutor;

        Definition = new ToolDefinition
        {
            Name = Name,
            Description = "Execute shell commands. Suitable for running system commands, scripts, building code, etc." +
                         $" Commands are terminated after {(int)LocalShellExecutor.DefaultTimeout.TotalSeconds} seconds; partial output is preserved." +
                         " Split long-running work into smaller steps or run it in the background." +
                         "On Windows, uses PowerShell; on Linux/Mac, uses Bash." +
                         "On Windows, prefer PowerShell cmdlets over native commands (Chinese output may be garbled)." +
                         "Common mappings: ipconfig → Get-NetIPAddress, tasklist → Get-Process, dir → Get-ChildItem, " +
                         "findstr → Select-String, mkdir → New-Item -ItemType Directory, del → Remove-Item, " +
                         "copy → Copy-Item, move → Move-Item, type → Get-Content, echo → Write-Output",
            Schema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    command = new
                    {
                        type = "string",
                        description = "The shell command to execute"
                    },
                    working_directory = new
                    {
                        type = "string",
                        description = "The working directory for command execution. Defaults to the current directory."
                    }
                },
                required = new[] { "command" }
            })
        };
    }

    public async Task<ToolResult> ExecuteAsync(
        IDictionary<string, object> args,
        ToolExecutionContext context)
    {
        try
        {
            // 获取参数
            var arguments = new ToolArgumentReader(Definition.Schema, args);
            var command = arguments.GetString("command");
            arguments.TryGetString("working_directory", out var workingDirectory);

            // 安全检查：禁止危险命令（底线集，只拦"一眼灾难"形态）
            if (IsDangerousCommand(command, out var matchedRule))
            {
                return ToolResult.FromError(
                    $"This command is blocked for safety reasons. Matched rule: '{matchedRule}'. " +
                    "This built-in guard only blocks catastrophic operations (e.g. disk formatting, " +
                    "recursive deletion of root/home); policy-level restrictions belong to the security deny_list.");
            }

            // 执行命令
            await context.Progress.ReportAsync(new ToolProgressUpdate
            {
                Kind = ToolProgressKind.Status,
                Message = "Shell command started."
            }, context.CancellationToken);

            var result = _shellExecutor is IStreamingShellExecutor streamingExecutor
                ? await streamingExecutor.ExecuteStreamingAsync(
                    command,
                    workingDirectory,
                    (stream, text, cancellationToken) => context.Progress.ReportAsync(new ToolProgressUpdate
                    {
                        Kind = ToolProgressKind.Output,
                        Stream = stream,
                        Text = text
                    }, cancellationToken),
                    context.CancellationToken)
                : await _shellExecutor.ExecuteAsync(
                    command,
                    workingDirectory,
                    context.CancellationToken);

            // 格式化输出
            var sb = new System.Text.StringBuilder();

            if (!string.IsNullOrEmpty(result.Stdout))
            {
                sb.AppendLine(result.Stdout);
            }

            if (!string.IsNullOrEmpty(result.Stderr))
            {
                sb.AppendLine($"[stderr] {result.Stderr}");
            }

            if (result.TimedOut)
            {
                sb.AppendLine(
                    $"[timeout] Command was terminated after exceeding the {(int)LocalShellExecutor.DefaultTimeout.TotalSeconds}s execution timeout. " +
                    "Partial output above was preserved. Split the work into smaller steps or run the command in the background.");
            }

            sb.AppendLine($"[exit_code] {result.ExitCode}");

            var output = sb.ToString().TrimEnd();

            // 检查输出长度
            return result.Success
                ? ToolResult.FromText(output)
                : ToolResult.FromError(output);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.FromError($"Failed to execute command: {ex.Message}");
        }
    }

    public ToolResultRetentionPolicy RetentionPolicy { get; } = new()
    {
        HasSideEffects = true,
        MinimumLevel = ToolResultRetentionLevel.Placeholder
    };

    public ToolResultProjection CreatePreview(ToolResult result, ToolResultProjectionContext context)
    {
        var text = result.Content.OfType<TextBlock>().FirstOrDefault()?.Text ?? string.Empty;
        var lines = text.Split('\n');
        var preview = lines.Length <= 100
            ? text
            : string.Join("\n", lines.Take(50)) +
              $"\n\n[... omitted {lines.Length - 100} lines ...]\n\n" +
              string.Join("\n", lines.TakeLast(50));
        if (context.Artifact != null)
            preview += $"\n\n[Full output saved as artifact {context.Artifact.Id}: {context.Artifact.Path}]";
        return new ToolResultProjection
        {
            Content = [new TextBlock { Text = preview }],
            Level = ToolResultRetentionLevel.Preview
        };
    }

    public ToolResultProjection CreatePlaceholder(ToolResultProjectionContext context) => new()
    {
        Content = [new TextBlock { Text = DefaultToolResultProjector.CreatePlaceholderText(context) }],
        Level = ToolResultRetentionLevel.Placeholder
    };

    /// <summary>
    /// Dangerous command rule engine (declarative).
    /// Admission principle: near-zero false-positive rate AND catastrophic miss cost.
    /// Policy-level rules with legitimate workflows belong to the deny_list instead.
    /// Known limitation: coarse token split does not parse quoted text or pipeline segments;
    /// nested "powershell -Command" is not expanded.
    /// </summary>
    private sealed record DangerousRule(
        string Name,
        Func<string, string[], bool> Match);

    /// <summary>
    /// Command-family rule. Default anchors on ANY token equal to a command name — chained
    /// commands ("cd x && rm -rf /") must not escape by hiding behind a harmless first token.
    /// Rules whose mid-command mentions are benign (help/introspection) opt into first-token
    /// anchoring via anyToken: false. Special semantics (fork bomb substring, dd device write,
    /// irm|iex combination) use raw Match delegates instead.
    /// </summary>
    private static DangerousRule CommandRule(
        string name, string[] commands, string[]? requiredFlags, Func<string, bool>? targetMatch,
        bool anyToken = true) => new(
        name,
        (_, t) => (anyToken ? t.Any(commands.Contains) : IsFirstToken(t, commands))
            && (requiredFlags is null || HasFlag(t, requiredFlags))
            && (targetMatch is null || t.Any(targetMatch)));

    private static readonly DangerousRule[] DangerousRules =
    [
        // ===== POSIX / cmd =====
        CommandRule("rm -rf / (root)", ["rm"], ["-rf", "-fr", "--recursive"], IsPosixRoot),
        new("chmod -R 777 / (root)", (_, t) =>
            t.Any(x => x == "chmod") && HasFlag(t, ["-r", "--recursive"]) &&
            t.Skip(1).Any(x => x == "777") && t.Skip(1).Any(IsPosixRoot)),
        // Prefix match catches the whole mkfs.* family (ext2/3/4, vfat, ntfs, btrfs, xfs, ...);
        // mke2fs is the canonical mkfs.ext2 alias.
        new("mkfs (disk)", (_, t) => t.Any(x => x.StartsWith("mkfs") || x is "mke2fs")),
        new("dd write to device", (_, t) => MatchesDdDeviceWrite(t)),
        new(":(){ :|:& };: (fork bomb)", (c, _) => c.Contains(":(){ :|:& };:")),
        CommandRule("format (disk)", ["format", "format.com"], null, IsDriveOrRootPath),
        // requiredFlags is OR (any of /s /q) on purpose: conservative direction — over-blocks
        // "del /s c:\" rather than missing it. Do NOT tighten to AND without re-validating.
        CommandRule("del/rd /s /q c:\\ (root)", ["del", "rd", "rmdir"], ["/s", "/q"], IsDriveRootPath),

        // ===== PowerShell =====
        new("Remove-Item root/home (catastrophic)", (_, t) =>
            !HasWhatIf(t) && MatchesRemoveItem(t, IsRootOrHomePath)),
        new("Remove-Item recursive self (cwd)", (_, t) =>
            !HasWhatIf(t) && MatchesRemoveItem(t, IsSelfReference) && HasFlag(t, ["-recurse", "-r"])),
        // Format-Volume / Clear-Disk stay FIRST-token anchored on purpose: mid-command mentions
        // are typically help/introspection (Get-Help Format-Volume), and their destructive forms
        // prompt for confirmation when not invoked directly.
        CommandRule("Format-Volume (disk)", ["format-volume"], null, null, anyToken: false),
        CommandRule("Clear-Disk (disk)", ["clear-disk"], null, null, anyToken: false),
        new("irm/iex remote execution", (_, t) => MatchesRemoteEval(t)),
    ];

    private static bool IsDangerousCommand(string command, out string? matchedRule)
    {
        var normalizedCommand = command.Trim().ToLowerInvariant();
        var tokens = Tokenize(normalizedCommand);

        var hit = DangerousRules.FirstOrDefault(rule => rule.Match(normalizedCommand, tokens));
        matchedRule = hit?.Name;
        return hit is not null;
    }

    private static string[] Tokenize(string command) =>
        command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    // ---------- token helpers ----------

    private static bool IsFirstToken(string[] tokens, string[] names) =>
        tokens.Length > 0 && names.Contains(tokens[0]);

    private static bool HasFlag(string[] tokens, string[] flags) =>
        tokens.Any(flags.Contains);

    /// <summary>-WhatIf / -wi present means dry-run; Remove-Item family rules are skipped.
    /// "-WhatIf:$false" explicitly disables WhatIf (real execution) and must NOT be exempt.
    /// Known limitation: a WhatIf token in ANY chained segment exempts the whole command.</summary>
    private static bool HasWhatIf(string[] tokens) =>
        tokens.Skip(1).Any(token =>
            token is "-whatif" or "-wi" ||
            (token.StartsWith("-whatif:", StringComparison.Ordinal) &&
             token is not ("-whatif:$false" or "-whatif:false" or "-whatif:0")));

    // ---------- special matchers ----------

    /// <summary>Remove-Item family: any alias anywhere in the command + any target satisfying
    /// the predicate; flags may appear in any order.</summary>
    private static bool MatchesRemoveItem(string[] tokens, Func<string, bool> targetPredicate) =>
        tokens.Any(t => t is "remove-item" or "ri" or "rm" or "del" or "erase") &&
        tokens.Any(targetPredicate);

    private static bool MatchesDdDeviceWrite(string[] tokens)
    {
        if (!tokens.Contains("dd"))
            return false;
        return tokens.Any(token =>
            (token.StartsWith("of=", StringComparison.Ordinal) || token.StartsWith("of:", StringComparison.Ordinal)) &&
            IsBlockDevice(token[3..].Trim('"', '\'')));
    }

    /// <summary>Download cmdlet (irm/iwr) or DownloadString/Data combined with eval (iex/Invoke-Expression).</summary>
    private static bool MatchesRemoteEval(string[] tokens)
    {
        var hasDownload = tokens.Any(token =>
            token is "irm" or "iwr" or "invoke-restmethod" or "invoke-webrequest") ||
            tokens.Any(token => token.Contains("downloadstring") || token.Contains("downloaddata"));
        var hasEval = tokens.Any(token => token is "iex" or "invoke-expression");
        return hasDownload && hasEval;
    }

    // ---------- path classification ----------

    /// <summary>Drive root, optionally wildcarded: c:\, c:\*, c:/, c:/*</summary>
    private static bool IsDriveRootPath(string token)
    {
        if (token.Length < 3 || !char.IsAsciiLetter(token[0]) || token[1] != ':')
            return false;
        return token[2..] is "\\" or "\\*" or "/" or "/*";
    }

    /// <summary>format target: drive root (wildcarded) or POSIX root family.</summary>
    private static bool IsDriveOrRootPath(string token) =>
        IsDriveRootPath(token) || IsBareDriveLetter(token) || IsPosixRoot(token);

    /// <summary>Bare drive letter (c:)</summary>
    private static bool IsBareDriveLetter(string token) =>
        token.Length == 2 && char.IsAsciiLetter(token[0]) && token[1] == ':';

    /// <summary>POSIX root family: /, /*, /*/ (root itself plus root-level globbing).</summary>
    private static bool IsPosixRoot(string token) => token is "/" or "/*" or "/*/";

    /// <summary>Remove-Item catastrophic targets: drive root, home (~/$HOME/$env:USERPROFILE),
    /// POSIX root — each with wildcard suffix variants.</summary>
    private static bool IsRootOrHomePath(string token) =>
        IsDriveRootPath(token) ||
        IsPosixRoot(token) ||
        token is "~" or "~/" or "~\\*" or "~/*" or "~\\"
            or "/root" or "/root/*" or "$home" or "$home\\" or "$env:userprofile";

    /// <summary>Remove-Item self-reference targets (current/parent directory, incl. separators).</summary>
    private static bool IsSelfReference(string token) => token is "." or ".." or "./" or ".\\" or "../" or "..\\";

    /// <summary>dd write target: /dev/ block device (exempt /dev/null) or Windows physical drive.</summary>
    private static bool IsBlockDevice(string path) =>
        (path.StartsWith("/dev/", StringComparison.Ordinal) && path is not "/dev/null") ||
        path.StartsWith(@"\\.\physicaldrive", StringComparison.Ordinal) ||
        path.StartsWith(@"\\.\harddisk", StringComparison.Ordinal);
}
