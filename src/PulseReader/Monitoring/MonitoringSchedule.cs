namespace PulseReader.Monitoring;

// The worker always has a watchdog. Only enabled probes, settlement and
// incomplete sentences can shorten that wait.
internal static class MonitoringSchedule
{
    internal static readonly TimeSpan RecoveryInterval = TimeSpan.FromMilliseconds(400);
    internal static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(2);

    internal static TimeSpan NextWait(DateTimeOffset now, DateTimeOffset watchdog,
        DateTimeOffset? editor = null, DateTimeOffset? idle = null, TimeSpan? settlement = null)
    {
        var wait = watchdog - now;
        if (editor is { } probe && probe - now < wait) wait = probe - now;
        if (idle is { } deadline && deadline - now < wait) wait = deadline - now;
        if (settlement is { } delay && delay < wait) wait = delay;
        // WaitHandle truncates fractional milliseconds. Round up to avoid
        // spinning just before a deadline.
        return wait <= TimeSpan.Zero ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Min(Math.Ceiling(wait.TotalMilliseconds), WatchdogInterval.TotalMilliseconds));
    }
}
