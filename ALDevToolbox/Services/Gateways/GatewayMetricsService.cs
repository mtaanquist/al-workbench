using System.Text.Json;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services.Organizations;
using ALWorkbench.Gateway.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ALDevToolbox.Services.Gateways;

/// <summary>One point on a machine chart.</summary>
/// <param name="At">The start of the minute or hour, UTC.</param>
public sealed record GatewayMachinePoint(
    DateTime At,
    double CpuAverage,
    double CpuPeak,
    long MemoryUsedAverage,
    long MemoryUsedPeak,
    long MemoryTotal);

/// <summary>One fixed drive as last read.</summary>
public sealed record GatewayDriveReading(string Name, long Free, long Total);

/// <summary>One point on a service tier's chart; <paramref name="Running"/> false when the tier was stopped throughout.</summary>
public sealed record GatewayTierPoint(DateTime At, bool Running, double CpuAverage, double CpuPeak, long MemoryAverage, long MemoryPeak);

/// <summary>A gateway computer's readings over a range, with the latest drives.</summary>
/// <param name="LastAt">When the newest reading arrived; null when there is none.</param>
/// <param name="ReportingOff">The gateway's settings file says <c>report_metrics = false</c>, as it last reported it.</param>
public sealed record GatewayMachineReadings(
    IReadOnlyList<GatewayMachinePoint> Points,
    IReadOnlyList<GatewayDriveReading> Drives,
    DateTime? LastAt,
    bool ReportingOff);

/// <summary>The ranges a chart can show.</summary>
public enum GatewayMetricRange
{
    /// <summary>The last 24 hours, by the minute.</summary>
    Day,
    /// <summary>The last 7 days, by the hour.</summary>
    Week,
}

/// <summary>
/// Stores and reads how busy each gateway's computer is (#1809). The gateway samples every
/// 15 seconds and sends a summary with each heartbeat; this adds it to that minute's row and
/// that hour's row, weighted by the number of samples, so the hour rows need no separate
/// roll-up. The sweep prunes both. See <c>.design/on-prem-gateway.md</c>, "Machine readings".
/// </summary>
public sealed class GatewayMetricsService
{
    /// <summary>How long minute rows are kept: enough for the last-day chart and a look back over a week.</summary>
    public static readonly TimeSpan MinuteRetention = TimeSpan.FromDays(7);

    /// <summary>How long hour rows are kept.</summary>
    public static readonly TimeSpan HourRetention = TimeSpan.FromDays(90);

    /// <summary>
    /// The most samples one heartbeat's summary can honestly carry: one every 15 seconds since
    /// the last heartbeat, with room for a heartbeat delayed by an outage. Anything above it is
    /// a broken or hostile gateway, and is dropped rather than allowed to outweigh real readings.
    /// </summary>
    public const int MaxSamplesPerReport = 4 * 60;

    private static readonly JsonSerializerOptions Json = new();

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly TimeProvider _clock;
    private readonly ILogger<GatewayMetricsService> _logger;

    public GatewayMetricsService(AppDbContext db, IOrganizationContext orgContext, TimeProvider clock, ILogger<GatewayMetricsService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _clock = clock;
        _logger = logger;
    }

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organization in scope; gateway metrics call made outside an authenticated request.");

    // ---------------------------------------------------------------- the gateway's side

    /// <summary>
    /// Adds a heartbeat's readings to this minute's and this hour's rows. Called only for an
    /// approved gateway. A summary that breaks the contract's limits is dropped with a warning,
    /// never refused, so a bad reading never costs the heartbeat itself.
    /// </summary>
    public async Task RecordAsync(int gatewayId, GatewayMachineMetrics metrics, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        var orgId = RequireOrganizationId();
        if (Problem(metrics) is { } problem)
        {
            _logger.LogWarning("Gateway {GatewayId} sent machine readings that were not stored: {Problem}", gatewayId, problem);
            return;
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        var minute = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
        var hour = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);

        // Read, add and save without a lock: one gateway sends one heartbeat at a time and
        // waits for the answer, so two only overlap when a retry follows a timed-out request,
        // and then one minute's numbers are lost, which the chart can bear.
        var rows = await _db.GatewayMetricSamples
            .Where(s => s.GatewayId == gatewayId && ((!s.Hourly && s.At == minute) || (s.Hourly && s.At == hour)))
            .ToListAsync(ct);
        foreach (var (hourly, at) in new[] { (false, minute), (true, hour) })
        {
            var row = rows.FirstOrDefault(r => r.Hourly == hourly);
            if (row is null)
            {
                row = new GatewayMetricSample { OrganizationId = orgId, GatewayId = gatewayId, Hourly = hourly, At = at };
                _db.GatewayMetricSamples.Add(row);
            }
            Add(row, metrics);
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two heartbeats from one gateway in the same instant (a restart): one reading
            // is lost, which the chart can bear, rather than the heartbeat failing.
            _db.ChangeTracker.Clear();
            _logger.LogInformation("Gateway {GatewayId} sent two readings at once; kept one.", gatewayId);
        }
    }

