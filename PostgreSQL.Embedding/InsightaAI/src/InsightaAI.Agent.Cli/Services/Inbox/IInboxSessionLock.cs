namespace InsightaAI.Agent.Cli.Services.Inbox;

/// <summary>
/// A held per-session inbox lock. Dispose releases it; the OS reclaims the
/// underlying byte-range lock when the holder dies, so no cleanup pass is
/// ever needed for crashed holders.
/// </summary>
public interface IInboxSessionLock : IDisposable
{
}
