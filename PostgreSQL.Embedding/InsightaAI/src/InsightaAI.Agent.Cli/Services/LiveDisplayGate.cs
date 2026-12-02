namespace InsightaAI.Agent.Cli.Services;

/// <summary>
/// Static coordination point between the tool-progress Live region (EventRenderer) and
/// blocking terminal prompts (approval / ask_user, parent or subagent passthrough).
/// Two invariants live here:
/// 1. Spectre Live and SelectionPrompt must never own the terminal concurrently —
///    the delegate tool's progress Live keeps refreshing while an approval prompt
///    blocks inside the same tool execution, so the prompt pauses/resumes the Live.
/// 2. Blocking prompts must be mutually exclusive — delegate_batch fans out several
///    subagents whose approval requests arrive concurrently within one delegate tool
///    execution (the serial executor only orders whole tools, not nested interactions).
///    PauseAsync acquires the gate lock; ResumeAsync releases it, so concurrent prompts
///    queue instead of interleaving their ◆ lines and selection lists.
/// ChatApplication registers the renderer once per agent run; the gate is a no-op when
/// unregistered (tests, non-chat hosts).
/// </summary>
internal static class LiveDisplayGate
{
    private static Func<Task>? _pause;
    private static Func<Task>? _resume;
    private static readonly SemaphoreSlim Mutex = new(1, 1);

    /// <summary>
    /// True while a blocking prompt holds the gate. EventRenderer checks this before
    /// starting a new Live region: subagent progress events keep arriving while a
    /// passthrough approval blocks inside the delegate tool, and an unchecked restart
    /// would paint a duplicate frame over the prompt (residue on scrollback).
    /// Volatile: written under Mutex by prompts, read lock-free by the render loop.
    /// </summary>
    public static bool IsPaused
    {
        get => Volatile.Read(ref _isPaused) != 0;
        private set => Volatile.Write(ref _isPaused, value ? 1 : 0);
    }

    private static int _isPaused;

    public static void Register(Func<Task> pause, Func<Task> resume)
    {
        Volatile.Write(ref _pause, pause);
        Volatile.Write(ref _resume, resume);
    }

    public static void Reset()
    {
        Volatile.Write(ref _pause, null);
        Volatile.Write(ref _resume, null);
    }

    /// <summary>
    /// Acquires the prompt mutex and pauses the progress Live. Must be paired with
    /// exactly one <see cref="ResumeAsync"/> in a finally block.
    /// </summary>
    public static async Task PauseAsync()
    {
        await Mutex.WaitAsync();
        try
        {
            IsPaused = true;
            if (Volatile.Read(ref _pause) is { } pauseCb) await pauseCb();
        }
        catch
        {
            IsPaused = false;
            Mutex.Release();
            throw;
        }
    }

    /// <summary>
    /// Resumes the progress Live (if tools are still in flight) and releases the mutex.
    /// </summary>
    public static async Task ResumeAsync()
    {
        try
        {
            IsPaused = false;
            if (Volatile.Read(ref _resume) is { } resumeCb) await resumeCb();
        }
        finally
        {
            Mutex.Release();
        }
    }
}
