namespace InsightaAI.Agent.Cli.Services.Inbox;

/// <summary>Why an envelope is listed by <see cref="InboxQueueEntry"/>.</summary>
public enum InboxEntryState
{
    /// <summary>Waiting for the next eligible consumer.</summary>
    Queued,

    /// <summary>The receipt failed validation and the envelope is held for manual recovery.</summary>
    HeldForRecovery,

    /// <summary>The receipt file could not be read right now (locked, permissions); not a data problem.</summary>
    ReceiptUnreadable,
}

/// <summary>
/// Best-effort snapshot entry of an envelope still queued for a session.
/// Listed by id and type only; envelope content is never expanded.
/// <see cref="State"/> distinguishes a genuinely corrupted receipt
/// (<see cref="InboxEntryState.HeldForRecovery"/>) from a transient read
/// failure (<see cref="InboxEntryState.ReceiptUnreadable"/>);
/// <see cref="ReceiptPath"/> points at the receipt file when it is relevant.
/// </summary>
public readonly record struct InboxQueueEntry(string Id, string Type, InboxEntryState State, string? ReceiptPath);
