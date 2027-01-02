using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services.Workers;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// Hosted service that once a day reads every organisation's tracked repositories
/// again - their workspace files, and their app.json against their solutions'
/// environments - then opens the pull requests of the solutions that have automatic
/// update pull requests (issue #1104) or automatic workspace files pull requests turned on.
///
/// <para>
/// Each organisation picks the time of day (<see cref="OrganizationSettings.RepositoryCheckTime"/>,
/// in its display time zone), so the builds those pull requests start can have the night;
/// without one it runs at <see cref="DefaultHourUtc"/>, after
/// <see cref="ObjectExplorer.Bc.EnvironmentRefreshScheduler"/> has re-read the environments.
/// Until this ran, only a release import or "Check again" rescanned. Mirrors
/// <see cref="ObjectExplorer.Projects.PreviewCheckScheduler"/>: the organisations table
/// carries no tenant filter, so enumerating it needs no bypass, and the per-org work
/// (reading its time included) runs inside that org's <see cref="AmbientOrganizationScope"/>.
/// The pull requests of each solution are opened on the standing of the person who
/// turned the setting on, in a scope of their own, with the GitHub App as the credential
/// once GitHub has said that person can still write to the repository (#1990); when
/// that person is gone, the solution shows why instead. Opt out with <c>DISABLE_DEPENDENCY_DRIFT_SCHEDULER=1</c>. See
/// <c>.design/github-integration-phase2.md</c>.
/// </para>
/// </summary>
public sealed class DependencyDriftScheduler : PolledScheduler
{
    /// <summary>The UTC hour the pass runs in for an organisation that has not picked a time.</summary>
    internal const int DefaultHourUtc = 5;

    /// <summary>
    /// How long after its time a pass may still start. Wide, because the organisations
    /// are passed one after another in one tick and a pass can take a long while: an
    /// organisation whose time comes up meanwhile still runs once the earlier ones finish,
    /// and so does one whose time fell inside a restart.
    /// </summary>
    internal static readonly TimeSpan Window = TimeSpan.FromHours(6);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

    private readonly IServiceProvider _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<DependencyDriftScheduler> _logger;

    /// <summary>
    /// When each organisation's last pass started (UTC), so one runs once per window. An
    /// instant rather than a date: a time moved later the same day, after that day's pass
    /// ran (on the old time, or on the default one before any time was picked), must still
    /// run at the new time.
    /// </summary>
    private readonly Dictionary<int, DateTime> _lastRunsUtc = new();

