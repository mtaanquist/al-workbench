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
/// so the work is done a few builds at a time, by the import worker after each
/// pull-request build has reported its check run: an organisation that still builds
/// pull requests works through its backlog, and one that does not keeps what it
/// has. Each build is cleared with the same module delete and blob reclaim a retry
/// uses (<see cref="ReleaseManagementService.ClearIngestedDataAsync"/>).
/// </para>
/// </summary>
public sealed class PullRequestBuildCleanup
{
    /// <summary>Earlier builds cleared per call: enough to drain a backlog, small enough not to hold a build slot.</summary>
    internal const int BatchSize = 3;

    private readonly AppDbContext _db;
    private readonly ReleaseManagementService _releases;
    private readonly ILogger<PullRequestBuildCleanup> _logger;

    public PullRequestBuildCleanup(
        AppDbContext db,
        ReleaseManagementService releases,
        ILogger<PullRequestBuildCleanup> logger)
    {
        _db = db;
        _releases = releases;
        _logger = logger;
    }

    /// <summary>
    /// Clears up to <see cref="BatchSize"/> finished pull-request builds of the acting
    /// organisation that still hold <c>.app</c> files or indexed objects, oldest first,
    /// and answers how many it cleared. Best-effort: it runs after a build is done, so
    /// a failure is logged and the rest waits for the next call.
    /// </summary>
    public async Task<int> ClearStoredDataAsync(CancellationToken ct = default)
    {
        var cleared = 0;
        try
        {
            // Finished only: a build still running owns its release, and a release
            // mid-ingest belongs to a job from before this change that a restart resumed.
            var candidates = await _db.OeProjectBuilds.AsNoTracking()
                .Where(b => b.Trigger == ProjectBuildTrigger.PullRequest
                            && (b.Status == ProjectBuildStatus.Ready || b.Status == ProjectBuildStatus.Failed)
                            && (b.Release == null || b.Release.Status != "ingesting")
                            && (b.Artifacts.Any()
                                || (b.ReleaseId != null && _db.OeModules.Any(m => m.ReleaseId == b.ReleaseId))))
                .OrderBy(b => b.Id)
                .Take(BatchSize)
                .Select(b => new { b.Id, b.ReleaseId })
                .ToListAsync(ct);

            foreach (var build in candidates)
            {
                // Rows that point at an artifact (a deployment's record of what it
                // sent, another build's dependency) keep their own copy of the name
                // and version and only lose the link; the stored source goes with it.
                var artifacts = await _db.OeProjectBuildArtifacts
                    .Where(a => a.ProjectBuildId == build.Id)
                    .ExecuteDeleteAsync(ct);

                if (build.ReleaseId is { } releaseId)
                {
                    await _releases.ClearIngestedDataAsync(releaseId, ct);
                    // Holding no files is what takes the release out of the Object
                    // Explorer's pickers, as for a preview check (#1140).
                    await _db.OeReleases
                        .Where(r => r.Id == releaseId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(r => r.SourceFileCount, 0)
                            .SetProperty(r => r.SourceContentLength, 0L), ct);
                }

                cleared++;
                _logger.LogInformation(
                    "Cleared what pull-request build {BuildId} stored: {Artifacts} .app file(s) and the objects of release {ReleaseId}.",
                    build.Id, artifacts, build.ReleaseId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Clearing what earlier pull-request builds stored failed after {Cleared} build(s).", cleared);
        }
        return cleared;
    }
}
