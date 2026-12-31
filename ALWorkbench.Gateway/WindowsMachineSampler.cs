using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ALWorkbench.Gateway.Core.Metrics;
using ALWorkbench.Gateway.Core.PowerShell;

namespace ALWorkbench.Gateway;

/// <summary>
/// Reads this computer for <see cref="MetricsCollector"/> (#1809): processor from
/// <c>GetSystemTimes</c>, memory from <c>GlobalMemoryStatusEx</c>, fixed drives from
/// <see cref="DriveInfo"/>, and each tier's server process found through its Windows service.
/// Processor use is the change since the previous call, so the first call only sets the
/// baseline and returns null.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsMachineSampler : IMachineSampler
{
    private readonly long _stopwatchFrequency = Stopwatch.Frequency;
    private (ulong Idle, ulong Kernel, ulong User)? _lastSystem;
    private long _lastAt;
    /// <summary>Each tier process's processor time at the last reading, by id and start time, so a restart or a reused id starts afresh.</summary>
    private readonly Dictionary<(int Pid, DateTime Started), TimeSpan> _lastProcessTime = [];

    public MachineSample? Sample(IReadOnlyList<string> instances)
    {
        var now = Stopwatch.GetTimestamp();
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) throw new Win32Exception();
        var system = (Idle: idle.Value, Kernel: kernel.Value, User: user.Value);

        var memory = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref memory)) throw new Win32Exception();

        var drives = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => new DriveSample(d.Name, d.AvailableFreeSpace, d.TotalSize))
            .ToList();

        var previous = _lastSystem;
        var elapsedSeconds = (double)(now - _lastAt) / _stopwatchFrequency;
        _lastSystem = system;
        _lastAt = now;

        // Kernel time includes idle time, so busy is (kernel + user) - idle.
        double cpu = 0;
        if (previous is { } p)
        {
            var total = (system.Kernel - p.Kernel) + (system.User - p.User);
            var idleDelta = system.Idle - p.Idle;
            cpu = total == 0 ? 0 : 100.0 * (total - Math.Min(idleDelta, total)) / total;
        }

        var tiers = new List<TierSample>();
        var seen = new HashSet<(int, DateTime)>();
        foreach (var instance in instances)
        {
            if (ProcessId(ServiceTierInstall.ServiceName(instance)) is not { } pid) continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                var key = (pid, process.StartTime);
                var cpuTime = process.TotalProcessorTime;
                var memoryBytes = process.WorkingSet64;
                seen.Add(key);
                var had = _lastProcessTime.TryGetValue(key, out var before);
                _lastProcessTime[key] = cpuTime;
                // A process seen for the first time has nothing to measure against yet; it is
                // left out of this one reading rather than shown as idle.
                if (!had || previous is null || elapsedSeconds <= 0) continue;
                var tierCpu = 100.0 * (cpuTime - before).TotalSeconds / (elapsedSeconds * Environment.ProcessorCount);
                tiers.Add(new TierSample(instance, tierCpu, memoryBytes));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // The process ended between reading the service and opening it: stopped.
            }
        }
        foreach (var gone in _lastProcessTime.Keys.Where(k => !seen.Contains(k)).ToList()) _lastProcessTime.Remove(gone);

        if (previous is null) return null;
        var used = (long)(memory.TotalPhys - memory.AvailPhys);
        return new MachineSample(cpu, used, (long)memory.TotalPhys, drives, tiers);
    }

    /// <summary>The process id of a running Windows service, or null when it is stopped or not there.</summary>
    private static int? ProcessId(string serviceName)
    {
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var service = OpenService(manager, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero) return null;
            try
            {
                var size = Marshal.SizeOf<ServiceStatusProcess>();
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!QueryServiceStatusEx(service, ScStatusProcessInfo, buffer, size, out _)) return null;
                    var status = Marshal.PtrToStructure<ServiceStatusProcess>(buffer);
                    return status.CurrentState == ServiceRunning && status.ProcessId != 0 ? (int)status.ProcessId : null;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;
    private const uint ServiceRunning = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr manager, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, IntPtr buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
