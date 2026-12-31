namespace ALWorkbench.Gateway;

/// <summary>
/// The computer's time zone as Windows has it now. .NET caches <see cref="TimeZoneInfo.Local"/>
/// for the life of the process, so a time zone changed while the service runs would only
/// count after a restart; clearing the cache first reads the current one (#1846).
/// <para>
/// The policy is read on every check and heartbeat, and clearing the cache throws away every
/// time zone .NET has loaded, not just the local one. So it is cleared at most once a
/// minute: a change to the computer's time zone counts within a minute, which is soon enough
/// for change hours measured in hours.
/// </para>
/// </summary>
internal static class LocalTimeZone
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(1);
    private static readonly Lock Gate = new();
    private static long _lastClearedMs = long.MinValue;

    public static TimeZoneInfo Read()
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (_lastClearedMs == long.MinValue || now - _lastClearedMs >= (long)RefreshEvery.TotalMilliseconds)
            {
                TimeZoneInfo.ClearCachedData();
                _lastClearedMs = now;
            }
        }
        return TimeZoneInfo.Local;
    }
}