    private static string? Problem(GatewayMachineMetrics m)
    {
        if (m.Samples is <= 0 or > MaxSamplesPerReport) return $"{m.Samples} samples.";
        if (m.Drives is null || m.Drives.Count > GatewayMachineMetrics.MaxDrives) return "too many drives.";
        if (m.Tiers is null || m.Tiers.Count > GatewayMachineMetrics.MaxTiers) return "too many service tiers.";
        if (!Percent(m.CpuAverage) || !Percent(m.CpuPeak)) return "processor use outside 0 to 100.";
        if (m.MemoryTotal <= 0 || m.MemoryUsedAverage < 0 || m.MemoryUsedPeak < 0
            || m.MemoryUsedAverage > m.MemoryTotal || m.MemoryUsedPeak > m.MemoryTotal) return "memory that does not add up.";
        foreach (var d in m.Drives)
        {
            if (d is null || !Name(d.Name, 260) || d.Free < 0 || d.Total < 0) return "a drive that cannot be read.";
        }
        foreach (var t in m.Tiers)
        {
            if (t is null || !Name(t.Instance, GatewayInventoryService.MaxNameLength)
                || (t.Machine is not null && t.Machine.Length > 0 && !Name(t.Machine, GatewayInventoryService.MaxNameLength))) return "a service tier that cannot be read.";
            if (!Percent(t.CpuAverage) || !Percent(t.CpuPeak) || t.MemoryAverage < 0 || t.MemoryPeak < 0
                || t.RunningSamples < 0 || t.RunningSamples > m.Samples) return $"readings for {t.Instance} out of range.";
        }
        return null;
    }

    /// <summary>A name to store: not blank, not too long, and no control characters (jsonb refuses a NUL).</summary>
    private static bool Name(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);

    private static bool Percent(double value) => double.IsFinite(value) && value is >= 0 and <= 100;

    /// <summary>Adds a summary to a row: averages weighted by samples, peaks the higher, drives the lower free space.</summary>
    private static void Add(GatewayMetricSample row, GatewayMachineMetrics m)
    {
        var total = row.Samples + m.Samples;
        row.CpuAverage = Math.Round((row.CpuAverage * row.Samples + m.CpuAverage * m.Samples) / total, 1);
        row.CpuPeak = Math.Max(row.CpuPeak, m.CpuPeak);
        row.MemoryUsedAverage = (long)(((double)row.MemoryUsedAverage * row.Samples + (double)m.MemoryUsedAverage * m.Samples) / total);
        row.MemoryUsedPeak = Math.Max(row.MemoryUsedPeak, m.MemoryUsedPeak);
        row.MemoryTotal = m.MemoryTotal;

        var drives = (JsonSerializer.Deserialize<List<GatewayDriveMetrics>>(row.DrivesJson, Json) ?? [])
            .ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var d in m.Drives)
        {
            if (drives.TryGetValue(d.Name, out var seen)) drives[d.Name] = d with { Free = Math.Min(seen.Free, d.Free) };
            // The row stays within the contract's limits whatever names later heartbeats bring.
            else if (drives.Count < GatewayMachineMetrics.MaxDrives) drives[d.Name] = d;
        }
        row.DrivesJson = JsonSerializer.Serialize(drives.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList(), Json);

