using System.Diagnostics;
using System.Text;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;
using InsightaAI.Agent.Cli.Services.Sessions;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Cli.Services.Subagents;

/// <summary>
/// CLI host adapter that drives pi as an external child process in JSON event-stream mode
/// (<c>pi --mode json</c>). pi owns its tools and approvals; this adapter only observes the
/// event stream, surfaces tool activity as parent-facing progress, and returns the final
/// assistant text as the invocation output. Each run persists pi's own session JSONL into an
/// invocation-scoped directory under the parent Insighta session; the delegation result carries
/// the file path so the full run stays re-readable after the ephemeral process exits.
/// Known data surface (accepted by decision, 2026-11-09): pi's session JSONL bypasses the
/// ToolResultProcessor redaction pipeline �� file contents pi read are stored verbatim at rest.
/// </summary>
public sealed class CliPiSubagentAdapter : ISubagentAdapter
{
    private readonly PiProcessOptions _options;
    private readonly ISessionManager? _sessionManager;
    private readonly ILogger<CliPiSubagentAdapter>? _logger;

    public CliPiSubagentAdapter(PiProcessOptions? options = null, ISessionManager? sessionManager = null, ILogger<CliPiSubagentAdapter>? logger = null)
    {
        _options = options ?? new PiProcessOptions();
        // pi adapter 只做路径派生：经门面拿目录 provider（无文件系统布局的存储返回 null，走全局兜底根）
        _sessionManager = sessionManager;
        _logger = logger;
    }

    public bool CanInvoke(SubagentDefinition definition) => definition is PiSubagentDefinition;

    public async Task<SubagentInvocationResult> InvokeAsync(
        SubagentInvocationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Definition is not PiSubagentDefinition definition)
            throw new InvalidOperationException("The CLI pi adapter requires a pi subagent definition.");
        if (string.IsNullOrWhiteSpace(request.Context.InvocationId))
            throw new InvalidOperationException("CLI subagent invocations require a host-generated invocation ID.");

        SubagentInvocationResult result;
        try
        {
            var (nodeExecutable, cliScript) = PiProcessResolver.Resolve(_options);
            result = await RunPiAsync(nodeExecutable, cliScript, definition, request, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Configuration/launch problems (missing node, missing pi package, OS command-line
            // limits) surface as a delegation error the calling agent can read, not as an
            // orchestrator crash.
            return new SubagentInvocationResult
            {
                InvocationId = request.Context.InvocationId,
                Status = SubagentInvocationStatus.Failed,
                Error = exception.Message
            };
        }

        return result;
    }

    private async Task<SubagentInvocationResult> RunPiAsync(
        string nodeExecutable,
        string cliScript,
        PiSubagentDefinition definition,
        SubagentInvocationRequest request,
        CancellationToken cancellationToken)
    {
        // Null-state from the guard in InvokeAsync does not flow across method boundaries.
        var invocationId = request.Context.InvocationId!;
        var sessionDirectory = _options.SessionDirectory
            ?? ResolveSessionDirectory(invocationId, request.Context.ParentSessionId);
        var startInfo = CreateStartInfo(nodeExecutable, cliScript, definition, request.Input, sessionDirectory);

        // Windows CreateProcess has a hard 32,767-character command-line limit. Delegated tasks
        // routinely carry assembled context, so fail here with an actionable message instead of
        // a Win32Exception from inside Process.Start. The long-term fix is RPC mode with stdin
        // input; this guard only keeps the failure mode readable.
        if (OperatingSystem.IsWindows())
        {
            var estimatedLength = startInfo.ArgumentList.Sum(static argument => argument.Length + 3);
            if (estimatedLength > 32_000)
            {
                return new SubagentInvocationResult
                {
                    InvocationId = invocationId,
                    Status = SubagentInvocationStatus.Failed,
                    Error = $"[too-long] Delegated task exceeds the Windows command-line limit " +
                            $"(~{estimatedLength} chars). Shorten the task or run pi in RPC mode."
                };
            }
        }

        // Created only after the pre-checks, so rejected invocations leave no empty directories.
        Directory.CreateDirectory(sessionDirectory);
        // Deliberately no arg content in logs: trailing args carry the task prompt (and
        // --append-system-prompt can carry long instructions), so only shape is logged.
        _logger?.LogInformation(
            "[pi-adapter] invocation {InvocationId} spawning pi: sessionDir={SessionDir} cmd={FileName} argCount={ArgCount}",
            invocationId, sessionDirectory, startInfo.FileName, startInfo.ArgumentList.Count);

        using var process = new Process { StartInfo = startInfo };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.Timeout);

        var usageAccumulator = new UsageAccumulator();
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Win32Exception: node executable missing / cannot launch; InvalidOperationException:
            // StartInfo misconfigured. Anything else is a real bug and should surface raw.
            _logger?.LogError(ex, "[pi-adapter] invocation {InvocationId} process.Start() failed", invocationId);
            throw;
        }
        _logger?.LogInformation(
            "[pi-adapter] invocation {InvocationId} pi started pid={Pid}",
            invocationId, process.Id);
        // Close stdin immediately: prompt is fully on argv, pi should see EOF, not a
        // dangling pipe inherited from a desktop parent.
        process.StandardInput.Close();

