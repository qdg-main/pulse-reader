using PulseReader.Monitoring;

internal static class MonitoringWaitSchedulingChecks
{
    internal static void Run()
    {
        var now = DateTimeOffset.UtcNow;
        var watchdog = now.AddSeconds(2);
        var expiredProbe = now.AddSeconds(-10);
        Equal(MonitoringSchedule.NextWait(now, watchdog), TimeSpan.FromSeconds(2),
            "An expired disabled Codex editor probe forced a zero-timeout capture loop.");
        Equal(MonitoringSchedule.NextWait(now.AddSeconds(1), watchdog), TimeSpan.FromSeconds(1),
            "A disabled editor probe remained scheduled on the next iteration.");
        Equal(MonitoringSchedule.NextWait(now, watchdog, expiredProbe), TimeSpan.Zero,
            "A due foreground generic editor probe was delayed.");
        Equal(MonitoringSchedule.NextWait(now, watchdog, now.AddMilliseconds(125)), TimeSpan.FromMilliseconds(125),
            "Foreground generic editor polling lost its deadline.");
        Equal(MonitoringSchedule.NextWait(now, watchdog), TimeSpan.FromSeconds(2),
                "A background editor probe forced unnecessary capture work.");
        Equal(MonitoringSchedule.NextWait(now, now.AddSeconds(-1)), TimeSpan.Zero,
            "A due Codex watchdog was delayed.");
        Equal(MonitoringSchedule.NextWait(now, now + MonitoringSchedule.RecoveryInterval),
            TimeSpan.FromMilliseconds(400), "Missing providers must back off.");
        Equal(MonitoringSchedule.NextWait(now, watchdog, idle: now.AddMilliseconds(650), settlement: TimeSpan.FromMilliseconds(75)),
            TimeSpan.FromMilliseconds(75), "The earliest pending sentence or message must win.");
        Equal(MonitoringSchedule.NextWait(now, watchdog, settlement: TimeSpan.FromTicks(1)),
            TimeSpan.FromMilliseconds(1), "A fractional wait would cause a tight loop.");
        Console.WriteLine("PASS: disabled Codex editor probes do not spin the capture loop; watchdog and generic editor deadlines remain active.");
    }

    private static void Equal(TimeSpan actual, TimeSpan expected, string message)
    { if (actual != expected) throw new InvalidOperationException(message); }
}
