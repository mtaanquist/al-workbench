using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core.Policy;
using Microsoft.Extensions.Logging;

namespace ALWorkbench.Gateway.Core.Metrics;

/// <summary>One reading of this computer, as <see cref="IMachineSampler"/> takes it.</summary>
/// <param name="Cpu">The whole computer's processor use since the previous reading, 0 to 100.</param>
/// <param name="MemoryUsed">Physical memory in use, in bytes.</param>
/// <param name="MemoryTotal">Physical memory, in bytes.</param>
/// <param name="Drives">Each fixed drive that was ready.</param>
/// <param name="Tiers">Each asked-for tier whose server process was running; a stopped tier is left out.</param>
public sealed record MachineSample(
    double Cpu,
    long MemoryUsed,
    long MemoryTotal,
    IReadOnlyList<DriveSample> Drives,
    IReadOnlyList<TierSample> Tiers);

/// <summary>One fixed drive in a <see cref="MachineSample"/>.</summary>
public sealed record DriveSample(string Name, long Free, long Total);

/// <summary>One running tier's server process in a <see cref="MachineSample"/>.</summary>
/// <param name="Instance">The tier's instance name.</param>
/// <param name="Cpu">Its share of the whole computer's processor since the previous reading, 0 to 100.</param>
/// <param name="Memory">Its working set, in bytes.</param>
public sealed record TierSample(string Instance, double Cpu, long Memory);

/// <summary>
/// Reads this computer. Windows-only in the host; a seam so the collector's sums can be
/// tested on Linux.
/// </summary>
public interface IMachineSampler
{
    /// <summary>
    /// Takes one reading, with the server process of each of <paramref name="instances"/>.
    /// Returns null when there is nothing to compare processor time against yet (the first
    /// call). Processor use is measured between calls, so the caller calls it on a steady beat.
    /// </summary>
    MachineSample? Sample(IReadOnlyList<string> instances);
}

/// <summary>
/// Samples the computer every <see cref="GatewayMachineMetrics.SampleInterval"/> and keeps
/// the running average and peak until the next heartbeat takes them (#1809). Only the tiers
/// on this computer that <c>gateway.toml</c> names are sampled, and nothing is sampled while
/// <c>report_metrics = false</c>. A failed reading is logged once and skipped, so a counter
/// Windows cannot read never stops the gateway. See <c>.design/on-prem-gateway.md</c>,
/// "Machine readings".
/// </summary>
public sealed class MetricsCollector
{
    private readonly IMachineSampler _sampler;
    private readonly IGatewayPolicy _policy;
    private readonly IGatewayClock _clock;
    private readonly string _machineName;
    private readonly ILogger _logger;

    private readonly Lock _lock = new();
    private Summary? _summary;
    private bool _failureLogged;

    public MetricsCollector(IMachineSampler sampler, IGatewayPolicy policy, IGatewayClock clock, string machineName, ILogger logger)
    {
        _sampler = sampler;
        _policy = policy;
        _clock = clock;
        _machineName = machineName;
        _logger = logger;
    }

