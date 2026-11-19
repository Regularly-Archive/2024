using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Tools;

namespace InsightaAI.Agent.Cli.Run;

/// <summary>
/// Tool-approval gate for IPC permission runs (emission side of the protocol).
/// Each pending decision is written to the run's JSONL stream as a
/// <c>permission.request</c> line; the host answers on stdin with
/// <c>permission.response</c>, fed back through <see cref="TryCompleteLine"/>.
/// </summary>
/// <remarks>
/// The hook suspends the tool call on a <see cref="TaskCompletionSource{TResult}"/>
/// until the host answers — the same suspension model as the CLI's interactive
/// <c>ToolPermissionHook</c>, which blocks on a terminal prompt instead.
/// Unanswered requests (host EOF, stdin break) default to
/// <see cref="ToolHookResult.Deny"/> via <see cref="CancelAll"/> so the agent can
/// never hang on a missing host.
/// </remarks>
public sealed class IpcPermissionHook : IToolHook
{
    private const int MaxArgumentPreviewLength = 2048;

    private readonly RunJsonlWriter _writer;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<ToolHookResult>> _pending = new(StringComparer.Ordinal);

    public IpcPermissionHook(RunJsonlWriter writer, TimeSpan timeout)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _timeout = timeout;
    }

    /// <inheritdoc />
    public Task<ToolHookResult> OnBeforeExecutionAsync(
        string toolName,
        string arguments,
        ToolExecutionContext context)
        => RequestAsync(toolName, arguments);

    /// <summary>
    /// Source-aware approval request (subagent-approval-policy-design.md §3.4). The parent
    /// agent's hook path passes no source; <c>StdioSubagentChannel</c> tags subagent frames
    /// with <c>subagent:&lt;definitionId&gt;</c> + invocationId. Pending decisions share the
    /// same id-keyed dictionary, so the existing stdin routing and <see cref="CancelAll"/>
    /// cover parent and subagent requests alike.
    /// </summary>
    public async Task<ToolHookResult> RequestAsync(
        string toolName,
        string arguments,
        string? source = null,
        string? invocationId = null)
    {
        // ask_user 本身就是向用户提问的通道（宿主已有独立的 ask.request 协议），
        // 再走工具审批是套娃；直接放行。注意：这是协议冗余豁免，不属于放行档
        // （AgentOwnToolNames）——ask_user 是宿主域交互工具，可用性随策略变化。
        if (string.Equals(toolName, AskUserTool.ToolName, StringComparison.Ordinal))
        {
            return ToolHookResult.Allow;
        }

        // 放行档（cli-runtime-foundation-design.md §2.1）：agent 自身状态 / 只读自省工具
        // 在任何通道/策略下直接执行，审批它们只烧一轮交互不保护任何东西。
        // SecurityPolicyHook 的 deny_list 底线仍在链上，不受此豁免影响。
        if (AgentOwnToolNames.All.Contains(toolName, StringComparer.Ordinal))
        {
            return ToolHookResult.Allow;
        }

        var id = Guid.NewGuid().ToString("N");
        var preview = arguments.Length <= MaxArgumentPreviewLength
            ? arguments
            : arguments[..MaxArgumentPreviewLength];

        var pending = new TaskCompletionSource<ToolHookResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pending[id] = pending;
        }

        await _writer.PermissionRequestAsync(id, toolName, preview, source, invocationId).ConfigureAwait(false);

        var completed = await Task.WhenAny(pending.Task, Task.Delay(_timeout)).ConfigureAwait(false);
        lock (_gate)
        {
            _pending.Remove(id);
        }

        // Host answered → its decision; timeout → fail closed.
        return completed == pending.Task ? pending.Task.Result : ToolHookResult.Deny;
    }

    /// <summary>
    /// Feeds one stdin line. Returns <see langword="true"/> when the line was a
    /// <c>permission.response</c> envelope (whether or not it matched a pending
    /// request); <see langword="false"/> for anything else, which the reader ignores.
    /// </summary>
    public bool TryCompleteLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        string? id;
        ToolHookResult result;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type) || !type.ValueEquals("permission.response"))
            {
                return false;
            }

            id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            var decision = root.TryGetProperty("decision", out var decisionElement)
                ? decisionElement.GetString()
                : null;
            if (id is null || decision is null)
            {
                return true; // Well-formed envelope, unusable payload: swallow it.
            }

            result = decision.Equals("allowAlways", StringComparison.OrdinalIgnoreCase)
                ? ToolHookResult.AllowAlways
                : decision.Equals("deny", StringComparison.OrdinalIgnoreCase)
                    ? ToolHookResult.Deny
                    : ToolHookResult.Allow;
        }
        catch (JsonException)
        {
            return false; // Not JSON: let the reader keep going.
        }

        TaskCompletionSource<ToolHookResult>? pending;
        lock (_gate)
        {
            _pending.Remove(id, out pending);
        }

        pending?.TrySetResult(result);
        return true;
    }

    /// <summary>Denies every pending request. Used on cancellation and host EOF.</summary>
    public void CancelAll()
    {
        TaskCompletionSource<ToolHookResult>[] pending;
        lock (_gate)
        {
            pending = _pending.Values.ToArray();
            _pending.Clear();
        }

        foreach (var source in pending)
        {
            source.TrySetResult(ToolHookResult.Deny);
        }
    }
}