    public DependencyDriftScheduler(
        IServiceProvider services,
        TimeProvider clock,
        ILogger<DependencyDriftScheduler> logger,
        WorkerHeartbeatRegistry heartbeats,
        // Optional so the tests that build it by hand keep compiling; production DI
        // always supplies the singleton, so the base skips its ticks during a restore.
        Operations.MaintenanceModeState? maintenance = null)
        // A pass reads each tracked repository's manifests once and writes a pull
        // request per behind repository, so half an hour is a generous ceiling.
        : base(logger, heartbeats, nameof(DependencyDriftScheduler),
            pollInterval: PollInterval,
            maxActiveDuration: TimeSpan.FromMinutes(30),
            maxIdleSilence: TimeSpan.FromMinutes(30),
            disableEnvVar: "DISABLE_DEPENDENCY_DRIFT_SCHEDULER",
            maintenance: maintenance)
    {
        _services = services;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// The organisation-local date whose pass is due at <paramref name="nowUtc"/>, or null
    /// when none is: due from <paramref name="runTime"/> in <paramref name="zone"/> for
    /// <see cref="Window"/>, unless a pass has started since that time
    /// (<paramref name="lastRunUtc"/>). Yesterday's time counts too, so a time late in the
    /// evening keeps its whole window past midnight. A null time is
    /// <see cref="DefaultHourUtc"/> in UTC. A time moved to another point of a day that has
    /// had its pass runs again at the new time if no pass has started since; a second pass
    /// is harmless, since a version or set of files already offered is never offered again.
    /// </summary>
    internal static DateOnly? DueRunDate(DateTime nowUtc, TimeOnly? runTime, TimeZoneInfo zone, DateTime? lastRunUtc)
    {
        if (runTime is null)
        {
            runTime = new TimeOnly(DefaultHourUtc, 0);
            zone = TimeZoneInfo.Utc;
        }
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone);
        var today = DateOnly.FromDateTime(local);
        // Compared in local time, as the start is: a start the clocks skip has no UTC instant.
        DateTime? lastLocal = lastRunUtc is { } last
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(last, DateTimeKind.Utc), zone)
            : null;
        foreach (var date in new[] { today, today.AddDays(-1) })
        {
            var start = date.ToDateTime(runTime.Value);
            if (local >= start && local < start + Window && (lastLocal is null || lastLocal < start)) return date;
        }
        return null;
    }

    protected override async Task TickAsync(CancellationToken ct)
    {
        await CheckDeferredRepositoriesAsync(ct).ConfigureAwait(false);

        var orgs = await SweptOrganizations.ListAsync(_services, ct).ConfigureAwait(false);
        var opened = 0;
        foreach (var (orgId, isSystem) in orgs)
        {
            try
            {
                // Read per organisation: the passes before this one may have taken a while.
                var nowUtc = _clock.GetUtcNow().UtcDateTime;
                var (runTime, zone) = await ReadRunTimeAsync(orgId, isSystem, ct).ConfigureAwait(false);
                var last = _lastRunsUtc.TryGetValue(orgId, out var d) ? d : (DateTime?)null;
                if (DueRunDate(nowUtc, runTime, zone, last) is null) continue;
                // Marked before the pass, so a pass that throws is not started again on
                // every poll for the rest of the window; the next day tries again.
                _lastRunsUtc[orgId] = nowUtc;
                _logger.LogInformation(
                    "Daily repository check for organisation {OrgId} started (time {RunTime} in {TimeZone}; none picked means {DefaultHour}:00 UTC).",
                    orgId, runTime?.ToString("HH:mm") ?? "none", runTime is null ? "UTC" : zone.Id, DefaultHourUtc);
                var orgOpened = await SweepOrganizationAsync(orgId, isSystem, ct).ConfigureAwait(false);
                opened += orgOpened;
                _logger.LogInformation(
                    "Daily repository check for organisation {OrgId} finished: {OpenedCount} pull request(s) opened.",
                    orgId, orgOpened);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "DependencyDriftScheduler sweep failed for org {OrgId}.", orgId);
            }
        }
        if (opened > 0)
        {
            _logger.LogInformation("DependencyDriftScheduler opened {Count} pull request(s).", opened);
        }
    }

    /// <summary>
    /// The organisation's chosen time and the zone it is in. A zone this host cannot
    /// resolve reads as UTC, as <see cref="Organizations.DisplayTimeZone"/> shows it.
    /// </summary>
    private async Task<(TimeOnly? RunTime, TimeZoneInfo Zone)> ReadRunTimeAsync(int orgId, bool isSystem, CancellationToken ct)
    {
        using var ambient = AmbientOrganizationScope.Enter(
            AmbientOrganizationScope.OrganizationIdentity.ForOrganization(orgId, isSystem));
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.OrganizationSettings.AsNoTracking()
            .Where(s => s.OrganizationId == orgId)
            .Select(s => new { s.RepositoryCheckTime, s.DisplayTimeZoneId })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var zone = !string.IsNullOrWhiteSpace(row?.DisplayTimeZoneId)
                   && TimeZoneInfo.TryFindSystemTimeZoneById(row.DisplayTimeZoneId, out var found)
            ? found
            : TimeZoneInfo.Utc;
        return (row?.RepositoryCheckTime, zone);
    }

    /// <summary>
    /// One pass over every active org, whatever their time. Internal so a test can drive
    /// it directly against a seeded database. Returns how many pull requests were opened.
    /// </summary>
    internal async Task<int> SweepAsync(CancellationToken ct)
    {
        var orgs = await SweptOrganizations.ListAsync(_services, ct).ConfigureAwait(false);

        var opened = 0;
        foreach (var (orgId, isSystem) in orgs)
        {
            try
            {
                opened += await SweepOrganizationAsync(orgId, isSystem, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "DependencyDriftScheduler sweep failed for org {OrgId}.", orgId);
            }
        }

        if (opened > 0)
        {
            _logger.LogInformation("DependencyDriftScheduler opened {Count} pull request(s).", opened);
        }
        return opened;
    }

    private async Task<int> SweepOrganizationAsync(int orgId, bool isSystem, CancellationToken ct)
    {
        using var ambient = AmbientOrganizationScope.Enter(
            AmbientOrganizationScope.OrganizationIdentity.ForOrganization(orgId, isSystem));
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var drift = scope.ServiceProvider.GetRequiredService<DependencyDriftService>();

        // The workspace files column is read again too, or a merged workspace files pull
        // request keeps showing as open until somebody presses "Check all again". It needs
        // no release, so it runs before that check and on its own: a failure here is the
        // log's, and the drift pass below still runs.
        await CheckWorkspaceFilesAsync(scope.ServiceProvider, orgId, ct).ConfigureAwait(false);

        // The scan needs an imported release to file its findings under; an
        // organisation without one has never had the panel either, and has no update
        // pull requests to open. Workspace files pull requests need no release.
        if (await drift.NewestFirstPartyReleaseIdAsync(ct).ConfigureAwait(false) is { } releaseId)
        {
            await drift.ScanForReleaseAsync(releaseId, ct).ConfigureAwait(false);
        }

        var solutions = await db.OeProjects.AsNoTracking()
            .Where(p => (p.AutoUpdatePullRequests || p.AutoWorkspaceFilesPullRequests) && p.DeletedAt == null)
            .Select(p => new
            {
                p.Id,
                p.AutoUpdatePullRequestsByUserId,
                OwnerActive = p.AutoUpdatePullRequestsByUser != null
                              && p.AutoUpdatePullRequestsByUser.Status == UserStatus.Active,
            })
            .OrderBy(p => p.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        // Without a solution that has one of its automatic boxes ticked, the check only
        // refreshes what the Repositories list shows: say so, or a quiet night looks broken.
        _logger.LogInformation(
            "{SolutionCount} solution(s) in organisation {OrgId} have automatic pull requests turned on.",
            solutions.Count, orgId);

        var opened = 0;
        // The writes go out as the organisation's installation of the GitHub App, so a
        // rate limit is the organisation's: every further write is refused until it cools
        // down, and the rest of its solutions wait for the next night.
        var rateLimited = false;
        // One write pace for the installation, carried from one solution to the next so
        // the spacing between writes holds across the whole pass.
        var pace = new GitHubWritePace();
        var pauses = scope.ServiceProvider.GetService<AutomationPauseService>();
        foreach (var solution in solutions)
        {
            string? blocked;
            if (solution.AutoUpdatePullRequestsByUserId is not { } userId || !solution.OwnerActive)
            {
                blocked = DependencyDriftService.AutomaticNoOwnerMessage;
            }
            else if (rateLimited)
            {
                _logger.LogInformation(
                    "Automatic pull requests for solution {ProjectId} wait for the next night: GitHub is rate limiting organisation {OrgId}.",
                    solution.Id, orgId);
                continue;
            }
            else
            {
                // An unexpected failure is the log's to explain, not the solution's;
                // whatever it said before stays until a run says otherwise.
                if (await OpenAsAsync(orgId, isSystem, userId, solution.Id, pace, ct).ConfigureAwait(false) is not { } result) continue;
                opened += result.Opened;
                if (result.RateLimited)
                {
                    // Not something the solution has to fix, so it is not shown there;
                    // nor does a run cut short prove earlier trouble has gone.
                    rateLimited = true;
                    continue;
                }
                if (result.Unanswered)
                {
                    // GitHub could not be asked whether the person still has access. That
                    // is neither a yes nor a no, so nothing was written and the solution
                    // keeps saying what it said; the next night asks again.
                    _logger.LogInformation(
                        "Automatic pull requests for solution {ProjectId} were skipped tonight: GitHub did not say whether user {UserId} still has access.",
                        solution.Id, userId);
                    continue;
                }
                blocked = result.Blocked;
            }
            // The person behind it is gone: that pauses everything they turned on, with
            // one reason naming them and one notice to the Admins (#1990), not this
            // solution alone.
            if (pauses is not null
                && await pauses.PauseIfDepartedAsync(AutomationRef.PullRequests(solution.Id), blocked, ct).ConfigureAwait(false))
            {
                continue;
            }
            await SetBlockedAsync(db, solution.Id, blocked, ct).ConfigureAwait(false);
        }
        return opened;
    }

    /// <summary>
    /// Reads again the repositories a merged or closed pull request left for later because a
    /// check of their organisation was running (<see cref="DeferredRepositoryRechecks"/>,
    /// #1942). Runs every poll, not only in the sweep hour: the point is to catch up within
    /// minutes of that check finishing. One whose organisation is still being checked stays
    /// for the next poll; one that fails is logged and dropped, as the webhook worker would
    /// have. Internal so a test can drive it.
    /// </summary>
    internal async Task CheckDeferredRepositoriesAsync(CancellationToken ct)
    {
        var deferred = _services.GetService<DeferredRepositoryRechecks>();
        if (deferred is null || deferred.Count == 0) return;

        foreach (var entry in deferred.Snapshot())
        {
            var (identity, repository) = (entry.Identity, entry.Repository);
            using var ambient = AmbientOrganizationScope.Enter(identity);
            await using var scope = _services.CreateAsyncScope();
            try
            {
                var files = scope.ServiceProvider.GetRequiredService<RepositoryFilesService>();
                if (!await files.CheckAgainIfFreeAsync(repository, ct).ConfigureAwait(false)) continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "DependencyDriftScheduler could not read {RepoFullName} again for org {OrgId}; the next check reads it.",
                    repository, identity.OrganizationId);
            }
            deferred.Remove(entry);
        }
    }

    private async Task CheckWorkspaceFilesAsync(IServiceProvider services, int orgId, CancellationToken ct)
    {
        try
        {
            await services.GetRequiredService<RepositoryFilesService>().CheckAllAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "DependencyDriftScheduler could not check the workspace files of org {OrgId}.", orgId);
        }
    }

    /// <summary>
    /// Opens one solution's pull requests in a scope of its own, on the standing of
    /// <paramref name="userId"/>. Null when it failed unexpectedly.
    /// </summary>
    private async Task<AutomaticUpdatePullRequests?> OpenAsAsync(
        int orgId, bool isSystem, int userId, int projectId, GitHubWritePace pace, CancellationToken ct)
    {
        using var ambient = AmbientOrganizationScope.Enter(
            AmbientOrganizationScope.OrganizationIdentity.ForOrganization(orgId, isSystem, userId));
        await using var scope = _services.CreateAsyncScope();
        try
        {
            // Both kinds in one scope, so they share the pace. Each does nothing when its
            // own setting is off.
            var updates = await scope.ServiceProvider.GetRequiredService<DependencyDriftService>()
                .OpenAutomaticPullRequestsAsync(projectId, pace, ct).ConfigureAwait(false);
            var result = updates;
            if (!updates.RateLimited && !updates.Unanswered)
            {
                var files = await scope.ServiceProvider.GetRequiredService<RepositoryFilesService>()
                    .OpenAutomaticPullRequestsAsync(projectId, pace, ct).ConfigureAwait(false);
                result = new AutomaticUpdatePullRequests(
                    updates.Opened + files.Opened, updates.Blocked ?? files.Blocked, files.RateLimited, files.Unanswered);
            }
            if (result.Blocked is { } reason)
            {
                _logger.LogInformation(
                    "Automatic pull requests for solution {ProjectId} as user {UserId} were held up: {Reason}",
                    projectId, userId, reason);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex,
                "DependencyDriftScheduler could not open the update pull requests of solution {ProjectId}.", projectId);
            return null;
        }
    }

    /// <summary>Records why a solution's run was held up, or clears it with null. Writes only when the value changes.</summary>
    private static Task SetBlockedAsync(AppDbContext db, int projectId, string? reason, CancellationToken ct)
    {
        if (reason is { Length: > 500 }) reason = reason[..500];
        return db.OeProjects
            .Where(p => p.Id == projectId && p.AutoUpdatePullRequestsBlocked != reason)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoUpdatePullRequestsBlocked, reason), ct);
    }
}
