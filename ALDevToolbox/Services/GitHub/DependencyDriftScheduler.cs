using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services.Workers;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// Hosted service that once a night reads every organisation's tracked repositories
/// again - their workspace files, and their app.json against their solutions'
/// environments - then opens the update pull requests of
/// the solutions that have automatic update pull requests turned on (issue #1104).
///
/// <para>
/// It runs at <see cref="SweepHourUtc"/>, after <see cref="ObjectExplorer.Bc.EnvironmentRefreshScheduler"/>
/// has re-read the environments, so a customer moved to a new Business Central during
/// the day is measured against it by the morning. Until this ran, only a release import
/// or "Check again" rescanned. Mirrors <see cref="ObjectExplorer.Projects.PreviewCheckScheduler"/>:
/// the organisations table carries no tenant filter, so enumerating it needs no bypass,
/// and the per-org work runs inside that org's <see cref="AmbientOrganizationScope"/>.
/// The pull requests of each solution are opened as the person who turned the setting
/// on, in a scope of their own; when that person is gone, the solution shows why
/// instead. Opt out with <c>DISABLE_DEPENDENCY_DRIFT_SCHEDULER=1</c>. See
/// <c>.design/github-integration-phase2.md</c>.
/// </para>
/// </summary>
public sealed class DependencyDriftScheduler : PolledScheduler
{
    /// <summary>The UTC hour the nightly pass runs in, after the environment refresh.</summary>
    internal const int SweepHourUtc = 5;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

    private readonly IServiceProvider _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<DependencyDriftScheduler> _logger;

    private DateOnly? _lastSweptUtcDate;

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

    /// <summary>Whether a poll at <paramref name="nowUtc"/> should sweep: inside the sweep hour and not yet done today.</summary>
    internal static bool IsDue(DateTime nowUtc, DateOnly? lastSweptUtcDate) =>
        nowUtc.Hour == SweepHourUtc && lastSweptUtcDate != DateOnly.FromDateTime(nowUtc);

    protected override async Task TickAsync(CancellationToken ct)
    {
        await CheckDeferredRepositoriesAsync(ct).ConfigureAwait(false);

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        if (!IsDue(nowUtc, _lastSweptUtcDate)) return;

        await SweepAsync(ct).ConfigureAwait(false);
        _lastSweptUtcDate = DateOnly.FromDateTime(nowUtc);
    }

    /// <summary>
    /// One pass over every active org. Internal so a test can drive it directly against
    /// a seeded database. Returns how many pull requests were opened.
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
            _logger.LogInformation("DependencyDriftScheduler opened {Count} update pull request(s).", opened);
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
        // organisation without one has never had the panel either.
        if (await drift.NewestFirstPartyReleaseIdAsync(ct).ConfigureAwait(false) is not { } releaseId) return 0;
        await drift.ScanForReleaseAsync(releaseId, ct).ConfigureAwait(false);

        var solutions = await db.OeProjects.AsNoTracking()
            .Where(p => p.AutoUpdatePullRequests && p.DeletedAt == null)
            .Select(p => new
            {
                p.Id,
                p.AutoUpdatePullRequestsByUserId,
                OwnerActive = p.AutoUpdatePullRequestsByUser != null
                              && p.AutoUpdatePullRequestsByUser.Status == UserStatus.Active,
            })
            .OrderBy(p => p.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var opened = 0;
        // People GitHub is rate limiting tonight: every write on their account is refused
        // until it cools down, so their other solutions wait for the next night.
        var rateLimited = new HashSet<int>();
        // Each person's write pace, carried from one of their solutions to the next so
        // the spacing between writes on their account holds across the whole pass.
        var paces = new Dictionary<int, GitHubWritePace>();
        GitHubWritePace PaceFor(int userId) =>
            paces.TryGetValue(userId, out var pace) ? pace : paces[userId] = new GitHubWritePace();
        foreach (var solution in solutions)
        {
            string? blocked;
            if (solution.AutoUpdatePullRequestsByUserId is not { } userId || !solution.OwnerActive)
            {
                blocked = DependencyDriftService.AutomaticNoOwnerMessage;
            }
            else if (rateLimited.Contains(userId))
            {
                _logger.LogInformation(
                    "Automatic update pull requests for solution {ProjectId} wait for the next night: GitHub is rate limiting user {UserId}.",
                    solution.Id, userId);
                continue;
            }
            else
            {
                // An unexpected failure is the log's to explain, not the solution's;
                // whatever it said before stays until a run says otherwise.
                if (await OpenAsAsync(orgId, isSystem, userId, solution.Id, PaceFor(userId), ct).ConfigureAwait(false) is not { } result) continue;
                opened += result.Opened;
                if (result.RateLimited)
                {
                    // Not something the solution has to fix, so it is not shown there;
                    // nor does a run cut short prove earlier trouble has gone.
                    rateLimited.Add(userId);
                    continue;
                }
                blocked = result.Blocked;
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
    /// Opens one solution's pull requests in a scope of its own, signed in as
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
            var result = await scope.ServiceProvider.GetRequiredService<DependencyDriftService>()
                .OpenAutomaticPullRequestsAsync(projectId, pace, ct).ConfigureAwait(false);
            if (result.Blocked is { } reason)
            {
                _logger.LogInformation(
                    "Automatic update pull requests for solution {ProjectId} as user {UserId} were held up: {Reason}",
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
