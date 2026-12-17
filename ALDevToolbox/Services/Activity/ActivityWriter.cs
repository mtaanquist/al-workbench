using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Services.Workers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace ALDevToolbox.Services.Activity;

/// <summary>
/// Adds what <see cref="ActivityBuffer"/> has counted to the two usage tables every
/// half minute, and once a day deletes rows past their retention. See
/// <c>.design/usage.md</c>.
///
/// <para>
/// Both writes are one <c>INSERT ... ON CONFLICT DO UPDATE</c> over arrays, so a batch
/// is one round trip however many people were active. The organisation rows are
/// always written. The per-person rows are written only for organisations that have
/// "Record usage per person" on, and only for a person who still belongs to the
/// organisation the use was counted under: both are joins in the statement, so the
/// setting is read fresh on every batch and a use counted just before it was switched
/// off is not stored.
/// </para>
///
/// <para>
/// Raw SQL, run by a scheduler with no request in scope; every row it writes carries
/// the organisation id taken from the signed-in principal that made the use, and the
/// retention delete names no organisation because it applies to all of them alike.
/// Opt out with <c>DISABLE_ACTIVITY_WRITER=1</c> (tests); uses then stay in the tally
/// until it is full.
/// </para>
/// </summary>
public sealed class ActivityWriter : PolledScheduler
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(24);

    /// <summary>Per-person figures are kept for 13 months, so a year can be compared with the one before.</summary>
    public const int UserRetentionDays = 396;

    /// <summary>
    /// Organisation figures name nobody and may one day inform how use is charged,
    /// so they are kept for 25 months: two full years to compare.
    /// </summary>
    public const int OrganizationRetentionDays = 761;

    private readonly ActivityBuffer _buffer;
    private readonly IServiceProvider _services;
    private readonly StartupReadinessState? _readiness;
    private readonly TimeProvider _clock;
    private readonly ILogger<ActivityWriter> _logger;
    private DateTimeOffset? _lastSweepUtc;
    private int _failures;

    public ActivityWriter(
        ActivityBuffer buffer,
        IServiceProvider services,
        TimeProvider clock,
        ILogger<ActivityWriter> logger,
        WorkerHeartbeatRegistry heartbeats,
        StartupReadinessState? readiness = null,
        MaintenanceModeState? maintenance = null)
        : base(logger, heartbeats, nameof(ActivityWriter),
            pollInterval: PollInterval,
            maxActiveDuration: TimeSpan.FromMinutes(10),
            maxIdleSilence: TimeSpan.FromMinutes(2),
            disableEnvVar: "DISABLE_ACTIVITY_WRITER",
            maintenance: maintenance)
    {
        _buffer = buffer;
        _services = services;
        _readiness = readiness;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task TickAsync(CancellationToken ct)
    {
        // The tables exist once migrations have run; until then uses wait in the tally.
        if (_readiness is { IsReady: false }) return;
        await FlushAsync(ct);
        var now = _clock.GetUtcNow();
        if (_lastSweepUtc is null || now - _lastSweepUtc.Value >= SweepInterval)
        {
            await SweepAsync(ct);
            _lastSweepUtc = now;
        }
    }

    /// <summary>
    /// Writes everything counted so far. A batch that fails goes back into the tally
    /// and is tried again with the next one, so a database restart loses nothing.
    /// </summary>
    internal async Task<int> FlushAsync(CancellationToken ct)
    {
        var batch = _buffer.TakeAll();
        if (batch.Count == 0) return 0;
        var committing = false;
        try
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO organization_activity_days (organization_id, day, channel, area, count, last_at)
                SELECT t.org, t.day, t.channel, t.area, SUM(t.cnt), MAX(t.last_at)
                FROM unnest(@orgs, @days, @channels, @areas, @counts, @lasts)
                     AS t(org, day, channel, area, cnt, last_at)
                JOIN organizations o ON o.id = t.org
                GROUP BY t.org, t.day, t.channel, t.area
                ON CONFLICT (organization_id, day, channel, area) DO UPDATE
                SET count = organization_activity_days.count + EXCLUDED.count,
                    last_at = GREATEST(organization_activity_days.last_at, EXCLUDED.last_at)
                """,
                Parameters(batch, includeUsers: false), ct);
            // Holds every recording organisation's setting row until commit, so
            // switching per-person recording off either waits for this batch (and
            // then deletes it) or goes first and this batch stores nothing for it
            // (ActivityService.SetRecordPerPersonAsync).
            await db.Database.ExecuteSqlRawAsync(
                "SELECT 1 FROM organization_settings WHERE organization_id = ANY(@lockOrgs) AND record_user_activity ORDER BY organization_id FOR SHARE",
                new object[] { Array("lockOrgs", NpgsqlDbType.Integer, batch.Select(c => c.Key.OrganizationId).Distinct().Order().ToArray()) }, ct);
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO user_activity_days (organization_id, user_id, day, channel, area, count, last_at)
                SELECT t.org, t.usr, t.day, t.channel, t.area, t.cnt, t.last_at
                FROM unnest(@orgs, @users, @days, @channels, @areas, @counts, @lasts)
                     AS t(org, usr, day, channel, area, cnt, last_at)
                JOIN users u ON u.id = t.usr AND u.organization_id = t.org
                JOIN organization_settings s ON s.organization_id = t.org AND s.record_user_activity
                ON CONFLICT (organization_id, user_id, day, channel, area) DO UPDATE
                SET count = user_activity_days.count + EXCLUDED.count,
                    last_at = GREATEST(user_activity_days.last_at, EXCLUDED.last_at)
                """,
                Parameters(batch, includeUsers: true), ct);
            committing = true;
            await tx.CommitAsync(ct);
            _failures = 0;
            return batch.Count;
        }
        catch (Exception ex)
        {
            // Once the commit has been sent the counts may be stored; giving them
            // back then could count them twice, so a rare loss is the lesser harm.
            if (!committing) _buffer.Return(batch);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            if (++_failures == 1)
            {
                _logger.LogWarning(ex, "Could not store {Count} usage count(s); trying again on the next poll.", batch.Count);
            }
            return 0;
        }
    }

    private static object[] Parameters(List<ActivityCount> batch, bool includeUsers)
    {
        var list = new List<object>
        {
            Array("orgs", NpgsqlDbType.Integer, batch.Select(c => c.Key.OrganizationId).ToArray()),
            Array("days", NpgsqlDbType.Date, batch.Select(c => c.Key.Day).ToArray()),
            Array("channels", NpgsqlDbType.Smallint, batch.Select(c => (short)c.Key.Channel).ToArray()),
            Array("areas", NpgsqlDbType.Text, batch.Select(c => c.Key.Area).ToArray()),
            Array("counts", NpgsqlDbType.Bigint, batch.Select(c => c.Count).ToArray()),
            Array("lasts", NpgsqlDbType.TimestampTz, batch.Select(c => c.LastAt).ToArray()),
        };
        if (includeUsers)
        {
            list.Add(Array("users", NpgsqlDbType.Integer, batch.Select(c => c.Key.UserId).ToArray()));
        }
        return list.ToArray();
    }

    private static NpgsqlParameter Array(string name, NpgsqlDbType type, object values) =>
        new(name, NpgsqlDbType.Array | type) { Value = values };

    /// <summary>Deletes rows past their retention, for every organisation alike.</summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM user_activity_days WHERE day < @cutoff",
            new object[] { new NpgsqlParameter("cutoff", today.AddDays(-UserRetentionDays)) }, ct);
        var orgs = await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM organization_activity_days WHERE day < @cutoff",
            new object[] { new NpgsqlParameter("cutoff", today.AddDays(-OrganizationRetentionDays)) }, ct);
        if (users + orgs > 0)
        {
            _logger.LogInformation("Deleted {UserRows} per-person and {OrgRows} organisation usage row(s) past retention.", users, orgs);
        }
    }

    /// <summary>One last write on the way down, bounded so a database that is gone cannot hold the shutdown.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (_readiness is { IsReady: false } || Maintenance is { IsActive: true }
            || Environment.GetEnvironmentVariable("DISABLE_ACTIVITY_WRITER") == "1") return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try { await FlushAsync(timeout.Token); }
        catch (OperationCanceledException) { }
    }
}
