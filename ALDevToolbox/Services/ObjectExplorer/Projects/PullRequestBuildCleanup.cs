using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// Removes what pull-request builds stored before they became compile-only (#1972):
/// their <c>.app</c> files and the objects they put in the Object Explorer. Nothing
/// reads either (no deployment takes a pull-request build and no build compiles
/// against one), and each commit was indexed again by the pipeline build after its
/// merge. The build, its results, diagnostics and logs stay.
///
/// <para>
/// There is deliberately no migration and no scheduler behind this. One statement
/// over every stored build could run past any command timeout on a large database,
/// so the work is done a few builds at a time, by a build worker once a
/// pull-request build has given its place in the queue back
/// (<see cref="ProjectBuildWorker"/>): an organisation that still builds pull
/// requests works through its backlog, and one that does not keeps what it has.
/// Each build is cleared with the same module delete and blob reclaim a retry uses
/// (<see cref="ReleaseManagementService.ClearIngestedDataAsync"/>).
/// </para>
/// </summary>
public sealed class PullRequestBuildCleanup
{
    /// <summary>Most builds cleared per call.</summary>
    internal const int BatchSize = 3;

    /// <summary>
    /// No further build is started once a call has run this long. One delete can
    /// still run past it; the next call carries on.
    /// </summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Advisory lock class ("PRCL") for one cleanup per organisation, keyed by the
    /// organisation's id: two pull-request builds that finish together would
    /// otherwise pick the same builds and delete the same rows twice.
    /// </summary>
    internal const int CleanupLockClass = 0x50_52_43_4C;

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ReleaseManagementService _releases;
    private readonly PullRequestBuildCleanupSkips _skips;
    private readonly TimeProvider _clock;
    private readonly ILogger<PullRequestBuildCleanup> _logger;

    public PullRequestBuildCleanup(
        AppDbContext db,
        IOrganizationContext orgContext,
        ReleaseManagementService releases,
        PullRequestBuildCleanupSkips skips,
        TimeProvider clock,
        ILogger<PullRequestBuildCleanup> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _releases = releases;
        _skips = skips;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Clears finished pull-request builds of the acting organisation that still hold
    /// <c>.app</c> files or indexed objects, oldest first, and answers how many it
    /// cleared: at most <see cref="BatchSize"/>, and none started after
    /// <see cref="Budget"/>. Does nothing while another call is at work for the same
    /// organisation. Best-effort: a build whose rows cannot be removed is logged and
    /// left out until the app restarts, so it never holds up the ones behind it, and
    /// nothing but a cancellation the caller asked for is thrown.
    /// </summary>
    public async Task<int> ClearStoredDataAsync(CancellationToken ct = default)
    {
        var cleared = 0;
        try
        {
            var orgId = _orgContext.CurrentOrganizationId
                ?? throw new InvalidOperationException("No organization in scope; PullRequestBuildCleanup called outside an organisation.");

            // A session lock, so the connection stays open for as long as it is held.
            // Not a transaction lock: the blob reclaim needs each of its statements
            // to run on its own (#1181).
            await _db.Database.OpenConnectionAsync(ct);
            try
            {
                var locked = await _db.Database
                    .SqlQuery<bool>($"SELECT pg_try_advisory_lock({CleanupLockClass}, {orgId}) AS \"Value\"")
                    .SingleAsync(ct);
                if (!locked) return 0;
                try
                {
                    cleared = await ClearBatchAsync(orgId, ct);
                }
                finally
                {
                    // Not cancellable: the connection goes back to the pool either way.
                    await _db.Database.ExecuteSqlAsync(
                        $"SELECT pg_advisory_unlock({CleanupLockClass}, {orgId})", CancellationToken.None);
                }
            }
            finally
            {
                await _db.Database.CloseConnectionAsync();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Clearing what earlier pull-request builds stored failed.");
        }
        return cleared;
    }

    private async Task<int> ClearBatchAsync(int orgId, CancellationToken ct)
    {
        var started = _clock.GetTimestamp();
        var cleared = 0;
        var afterId = 0;
        for (var attempt = 0; attempt < BatchSize; attempt++)
        {
            if (attempt > 0 && _clock.GetElapsedTime(started) >= Budget) break;

            var skipped = _skips.For(orgId);
            // Finished builds only: one still running owns its release. A release
            // marked ingesting has been reopened by a retry or a job resumed after a
            // restart, and that job owns its rows.
            var build = await _db.OeProjectBuilds.AsNoTracking()
                .Where(b => b.Id > afterId
                            && !skipped.Contains(b.Id)
                            && b.Trigger == ProjectBuildTrigger.PullRequest
                            && (b.Status == ProjectBuildStatus.Ready || b.Status == ProjectBuildStatus.Failed)
                            && (b.Release == null || b.Release.Status != "ingesting")
                            && (b.Artifacts.Any()
                                || (b.ReleaseId != null && _db.OeModules.Any(m => m.ReleaseId == b.ReleaseId))))
                .OrderBy(b => b.Id)
                .Select(b => new { b.Id, b.ReleaseId })
                .FirstOrDefaultAsync(ct);
            if (build is null) break;
            afterId = build.Id;

            try
            {
                // Rows that point at an artifact (a deployment's record of what it
                // sent, another build's dependency) keep their own copy of the name
                // and version and only lose the link; the stored source goes with it.
                var artifacts = await _db.OeProjectBuildArtifacts
                    .Where(a => a.ProjectBuildId == build.Id)
                    .ExecuteDeleteAsync(ct);

                if (build.ReleaseId is { } releaseId)
                {
                    // The counts go first. Holding no files is what takes the release
                    // out of the Object Explorer's pickers, as for a preview check
                    // (#1140), and a release whose delete then fails still has its
                    // modules, so it is found again rather than left empty on show.
                    await _db.OeReleases
                        .Where(r => r.Id == releaseId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(r => r.SourceFileCount, 0)
                            .SetProperty(r => r.SourceContentLength, 0L), ct);
                    await _releases.ClearIngestedDataAsync(releaseId, ct);
                }

                cleared++;
                _logger.LogInformation(
                    "Cleared what pull-request build {BuildId} stored: {Artifacts} .app file(s) and the objects of release {ReleaseId}.",
                    build.Id, artifacts, build.ReleaseId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Tried once per run of the app: a delete that times out would
                // otherwise take its ten minutes again after every pull-request build.
                _skips.Add(orgId, build.Id);
                _logger.LogWarning(ex,
                    "Could not clear what pull-request build {BuildId} stored; leaving it until the app restarts.", build.Id);
            }
        }
        return cleared;
    }
}

/// <summary>
/// The pull-request builds <see cref="PullRequestBuildCleanup"/> could not clear, kept
/// for the life of the process so one that keeps failing is not tried again after
/// every build. A singleton because the cleanup itself is scoped to one job.
/// </summary>
public sealed class PullRequestBuildCleanupSkips
{
    private readonly Lock _lock = new();
    private readonly Dictionary<int, HashSet<int>> _byOrganization = [];

    /// <summary>The builds of <paramref name="organizationId"/> to leave alone.</summary>
    public int[] For(int organizationId)
    {
        lock (_lock)
        {
            return _byOrganization.TryGetValue(organizationId, out var ids) ? [.. ids] : [];
        }
    }

    public void Add(int organizationId, int buildId)
    {
        lock (_lock)
        {
            if (!_byOrganization.TryGetValue(organizationId, out var ids))
            {
                _byOrganization[organizationId] = ids = [];
            }
            ids.Add(buildId);
        }
    }
}