        var tiers = (JsonSerializer.Deserialize<List<GatewayTierMetrics>>(row.TiersJson, Json) ?? [])
            .ToDictionary(TierKey, StringComparer.OrdinalIgnoreCase);
        foreach (var t in m.Tiers)
        {
            if (!tiers.TryGetValue(TierKey(t), out var seen))
            {
                if (tiers.Count < GatewayMachineMetrics.MaxTiers) tiers[TierKey(t)] = t;
                continue;
            }
            var running = seen.RunningSamples + t.RunningSamples;
            tiers[TierKey(t)] = running == 0 ? seen : seen with
            {
                CpuAverage = Math.Round((seen.CpuAverage * seen.RunningSamples + t.CpuAverage * t.RunningSamples) / running, 1),
                CpuPeak = Math.Max(seen.CpuPeak, t.CpuPeak),
                MemoryAverage = (long)(((double)seen.MemoryAverage * seen.RunningSamples + (double)t.MemoryAverage * t.RunningSamples) / running),
                MemoryPeak = Math.Max(seen.MemoryPeak, t.MemoryPeak),
                RunningSamples = running,
            };
        }
        row.TiersJson = JsonSerializer.Serialize(tiers.Values.ToList(), Json);
        row.Samples = total;
    }

    private static string TierKey(GatewayTierMetrics t) => $"{t.Machine}\n{t.Instance}";

    // ---------------------------------------------------------------- the sweep

    /// <summary>How often the sweep prunes: the retention is days, so once an hour is plenty.</summary>
    public static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    /// <summary>Deletes the current organisation's readings past their retention. Called by <see cref="GatewayCommandSweep"/> once every <see cref="PruneInterval"/>.</summary>
    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        RequireOrganizationId();
        var now = _clock.GetUtcNow().UtcDateTime;
        var minuteCutoff = now - MinuteRetention;
        var hourCutoff = now - HourRetention;
        return await _db.GatewayMetricSamples
            .Where(s => (!s.Hourly && s.At < minuteCutoff) || (s.Hourly && s.At < hourCutoff))
            .ExecuteDeleteAsync(ct);
    }

    // ---------------------------------------------------------------- the pages

    /// <summary>A gateway computer's readings over <paramref name="range"/>, oldest first, and the drives as last read.</summary>
    public async Task<GatewayMachineReadings> GetMachineAsync(int gatewayId, GatewayMetricRange range, CancellationToken ct = default)
    {
        var (hourly, since) = Window(range);
        var rows = await _db.GatewayMetricSamples
            .AsNoTracking()
            .Where(s => s.GatewayId == gatewayId && s.Hourly == hourly && s.At >= since)
            .OrderBy(s => s.At)
            .Select(s => new { s.At, s.CpuAverage, s.CpuPeak, s.MemoryUsedAverage, s.MemoryUsedPeak, s.MemoryTotal })
            .ToListAsync(ct);
        var latest = await _db.GatewayMetricSamples
            .AsNoTracking()
            .Where(s => s.GatewayId == gatewayId && !s.Hourly)
            .OrderByDescending(s => s.At)
            .Select(s => new { s.At, s.DrivesJson })
            .FirstOrDefaultAsync(ct);
        var drives = latest is null
            ? []
            : (JsonSerializer.Deserialize<List<GatewayDriveMetrics>>(latest.DrivesJson, Json) ?? [])
                .Select(d => new GatewayDriveReading(d.Name, d.Free, d.Total))
                .ToList();
        var policyJson = await _db.Gateways
            .AsNoTracking()
            .Where(g => g.Id == gatewayId)
            .Select(g => g.EffectivePolicyJson)
            .FirstOrDefaultAsync(ct);
        return new GatewayMachineReadings(
            rows.Select(r => new GatewayMachinePoint(r.At, r.CpuAverage, r.CpuPeak, r.MemoryUsedAverage, r.MemoryUsedPeak, r.MemoryTotal)).ToList(),
            drives,
            latest?.At,
            ReportingOff(policyJson));
    }

    /// <summary>One service tier's readings over <paramref name="range"/>, oldest first; empty when the gateway never reported it.</summary>
    public async Task<List<GatewayTierPoint>> GetTierAsync(int gatewayId, string machine, string instance, GatewayMetricRange range, CancellationToken ct = default)
    {
        var (hourly, since) = Window(range);
        // A day holds 1,440 rows, each with every tier on the computer. Postgres keeps only
        // the tiers that can match before anything crosses the wire, so a page render reads
        // one small array per row instead of deserialising them all. lower() is a superset of
        // the match for the ASCII names Windows and Business Central use; the exact,
        // case-insensitive pick below stays the rule. FromSql composes with the query filter,
        // so the organisation fence still applies.
        var rows = await _db.GatewayMetricSamples
            .FromSql($"""
                SELECT s.id, s.organization_id, s.gateway_id, s.hourly, s.at, s.samples,
                       s.cpu_average, s.cpu_peak, s.memory_used_average, s.memory_used_peak,
                       s.memory_total, s.drives_json,
                       COALESCE((SELECT jsonb_agg(e.t ORDER BY e.i)
                                 FROM jsonb_array_elements(s.tiers_json) WITH ORDINALITY AS e(t, i)
                                 WHERE lower(e.t->>'machine') = lower({machine})
                                   AND lower(e.t->>'instance') = lower({instance})), '[]'::jsonb) AS tiers_json
                FROM gateway_metric_samples s
                """)
            .AsNoTracking()
            .Where(s => s.GatewayId == gatewayId && s.Hourly == hourly && s.At >= since)
            .OrderBy(s => s.At)
            .Select(s => new { s.At, s.TiersJson })
            .ToListAsync(ct);
        var points = new List<GatewayTierPoint>();
        foreach (var row in rows)
        {
            var tier = (JsonSerializer.Deserialize<List<GatewayTierMetrics>>(row.TiersJson, Json) ?? [])
                .FirstOrDefault(t => string.Equals(t.Machine, machine, StringComparison.OrdinalIgnoreCase)
                                     && string.Equals(t.Instance, instance, StringComparison.OrdinalIgnoreCase));
            if (tier is null) continue;
            points.Add(new GatewayTierPoint(row.At, tier.RunningSamples > 0, tier.CpuAverage, tier.CpuPeak, tier.MemoryAverage, tier.MemoryPeak));
        }
        return points;
    }

    private static bool ReportingOff(string? policyJson)
    {
        if (string.IsNullOrEmpty(policyJson)) return false;
        try
        {
            return JsonSerializer.Deserialize<GatewayPolicyReport>(policyJson, Json)?.ReportMetrics == false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The start and end of a range, UTC, as the charts draw it.</summary>
    public (DateTime From, DateTime To) RangeOf(GatewayMetricRange range)
    {
        var (_, since) = Window(range);
        return (since, _clock.GetUtcNow().UtcDateTime);
    }

    private (bool Hourly, DateTime Since) Window(GatewayMetricRange range)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return range == GatewayMetricRange.Week ? (true, now.AddDays(-7)) : (false, now.AddHours(-24));
    }
}