        var stderrTail = new StringBuilder();
        var stderrTask = DrainStderrAsync(process.StandardError, stderrTail, timeoutCts.Token);
        var lastAssistantText = new StringBuilder();
        try
        {
            await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
            {
                Kind = SubagentProgressKind.Started,
                Message = $"{definition.Name} started.",
                Status = SubagentRunStatus.Running
            }, cancellationToken);

            var aborted = await ReadEventStreamAsync(process, request, definition, lastAssistantText, usageAccumulator, invocationId, timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            if (aborted)
            {
                // pi can settle with exit code 0 after an abort; reporting that as Completed
                // would silently present an unfinished run as a finished deliverable. Usage is
                // still reported: aborted runs burned real tokens.
                return new SubagentInvocationResult
                {
                    InvocationId = invocationId,
                    Status = SubagentInvocationStatus.Failed,
                    Error = "pi aborted the run before completing the task.",
                    Usage = usageAccumulator.ToTokenUsage()
                };
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Linked-token expiry: the invocation exceeded its wall-clock budget.
            _logger?.LogWarning("[pi-adapter] invocation {InvocationId} timed out after {Timeout}s, killing process tree", invocationId, _options.Timeout.TotalSeconds);
            await KillAsync(process);
            return await FinishFailedAsync(process, stderrTail, stderrTask,
                $"[timeout] pi did not finish within {_options.Timeout.TotalSeconds:F0}s. " +
                "The process tree was terminated.", invocationId, usageAccumulator.ToTokenUsage());
        }
        finally
        {
            if (!process.HasExited)
                await KillAsync(process);
        }

        await stderrTask;

        var sessionFile = FindSessionFile(sessionDirectory);
        var succeeded = process.ExitCode == 0;

        // 终态快照（pi 会话文件在进程退出后才确定，此处回填）
        await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
        {
            Kind = SubagentProgressKind.Status,
            Message = $"{definition.Name} {(succeeded ? "done" : "failed")}.",
            SessionFile = sessionFile,
            ChildSessionId = ExtractSessionId(sessionFile),
            Status = succeeded ? SubagentRunStatus.Done : SubagentRunStatus.Failed
        }, cancellationToken);

