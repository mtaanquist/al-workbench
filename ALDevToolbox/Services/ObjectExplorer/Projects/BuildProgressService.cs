using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// How far along a queued or running build is, for the lists that show a pipeline's or a
/// repository's newest build (#1939): its place in the build line while it waits, and how
/// long it has run against how long the pipeline's builds usually take once it runs. The
/// build's own page follows its log instead.
/// </summary>
public sealed class BuildProgressService
{
    /// <summary>How many of a pipeline's newest successful builds the usual duration is taken from.</summary>
    internal const int UsualDurationSample = 5;

    private readonly AppDbContext _db;
    private readonly ProjectAccess _access;
    private readonly ProjectBuildQueue _queue;

    public BuildProgressService(AppDbContext db, ProjectAccess access, ProjectBuildQueue queue)
    {
        _db = db;
        _access = access;
        _queue = queue;
    }

    /// <summary>
    /// The progress of each of <paramref name="buildIds"/> that is queued or running, keyed
    /// by build id. A finished build, one on a solution the viewer can't see, and a build row
    /// whose job was lost are left out, so a caller shows its own status for those. The
    /// "running" test is the one the Build button uses
    /// (<see cref="ProjectBuildImporter.BlocksManualBuild"/>), which keeps a lost build from
    /// reading as running forever.
    /// </summary>
    public async Task<Dictionary<int, BuildProgress>> GetAsync(IReadOnlyCollection<int> buildIds, CancellationToken ct = default)
    {
        if (buildIds.Count == 0) return [];

        var snapshot = await _access.GetSnapshotAsync(ct);
        var visible = ProjectAccess.VisibleProjectPredicate(snapshot);
        var running = await _db.OeProjectBuilds.AsNoTracking()
            .Where(b => buildIds.Contains(b.Id))
            .Where(ProjectBuildImporter.BlocksManualBuild)
            .Where(b => _db.OeProjects.Where(visible).Any(p => p.Id == b.ProjectId))
            .Select(b => new { b.Id, b.Status, b.ReleaseId, b.PipelineId, b.StartedAt, b.BuildingStartedAt })
            .ToListAsync(ct);
        if (running.Count == 0) return [];

        var pipelineIds = running.Where(b => b.PipelineId is not null).Select(b => b.PipelineId!.Value).Distinct().ToList();
        var usual = await UsualDurationsAsync(pipelineIds, ct);
        var positions = running.Any(b => b.Status == ProjectBuildStatus.Queued) ? _queue.WaitingPositions() : [];

        return running.ToDictionary(b => b.Id, b => new BuildProgress(
            b.Id,
            b.Status,
            b.StartedAt,
            b.Status == ProjectBuildStatus.Building ? b.BuildingStartedAt : null,
            b.Status == ProjectBuildStatus.Queued && b.ReleaseId is { } releaseId && positions.TryGetValue(releaseId, out var ahead) ? ahead : null,
            b.PipelineId is { } pipelineId && usual.TryGetValue(pipelineId, out var u) ? u : null));
    }

    /// <summary>
    /// The median running time of each pipeline's newest successful builds against the current
    /// version, from when a worker took them to when they finished. Builds from before that
    /// start was recorded apart (#1137) are left out, since theirs include the wait, and so are
    /// pull request checks, which are not the branch build being estimated.
    /// </summary>
    private async Task<Dictionary<int, TimeSpan>> UsualDurationsAsync(List<int> pipelineIds, CancellationToken ct)
    {
        if (pipelineIds.Count == 0) return [];
        // One lateral subquery per pipeline, so a pipeline with thousands of builds reads five.
        var recent = await _db.OePipelines.AsNoTracking()
            .Where(p => pipelineIds.Contains(p.Id))
            .Select(p => new
            {
                PipelineId = p.Id,
                Runs = p.Builds
                    .Where(b => b.Status == ProjectBuildStatus.Ready && b.BcTarget == ProjectBuildTarget.Current
                        && b.Trigger != ProjectBuildTrigger.PullRequest
                        && b.BuildingStartedAt != null && b.FinishedAt != null)
                    .OrderByDescending(b => b.FinishedAt)
                    .Take(UsualDurationSample)
                    .Select(b => new { Start = b.BuildingStartedAt!.Value, End = b.FinishedAt!.Value })
                    .ToList(),
            })
            .ToListAsync(ct);
        return recent
            .Select(r => (r.PipelineId, Usual: Median(r.Runs.Select(x => x.End - x.Start))))
            .Where(r => r.Usual > TimeSpan.Zero)
            .ToDictionary(r => r.PipelineId, r => r.Usual);
    }

    private static TimeSpan Median(IEnumerable<TimeSpan> spans)
    {
        var sorted = spans.Where(s => s > TimeSpan.Zero).Order().ToList();
        if (sorted.Count == 0) return TimeSpan.Zero;
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}

/// <summary>Where one queued or running build stands. See <see cref="BuildProgressService"/>.</summary>
/// <param name="Status"><c>queued</c> or <c>building</c>.</param>
/// <param name="QueuedAt">When the build was asked for.</param>
/// <param name="RunningSince">When a worker took it; null while it waits.</param>
/// <param name="WaitingAhead">
/// Builds a worker will start before this one, across the whole machine; null while it runs,
/// or when the line doesn't hold it (a restart is putting it back).
/// </param>
/// <param name="UsualDuration">
/// How long the pipeline's recent successful builds ran; null when it has none to go by.
/// </param>
public sealed record BuildProgress(
    int BuildId,
    string Status,
    DateTime QueuedAt,
    DateTime? RunningSince,
    int? WaitingAhead,
    TimeSpan? UsualDuration)
{
    /// <summary>
    /// How far a running build is through its usual duration, from 0 to 0.95 so the bar never
    /// claims a build is done before it is; null while it waits or with no usual duration.
    /// </summary>
    public double? Fraction(DateTime now) =>
        RunningSince is { } since && UsualDuration is { TotalSeconds: > 0 } usual
            ? Math.Clamp((now - since) / usual, 0, 0.95)
            : null;
}
