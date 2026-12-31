namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>
/// Decides when a change waiting for Personal Cloud should be sent without waiting for the
/// five-minute timer. It waits for a short pause in the edits, and a change that an earlier sync
/// could not send does not start another one.
/// </summary>
public sealed class SyncAfterEditTrigger
{
    public static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MinimumGap = TimeSpan.FromMinutes(1);

    private long _alreadyTried;
    private long _seen;
    private DateTimeOffset _seenAt;
    private DateTimeOffset _lastSyncAt = DateTimeOffset.MinValue;

    public bool ShouldSync(long newestPending, DateTimeOffset now)
    {
        if (newestPending <= _alreadyTried) return false;
        if (newestPending != _seen)
        {
            _seen = newestPending;
            _seenAt = now;
            return false;
        }

        return now - _seenAt >= QuietTime && now - _lastSyncAt >= MinimumGap;
    }

    public void SyncStarting(long newestPending, DateTimeOffset now)
    {
        _alreadyTried = Math.Max(_alreadyTried, newestPending);
        _lastSyncAt = now;
    }
}