    /// <summary>Samples on a steady beat until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    // Never ends the loop: the next beat tries again.
                    if (!_failureLogged) _logger.MetricsFailed(ex.Message);
                    _failureLogged = true;
                }
                await _clock.Delay(GatewayMachineMetrics.SampleInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The service is stopping.
        }
    }

    /// <summary>Takes one reading and adds it to the summary. <see cref="RunAsync"/> calls it on the beat; tests step it.</summary>
    public void Tick()
    {
        var policy = _policy.InForce;
        if (!policy.ReportMetrics)
        {
            lock (_lock) _summary = null;
            return;
        }

        var instances = policy.Instances
            .Where(i => string.Equals(i.Tier.Machine, _machineName, StringComparison.OrdinalIgnoreCase))
            .Select(i => i.Tier.Instance)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(GatewayMachineMetrics.MaxTiers)
            .ToList();

        MachineSample? sample;
        try
        {
            sample = _sampler.Sample(instances);
        }
        catch (Exception ex)
        {
            // Logged once per run: a counter that fails tends to fail every 15 seconds.
            if (!_failureLogged) _logger.MetricsFailed(ex.Message);
            _failureLogged = true;
            return;
        }
        if (sample is null) return;

        var at = _clock.UtcNow.UtcDateTime;
        lock (_lock)
        {
            _summary ??= new Summary(at, instances);
            _summary.Add(sample, at);
        }
    }

    /// <summary>
    /// The summary since the last call, and starts a new one. Null when reporting is off or
    /// nothing was sampled yet. A heartbeat that then fails loses its summary: the chart shows
    /// a gap, which is what happened.
    /// </summary>
    public GatewayMachineMetrics? Take()
    {
        Summary? summary;
        lock (_lock)
        {
            summary = _summary;
            _summary = null;
        }
        return summary?.ToMessage(_machineName);
    }

    private sealed class Summary
    {
        private readonly DateTime _from;
        private readonly IReadOnlyList<string> _instances;
        private DateTime _to;
        private int _samples;
        private double _cpuSum;
        private double _cpuPeak;
        private double _memorySum;
        private long _memoryPeak;
        private long _memoryTotal;
        private readonly Dictionary<string, DriveSample> _drives = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TierSums> _tiers = new(StringComparer.OrdinalIgnoreCase);

        public Summary(DateTime from, IReadOnlyList<string> instances)
        {
            _from = from;
            _to = from;
            _instances = instances;
        }

        public void Add(MachineSample sample, DateTime at)
        {
            _to = at;
            _samples++;
            var cpu = Math.Clamp(sample.Cpu, 0, 100);
            _cpuSum += cpu;
            _cpuPeak = Math.Max(_cpuPeak, cpu);
            _memorySum += sample.MemoryUsed;
            _memoryPeak = Math.Max(_memoryPeak, sample.MemoryUsed);
            _memoryTotal = sample.MemoryTotal;

            foreach (var drive in sample.Drives)
            {
                if (_drives.TryGetValue(drive.Name, out var seen))
                    _drives[drive.Name] = seen with { Free = Math.Min(seen.Free, drive.Free), Total = drive.Total };
                else if (_drives.Count < GatewayMachineMetrics.MaxDrives)
                    _drives[drive.Name] = drive;
            }

            foreach (var tier in sample.Tiers)
            {
                if (!_tiers.TryGetValue(tier.Instance, out var sums))
                {
                    if (_tiers.Count >= GatewayMachineMetrics.MaxTiers) continue;
                    _tiers[tier.Instance] = sums = new TierSums();
                }
                var tierCpu = Math.Clamp(tier.Cpu, 0, 100);
                sums.Running++;
                sums.CpuSum += tierCpu;
                sums.CpuPeak = Math.Max(sums.CpuPeak, tierCpu);
                sums.MemorySum += tier.Memory;
                sums.MemoryPeak = Math.Max(sums.MemoryPeak, tier.Memory);
            }
        }

        public GatewayMachineMetrics ToMessage(string machine) => new()
        {
            From = _from,
            To = _to,
            Samples = _samples,
            CpuAverage = Math.Round(_cpuSum / _samples, 1),
            CpuPeak = Math.Round(_cpuPeak, 1),
            MemoryUsedAverage = (long)(_memorySum / _samples),
            MemoryUsedPeak = _memoryPeak,
            MemoryTotal = _memoryTotal,
            Drives = _drives.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Select(d => new GatewayDriveMetrics { Name = d.Name, Free = d.Free, Total = d.Total })
                .ToList(),
            // Every tier asked for is listed, a stopped one with no running samples, so
            // AL Workbench can tell "stopped" from "not reported".
            Tiers = _instances.Select(instance => _tiers.TryGetValue(instance, out var s)
                    ? new GatewayTierMetrics
                    {
                        Machine = machine,
                        Instance = instance,
                        CpuAverage = Math.Round(s.CpuSum / s.Running, 1),
                        CpuPeak = Math.Round(s.CpuPeak, 1),
                        MemoryAverage = (long)(s.MemorySum / s.Running),
                        MemoryPeak = s.MemoryPeak,
                        RunningSamples = s.Running,
                    }
                    : new GatewayTierMetrics { Machine = machine, Instance = instance })
                .ToList(),
        };
    }

    private sealed class TierSums
    {
        public int Running;
        public double CpuSum;
        public double CpuPeak;
        public double MemorySum;
        public long MemoryPeak;
    }
}
