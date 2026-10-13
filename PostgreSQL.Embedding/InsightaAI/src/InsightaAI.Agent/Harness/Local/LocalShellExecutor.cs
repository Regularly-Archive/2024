using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using InsightaAI.Agent.Abstractions;

namespace InsightaAI.Agent.Harness.Local;

/// <summary>
/// Shell 命令执行记录
/// </summary>
public sealed record ShellCommandLog
{
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public required string Command { get; init; }
    public string? WorkingDirectory { get; init; }
    public int ExitCode { get; init; }
    public TimeSpan Duration { get; init; }
    public bool TimedOut { get; init; }
    public bool Success => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// 本地 Shell 命令执行器
/// 支持 Windows (PowerShell) 和 Linux (Bash)
/// </summary>
public class LocalShellExecutor : IStreamingShellExecutor
{
    /// <summary>
    /// 默认执行超时。CLI 场景有人盯可以手动中止，桌面端（Percho）无人值守，
    /// 挂死的命令必须有兜底，否则整个会话卡死在工具执行上。
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    private readonly bool _isWindows;
    private readonly TimeSpan _timeout;

    /// <summary>
    /// 命令执行日志事件（用于审计）
    /// </summary>
    public static event Action<ShellCommandLog>? OnCommandExecuted;

    public LocalShellExecutor(TimeSpan? timeout = null)
    {
        _isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<ShellResult> ExecuteAsync(
        string command,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteStreamingAsync(
            command,
            workingDirectory,
            static (_, _, _) => ValueTask.CompletedTask,
            cancellationToken);
    }

    public async Task<ShellResult> ExecuteStreamingAsync(
        string command,
        string? workingDirectory,
        Func<ToolOutputStream, string, CancellationToken, ValueTask> onOutput,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onOutput);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var (fileName, arguments) = GetShellCommand(command);

            // 使用 UTF-8 编码
            var encoding = Encoding.UTF8;

            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (!string.IsNullOrEmpty(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            using var process = new Process { StartInfo = startInfo };

            var stdoutBuilder = new StringBuilder();
            var stderrBuilder = new StringBuilder();
            process.Start();
            // 子进程不得继承宿主 stdin：宿主 stdin 可能是控制通道（如 IPC 权限应答管道），
            // 长期开启且平时无数据。命令及其子进程若读取 stdin 会永久阻塞（假死）。
            // 关闭写入端，子进程立即读到 EOF，与宿主 stdio 彻底隔离。
            process.StandardInput.Close();
            var stdoutTask = ReadOutputAsync(process.StandardOutput, ToolOutputStream.Stdout, stdoutBuilder, onOutput, cancellationToken);
            var stderrTask = ReadOutputAsync(process.StandardError, ToolOutputStream.Stderr, stderrBuilder, onOutput, cancellationToken);

            // 超时与取消共用一个 Kill 注册：外部取消传播到 linked token 时杀进程，
            // CancelAfter 到期时同样杀进程。两者通过外部 token 是否已取消来区分。
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeout);
            using var killReg = timeoutCts.Token.Register(() =>
            {
                try { process.Kill(true); } catch { }
            });

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 超时（外部 token 未取消）：进程树已被 Kill，读取任务在管道关闭后读到
                // EOF 自然结束，已产生的输出保留在 builder 中不丢失。排空等待设上限，
                // 防御病态情况下挂死整个工具调用。
                timedOut = true;
                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch { /* 排空失败则放弃剩余输出 */ }
            }

            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask);

            stopwatch.Stop();

            var result = new ShellResult
            {
                ExitCode = timedOut ? -1 : process.ExitCode,
                Stdout = stdoutBuilder.ToString().TrimEnd(),
                Stderr = stderrBuilder.ToString().TrimEnd(),
                Duration = stopwatch.Elapsed,
                TimedOut = timedOut
            };

            // 记录命令执行日志（审计）
            try
            {
                OnCommandExecuted?.Invoke(new ShellCommandLog
                {
                    Command = command,
                    WorkingDirectory = workingDirectory,
                    ExitCode = result.ExitCode,
                    Duration = result.Duration,
                    TimedOut = result.TimedOut
                });
            }
            catch { /* 日志记录失败不影响主流程 */ }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new ShellResult
            {
                ExitCode = -1,
                Stderr = $"执行命令时出错: {ex.Message}",
                Duration = stopwatch.Elapsed
            };
        }
    }

    private static async Task ReadOutputAsync(
        StreamReader reader,
        ToolOutputStream stream,
        StringBuilder builder,
        Func<ToolOutputStream, string, CancellationToken, ValueTask> onOutput,
        CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            builder.AppendLine(line);
            await onOutput(stream, line, cancellationToken);
        }
    }

    private (string fileName, string arguments) GetShellCommand(string command)
    {
        if (_isWindows)
        {
            // 使用 PowerShell 执行，强制设置 UTF-8 编码
            var encodedCommand = $"[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; {command}";
            return ("powershell.exe", $"-NoProfile -NonInteractive -Command \"{EscapePowerShellArg(encodedCommand)}\"");
        }
        else
        {
            // 使用 Bash 执行
            return ("/bin/bash", $"-c \"{EscapeBashArg(command)}\"");
        }
    }

    private static string EscapePowerShellArg(string arg)
    {
        return arg.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    private static string EscapeBashArg(string arg)
    {
        return arg.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
