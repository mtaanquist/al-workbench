namespace ALWorkbench.Gateway;

/// <summary>
/// The computer's time zone as Windows has it now. .NET caches <see cref="TimeZoneInfo.Local"/>
/// for the life of the process, so a time zone changed while the service runs would only
/// count after a restart; clearing the cache first reads the current one (#1846).
/// </summary>
internal static class LocalTimeZone
{
    public static TimeZoneInfo Read()
    {
        TimeZoneInfo.ClearCachedData();
        return TimeZoneInfo.Local;
    }
}
