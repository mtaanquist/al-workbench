using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.GitHub;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// Which pipelines a GitHub push should build, and the pause a pipeline shows when
/// one could not start. The builds themselves are started by
/// <see cref="GitHubPullRequestBuildWorker"/>, one per pipeline, as the person who
/// turned building on push on, through <see cref="ProjectBuildImporter.StartPushBuildAsync"/>.
/// Runs under the organisation the worker resolved from the installation, so every
/// read here goes through that organisation's ordinary query filter. See
/// <c>.design/github-integration-phase2.md</c>, "Building on push" (#1079).
/// </summary>
public sealed class PushBuildService
{
    private readonly AppDbContext _db;
    private readonly AutomationPauseService? _pauses;

    /// <param name="pauses">
    /// Pauses everything a person turned on when a push finds them gone (#1990). Optional
    /// so a reader of what is due can be built from a context alone.
    /// </param>
    public PushBuildService(AppDbContext db, AutomationPauseService? pauses = null)
    {
        _db = db;
        _pauses = pauses;
    }

    /// <summary>
    /// Whether a push is one that builds at all. A deleted branch has nothing to
    /// build, and a forced push rewrote the branch's history, so building it would
    /// record a "change" that may be the removal of others' work; both leave the
    /// pipeline to a person.
    /// </summary>
    public static bool IsBuildable(GitHubPushJob push) =>
        !push.Deleted && !push.Forced && push.HeadSha.Length > 0 && push.HeadSha.Any(c => c != '0');

    /// <summary>
    /// The pipelines in the current organisation that build on push and watch the
    /// branch <paramref name="push"/> moved, each with the solution repository that
    /// was pushed to and the person the build runs as. A pipeline whose person is gone
    /// comes back with <see cref="PushBuildDue.Blocked"/> saying so. A pipeline that
    /// already has a build on push of this exact commit is left out, so GitHub
    /// redelivering a push does not build it twice, and so is every pipeline when a
    /// newer push to the branch has already been recorded.
    ///
    /// <para>A push that changed no extension is left out for a pipeline that already has
    /// a build, queued or finished and not failed, of the commit the push started from:
    /// building it would compile the same apps again and prepare a deployment of nothing
    /// new. Documentation alone (<see cref="GitHubPushJob.DocumentationOnly"/>) is answered
    /// here; anything else is answered by <paramref name="changesExtensions"/>
    /// (<see cref="GitHub.ExtensionChangeDetector"/>), which asks GitHub and so is called
    /// at most once, and only when some pipeline could skip. Without it, only documentation skips. Asking whether that commit was
    /// built, rather than whether the push merely followed the last one recorded, is what
    /// keeps code from going unbuilt when the push before it was forced, refused, missed,
    /// still in flight, or pushed before building on push was turned on.</para>
    ///
    /// <para>When the commit the push started from was never built, because that push was
    /// skipped itself or several merges landed one after another, the pipeline's newest
    /// build that did not fail stands in for it: <paramref name="changesExtensionsSince"/>
    /// is asked whether anything a build compiles changed between that build's commit and
    /// this one, once per distinct commit. Without it such a push is always built.</para>
    /// </summary>
    public async Task<List<PushBuildDue>> ListDueAsync(
        GitHubPushJob push, CancellationToken ct = default, Func<CancellationToken, Task<bool>>? changesExtensions = null,
        Func<string, CancellationToken, Task<bool>>? changesExtensionsSince = null)
    {
        if (!IsBuildable(push)) return [];

        var repositories = await GitHubRepositoryMatch.TrackingRepositoriesAsync(_db, push.CloneUrl, ct);
        if (repositories.Count == 0) return [];
        var repositoryByProject = repositories
            .GroupBy(r => r.ProjectId)
            .ToDictionary(g => g.Key, g => g.First().RepositoryId);

        // A push that arrives after a newer one to the same branch (GitHub does not
        // promise order, and a redelivery carries the original push) is not built: the
        // newer push already queued its build, or moved a waiting one onto its commit,
        // and building the older commit after it would leave the branch's newest build
        // holding older code.
        var repositoryIds = repositoryByProject.Values.ToList();
        var superseded = await _db.OeRepositoryBranchHeads.AsNoTracking()
            .Where(h => repositoryIds.Contains(h.ProjectRepositoryId)
                        && h.Branch == push.Branch
                        && h.PushedAt > push.PushedAt)
            .Select(h => h.ProjectRepositoryId)
            .ToListAsync(ct);
        foreach (var project in repositoryByProject.Where(r => superseded.Contains(r.Value)).Select(r => r.Key).ToList())
        {
            repositoryByProject.Remove(project);
        }
        if (repositoryByProject.Count == 0) return [];
        var projectIds = repositoryByProject.Keys.ToList();

        // A pipeline with no branch builds each repository's default branch, which
        // GitHub names on every push.
        var isDefault = push.DefaultBranch.Length > 0
                        && string.Equals(push.Branch, push.DefaultBranch, StringComparison.Ordinal);
        // A build refused at pickup for a reason outside itself (someone took the automatic
        // builds over, the person left) never built the commit, so it does not count as
        // having built it: a redelivery of that push builds it as the current run-as
        // person (#1551).
        var refusals = ProjectBuildService.AutomationRefusals.ToList();
        var pipelines = await _db.OePipelines.AsNoTracking()
            .Where(p => p.BuildOnPush && p.DeletedAt == null && p.DisabledAt == null && p.Project!.DeletedAt == null
                        && projectIds.Contains(p.ProjectId)
                        && (p.Branch == push.Branch || (isDefault && p.Branch == null)))
            .Select(p => new
            {
                p.Id,
                p.ProjectId,
                p.BuildOnPushByUserId,
                OwnerActive = p.BuildOnPushByUser != null && p.BuildOnPushByUser.Status == UserStatus.Active,
                AlreadyBuilt = p.Builds.Any(b => b.Trigger == ProjectBuildTrigger.Push && b.HeadSha == push.HeadSha
                    && !(b.Status == ProjectBuildStatus.Failed && b.FailureMessage != null && refusals.Contains(b.FailureMessage))),
                BeforeBuilt = p.Builds.Any(b =>
                    b.BcTarget == ProjectBuildTarget.Current
                    && b.Status != ProjectBuildStatus.Failed
                    && ((b.HeadSha == push.BeforeSha && b.HeadRepositoryId != null && repositoryIds.Contains(b.HeadRepositoryId.Value))
                        || b.RepoCommits.Any(c => c.CommitHash == push.BeforeSha
                                                  && c.ProjectRepositoryId != null
                                                  && repositoryIds.Contains(c.ProjectRepositoryId.Value)))),
            })
            .OrderBy(p => p.Id)
            .ToListAsync(ct);

        var due = pipelines.Where(p => !p.AlreadyBuilt).ToList();

        // Whether the push's own files change an extension: false for documentation alone,
        // null when there is no one to ask. Asked of GitHub at most once.
        bool? ownAnswer = null;
        async Task<bool?> PushChangesExtensionsAsync()
        {
            if (push.DocumentationOnly) return false;
            if (changesExtensions is null) return null;
            return ownAnswer ??= await changesExtensions(ct);
        }

        var unchanged = due.Any(p => p.BeforeBuilt) && await PushChangesExtensionsAsync() == false;
        var skipped = due.Where(p => unchanged && p.BeforeBuilt).Select(p => p.Id).ToHashSet();

        // The rest started from a commit no build of theirs covers. Their newest build that
        // did not fail may still cover everything since: a run of merges that each changed
        // no extension must not build the second one just because the first was skipped.
        // A push whose own files change an extension builds whatever came before it.
        var uncovered = due.Where(p => !p.BeforeBuilt)
            .ToDictionary(p => p.Id, p => repositoryByProject[p.ProjectId]);
        var lastBuilt = uncovered.Count > 0 && changesExtensionsSince is not null
            ? await LastBuiltCommitsAsync(uncovered, ct)
            : [];
        if (lastBuilt.Count > 0 && await PushChangesExtensionsAsync() != true)
        {
            foreach (var group in lastBuilt.GroupBy(b => b.Value, StringComparer.Ordinal))
            {
                if (group.Key == push.HeadSha || !await changesExtensionsSince!(group.Key, ct))
                {
                    skipped.UnionWith(group.Select(b => b.Key));
                }
            }
        }

        return due
            .Where(p => !skipped.Contains(p.Id))
            .Select(p => p.BuildOnPushByUserId is { } userId && p.OwnerActive
                ? new PushBuildDue(p.Id, repositoryByProject[p.ProjectId], userId, null)
                : new PushBuildDue(p.Id, repositoryByProject[p.ProjectId], null, AutomatedBuilds.NoOwnerMessage))
            .ToList();
    }

