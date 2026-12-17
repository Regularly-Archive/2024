namespace InsightaAI.Agent.Cli.Services.Inbox;

/// <summary>
/// Coordination port for the local inbox bus: publishing envelopes to local
/// endpoints, receiving queued handoffs into a session, and the per-session
/// write lock shared by chat and run instances.
/// The file-backed implementation is <see cref="HandoffInbox"/>; future
/// transports (e.g. remote endpoints) should implement this port or compose
/// above it instead of extending the concrete class.
/// </summary>
public interface ILocalInbox
{
    /// <summary>
    /// Acquire the per-session inbox write lock. Held for the whole lifetime of
    /// a chat/run instance so that a second instance of the same session fails
    /// fast instead of racing the history append.
    /// </summary>
    IInboxSessionLock AcquireSession(string sessionId);

    /// <summary>
    /// Publish a validated envelope to its target endpoint. Envelope id is the
    /// idempotency key: republishing an id that already reached any terminal
    /// state returns the existing id without a second delivery.
    /// </summary>
    Task<string> SendAsync(InboxEnvelope envelope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deliver queued envelopes into the session history and acknowledge them.
    /// With <paramref name="reconcileOnly"/> the run only replays acknowledgments
    /// for intents already present in the history; no new envelope is injected.
    /// Returns the number of envelopes delivered (0 for reconcile-only passes).
    /// </summary>
    Task<int> ReceiveAsync(string sessionId, CancellationToken cancellationToken, bool reconcileOnly = false);

    /// <summary>
    /// Reconcile or fail every queued envelope for a session that is about to
    /// be deleted, so no delivery intent outlives its target.
    /// </summary>
    Task DeleteSessionAsync(string sessionId);

    /// <summary>
    /// Best-effort snapshot of the envelopes still queued for a session.
    /// Entries are listed without expanding envelope content.
    /// </summary>
    Task<IReadOnlyList<InboxQueueEntry>> ListPendingAsync(string sessionId);

    /// <summary>
    /// Publish a subagent completion notification to the parent session.
    /// Best effort at the caller level: implementation failures throw and the
    /// delegation handler surfaces them as an explanatory note on the delegate
    /// result instead of failing the delegation itself. Returns the envelope id.
    /// </summary>
    Task<string?> NotifyParentAsync(string parentId, string childId, string invocationId,
        string adapterKey, string status, CancellationToken cancellationToken = default);
}