        return succeeded
            ? new SubagentInvocationResult
            {
                InvocationId = invocationId,
                Status = SubagentInvocationStatus.Completed,
                Output = lastAssistantText.ToString(),
                SessionId = ExtractSessionId(sessionFile),
                SessionReference = sessionFile,
                Usage = usageAccumulator.ToTokenUsage()
            }
            : await FinishFailedAsync(process, stderrTail, stderrTask,
                $"pi exited with code {process.ExitCode}.", invocationId, usageAccumulator.ToTokenUsage());
    }

    /// <summary>
    /// Delegation session files live under the parent Insighta session (falling back to a global
    /// pi-sessions root when no parent session is known or the storage exposes no file-system
    /// layout), one directory per invocation. The parent directory comes from the storage, so the
    /// sessions-root layout stays a private detail of <c>JsonlMessageStorage</c>.
    /// </summary>
    private string ResolveSessionDirectory(string invocationId, string? parentSessionId)
    {
        // Context values flow into file paths. The built-in hosts generate them from GUIDs, but
        // SubagentInvocationContext is a host-neutral contract �� future hosts must not be able
        // to escape the sessions root with crafted values.
        if (!IsSafePathSegment(invocationId))
            throw new InvalidOperationException(
                $"Subagent invocation id '{invocationId}' is not a safe path segment.");

        var parentDirectory = string.IsNullOrWhiteSpace(parentSessionId)
            ? null
            : IsSafePathSegment(parentSessionId)
                ? _sessionManager?.GetSessionDirectory(parentSessionId)
                : throw new InvalidOperationException(
                    $"Parent session id '{parentSessionId}' is not a safe path segment.");

        var root = parentDirectory is not null
            ? Path.Combine(parentDirectory, "pi-sessions")
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".insighta", "pi-sessions");

        return Path.Combine(root, invocationId);
    }

    private static bool IsSafePathSegment(string value) => SessionPathGuard.IsSafeSegment(value);

    /// <summary>pi writes one <c>{timestamp}_{sessionId}.jsonl</c> per run; return it if present.</summary>
    private static string? FindSessionFile(string sessionDirectory)
    {
        if (!Directory.Exists(sessionDirectory))
            return null;

        return Directory.EnumerateFiles(sessionDirectory, "*.jsonl")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    /// <summary>
    /// Pi names session files <c>{timestamp}_{sessionId}.jsonl</c>; the id is the trailing segment
    /// after the last underscore. Unlike <c>SessionReference</c> (the openable file path) this stays
    /// a bare identifier. The candidate is accepted only when it parses as a GUID �� anything else
    /// (missing segment, trailing underscore, deviating convention) falls back to the whole stem.
    /// </summary>
    private static string? ExtractSessionId(string? sessionFile)
    {
        if (sessionFile is null)
            return null;

        var stem = Path.GetFileNameWithoutExtension(sessionFile);
        var separatorIndex = stem.LastIndexOf('_');
        var candidate = separatorIndex < 0 ? stem : stem[(separatorIndex + 1)..];
        return Guid.TryParse(candidate, out _) ? candidate : stem;
    }

    // Internal for tests: the stdin redirect contract (RedirectStandardInput=true, closed
    // immediately after spawn) is the desktop-hang root-cause fix and must not regress.
    internal static ProcessStartInfo CreateStartInfo(
        string nodeExecutable, string cliScript, PiSubagentDefinition definition, string prompt, string sessionDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = nodeExecutable,
            // WorkingDirectory is deliberately inherited from the host process: pi works in the
            // same workspace the parent agent runs in. Making it configurable is a
            // PiSubagentDefinition decision for a later iteration.
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // pi runs one-shot with the prompt on argv; it must never inherit the host's
            // stdin — an Electron/desktop parent's stdin may be unreadable or held open,
            // and pi blocking on it would hang silently with no stdout.
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.ArgumentList.Add(cliScript);
        startInfo.ArgumentList.Add("--mode");
        startInfo.ArgumentList.Add("json");
        // Persist the pi session JSONL into an invocation-scoped directory: the delegation result
        // carries the file path, so the run stays re-readable after the process exits (instead of
        // pi's default global per-cwd session layout or a throwaway --no-session run).
        startInfo.ArgumentList.Add("--session-dir");
        startInfo.ArgumentList.Add(sessionDirectory);
        if (!string.IsNullOrWhiteSpace(definition.Model))
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(definition.Model);
        }
        if (!string.IsNullOrWhiteSpace(definition.ThinkingLevel))
        {
            startInfo.ArgumentList.Add("--thinking");
            startInfo.ArgumentList.Add(definition.ThinkingLevel);
        }
        if (!string.IsNullOrWhiteSpace(definition.Instructions))
        {
            startInfo.ArgumentList.Add("--append-system-prompt");
            startInfo.ArgumentList.Add(definition.Instructions);
        }
        startInfo.ArgumentList.Add(definition.ApproveProjectTrust ? "--approve" : "--no-approve");
        // End option parsing before the prompt: tasks starting with "-" would otherwise parse as
        // flags, and "@"-prefixed tasks would be treated as file attachments by pi.
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(prompt);
        return startInfo;
    }

    /// <summary>
    /// Consumes pi's JSONL event stream line by line; malformed lines are skipped. Returns
    /// whether pi settled because the run was aborted (as opposed to completing it).
    /// </summary>
    private async Task<bool> ReadEventStreamAsync(
        Process process,
        SubagentInvocationRequest request,
        PiSubagentDefinition definition,
        StringBuilder lastAssistantText,
        UsageAccumulator usageAccumulator,
        string invocationId,
        CancellationToken cancellationToken)
    {
        var aborted = false;
        var eventCount = 0;
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                _logger?.LogInformation(
                    "[pi-adapter] invocation {InvocationId} stdout EOF after {EventCount} events, exited={Exited}",
                    invocationId, eventCount, process.HasExited);
                return aborted;
            }

            var evt = PiJsonEventReader.TryParse(line);
            if (evt is null)
            {
                _logger?.LogDebug("[pi-adapter] invocation {InvocationId} unparseable stdout line: {Line}", invocationId, line[..Math.Min(160, line.Length)]);
                continue;
            }
            eventCount++;
            if (eventCount <= 3 || evt.Type is "agent_settled" or "message_end")
                _logger?.LogInformation(
                    "[pi-adapter] invocation {InvocationId} event #{Count}: {EventType} role={Role}",
                    invocationId, eventCount, evt.Type, evt.MessageRole);
            else
                _logger?.LogDebug("[pi-adapter] invocation {InvocationId} event #{Count}: {EventType}", invocationId, eventCount, evt.Type);

            switch (evt.Type)
            {
                case "message_end" when evt.MessageRole == "assistant":
                    lastAssistantText.Clear();
                    lastAssistantText.Append(evt.Text);
                    if (evt.Usage is { } captured)
                    {
                        usageAccumulator.Add(captured);
                    }
                    break;

                case "agent_settled":
                    aborted = evt.AgentSettledAborted == true;
                    break;

                case "tool_execution_start":
                    await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
                    {
                        Kind = SubagentProgressKind.Status,
                        Message = $"{definition.Name} is using {evt.ToolName}.",
                        ToolName = evt.ToolName
                    }, cancellationToken);
                    break;

                case "tool_execution_end" when evt.ToolIsError == true:
                    await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
                    {
                        Kind = SubagentProgressKind.Status,
                        Message = $"{definition.Name}'s tool {evt.ToolName} ended with an error.",
                        ToolName = evt.ToolName
                    }, cancellationToken);
                    break;
            }
        }
    }

    /// <summary>
    /// Accumulates usage across assistant rounds so failed/aborted/timed-out runs still report
    /// the tokens they actually burned before dying �� failed delegations are exactly the runs
    /// cost accounting must not lose. <see cref="HasUsage"/> preserves the null-vs-zero contract:
    /// never-reported stays null, a genuinely zero-usage run reads as zero.
    /// </summary>
    private sealed class UsageAccumulator
    {
        private long _input;
        private long _output;
        private long _cacheHit;

        public bool HasUsage { get; private set; }

        public void Add(TokenUsage usage)
        {
            HasUsage = true;
            _input += usage.InputTokens;
            _output += usage.OutputTokens;
            _cacheHit += usage.CacheHitTokens;
        }

        public TokenUsage? ToTokenUsage() =>
            HasUsage
                ? new TokenUsage
                {
                    // Saturates at int.MaxValue instead of wrapping to a negative
                    // value that would corrupt cost accounting. checked is defensive
                    // only �� after Clamp the conversion input is always in range.
                    InputTokens = checked((int)Math.Clamp(_input, 0, int.MaxValue)),
                    OutputTokens = checked((int)Math.Clamp(_output, 0, int.MaxValue)),
                    CacheHitTokens = checked((int)Math.Clamp(_cacheHit, 0, int.MaxValue))
                }
                : null;
    }

    private static async Task DrainStderrAsync(
        StreamReader stderr,
        StringBuilder tail,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var line = await stderr.ReadLineAsync(cancellationToken);
                if (line is null)
                    return;
                tail.AppendLine(line);
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout/cancellation path: a detached grandchild may still hold the stderr pipe
            // open, so EOF may never arrive. Proceed with whatever tail was collected.
        }
    }

    private static async Task<SubagentInvocationResult> FinishFailedAsync(
        Process process,
        StringBuilder stderrTail,
        Task stderrTask,
        string reason,
        string invocationId,
        TokenUsage? usage)
    {
        await stderrTask;
        var stderr = stderrTail.ToString().Trim();
        var detail = stderr.Length > 2000 ? stderr[^2000..] : stderr;
        return new SubagentInvocationResult
        {
            InvocationId = invocationId,
            Status = SubagentInvocationStatus.Failed,
            Error = detail.Length > 0 ? $"{reason} {detail}" : reason,
            Usage = usage
        };
    }

    private static async Task KillAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            using var graceCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(graceCts.Token);
        }
        catch (InvalidOperationException)
        {
            // The process already exited between the check and the kill.
        }
        catch (OperationCanceledException)
        {
            // The grace period expired while the tree was still dying (e.g. an unkillable
            // descendant). Nothing further can be done here; the caller's failure result must
            // survive, so this never propagates.
        }
    }

    private static async ValueTask ReportProgressAsync(
        ISubagentProgressReporter? progress,
        SubagentProgressUpdate update,
        CancellationToken cancellationToken)
    {
        if (progress is not null)
            await progress.ReportAsync(update, cancellationToken);
    }
}