    /// <summary>
    /// For each pipeline in <paramref name="repositoryByPipeline"/>, the commit of its pushed repository its
    /// newest build against the current BC version that did not fail was (or will be)
    /// built from. A pipeline with no such build, or whose newest one has not recorded a
    /// commit of this repository yet, is left out, and so is always built.
    /// </summary>
    private async Task<Dictionary<int, string>> LastBuiltCommitsAsync(
        Dictionary<int, int> repositoryByPipeline, CancellationToken ct)
    {
        var found = new Dictionary<int, string>();
        foreach (var (pipelineId, repositoryId) in repositoryByPipeline)
        {
            var newest = await _db.OeProjectBuilds.AsNoTracking()
                .Where(b => b.PipelineId == pipelineId
                            && b.BcTarget == ProjectBuildTarget.Current
                            && b.Status != ProjectBuildStatus.Failed)
                .OrderByDescending(b => b.Id)
                .Select(b => new
                {
                    b.HeadSha,
                    OnRepository = b.HeadRepositoryId == repositoryId,
                    Pinned = b.RepoCommits
                        .Where(c => c.ProjectRepositoryId == repositoryId)
                        .Select(c => c.CommitHash)
                        .FirstOrDefault(),
                })
                .FirstOrDefaultAsync(ct);
            var sha = newest switch
            {
                { OnRepository: true, HeadSha: { Length: > 0 } head } => head,
                { Pinned: { Length: > 0 } pinned } => pinned,
                _ => null,
            };
            if (sha is not null) found[pipelineId] = sha;
        }
        return found;
    }

    /// <summary>
    /// Records why <paramref name="pipelineId"/>'s last push could not start a build,
    /// or clears it with null. Writes only when the value changes.
    /// </summary>
    public async Task SetBlockedAsync(int pipelineId, string? reason, CancellationToken ct = default)
    {
        // The person behind it is gone: that pauses everything they turned on, with one
        // reason naming them, instead of this pipeline alone.
        if (_pauses is not null && await _pauses.PauseIfDepartedAsync(AutomationRef.BuildOnPush(pipelineId), reason, ct)) return;
        await AutomatedBuilds.SetBlockedAsync(_db, pipelineId, PipelineAutomation.BuildOnPush, reason, ct);
    }
}

/// <summary>
/// One pipeline a push should build: the solution repository pushed to, and the
/// person the build runs as, or why it cannot start.
/// </summary>
public sealed record PushBuildDue(int PipelineId, int RepositoryId, int? UserId, string? Blocked);
