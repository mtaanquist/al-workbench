using ALDevToolbox.Data;
using Microsoft.EntityFrameworkCore;
using ALDevToolbox.Services.Organizations;

namespace ALDevToolbox.Services.GitHub;

/// <summary>The kinds of pull request the workbench opens itself and can merge on its own (#1938).</summary>
public enum WorkbenchPullRequestKind
{
    /// <summary>Not one the workbench opened, or not one it merges.</summary>
    None,

    /// <summary>A Business Central version update, from <see cref="DependencyDriftService.BranchPrefix"/>.</summary>
    VersionUpdate,

    /// <summary>"Update workspace files", from <see cref="RepositoryFilesService.Branch"/>.</summary>
    WorkspaceFiles,
}

/// <summary>What <see cref="WorkbenchPullRequestMergeService.TryMergeAsync"/> did, and if nothing, why.</summary>
public enum WorkbenchMergeOutcome
{
    Merged,
    NotWorkbenchPullRequest,
    TurnedOff,
    NotConnected,
    NotOpen,
    HeadMoved,
    Conflicts,
    StillWorkingOut,
    OtherChecksNotPassed,
    Refused,
}

/// <summary>Whether the organisation lets the workbench merge each kind of its own pull requests.</summary>
public sealed record WorkbenchAutoMergeSettings(bool VersionUpdates, bool WorkspaceFiles);

/// <summary>
/// Merges a pull request the workbench opened itself once the workbench's own build of
/// it is green, when the organisation has turned that on (#1938). It is GitHub's own
/// auto-merge without the ruleset: nothing waits on GitHub, the build is what decides.
///
/// <para>Called by the release-import worker straight after it completes a green
/// pull-request build's check run. Every condition is checked again against GitHub at
/// that moment, and anything short of a clean yes leaves the pull request open for a
/// person: a conflict, a check of somebody else's that failed or is still running, a
/// branch rule that blocks it, or a commit pushed after the build. The merge itself
/// names the head commit that was built, so GitHub refuses it if the branch moved in
/// between.</para>
///
/// <para>Only two branches qualify, and only from the repository itself, never a fork:
/// <see cref="DependencyDriftService.BranchPrefix"/> (and only when the workbench recorded
/// opening that pull request) and <see cref="RepositoryFilesService.Branch"/>. Merging
/// is done on the installation token: it is the app's act, not any one person's.</para>
/// </summary>
public sealed class WorkbenchPullRequestMergeService
{
    /// <summary>Check conclusions that let a merge go ahead. <c>neutral</c> and <c>skipped</c> say nothing against the code.</summary>
    private static readonly HashSet<string> PassingConclusions = new(StringComparer.Ordinal)
    {
        "success", "neutral", "skipped",
    };

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly GitHubAppClient _github;
    private readonly OrganizationConfigService _config;
    private readonly ILogger<WorkbenchPullRequestMergeService> _logger;

    public WorkbenchPullRequestMergeService(
        AppDbContext db,
        IOrganizationContext orgContext,
        GitHubAppClient github,
        OrganizationConfigService config,
        ILogger<WorkbenchPullRequestMergeService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _github = github;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// How long to wait between asks while GitHub is still working out whether the pull
    /// request merges cleanly, and how many asks. A test sets the wait to zero.
    /// </summary>
    internal TimeSpan MergeablePollDelay { get; set; } = TimeSpan.FromSeconds(3);

    internal const int MergeablePollAttempts = 5;

    /// <summary>Which kind of workbench pull request a branch name is, if any.</summary>
    public static WorkbenchPullRequestKind Classify(string headRef)
    {
        if (string.Equals(headRef, RepositoryFilesService.Branch, StringComparison.Ordinal))
        {
            return WorkbenchPullRequestKind.WorkspaceFiles;
        }
        return headRef.StartsWith(DependencyDriftService.BranchPrefix, StringComparison.Ordinal)
            ? WorkbenchPullRequestKind.VersionUpdate
            : WorkbenchPullRequestKind.None;
    }

    /// <summary>The current organisation's choices. Both off for an organisation that never chose.</summary>
    public async Task<WorkbenchAutoMergeSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        var orgId = _orgContext.CurrentOrganizationId;
        if (orgId is null) return new WorkbenchAutoMergeSettings(false, false);
        var row = await _db.OrganizationSettings.AsNoTracking()
            .Where(s => s.OrganizationId == orgId.Value)
            .Select(s => new WorkbenchAutoMergeSettings(s.AutoMergeVersionUpdates, s.AutoMergeWorkspaceFiles))
            .FirstOrDefaultAsync(ct);
        return row ?? new WorkbenchAutoMergeSettings(false, false);
    }

    /// <summary>
    /// Saves the current organisation's choices. Audited through the interceptor like the
    /// other settings columns. Needs an authenticated request.
    /// </summary>
    public async Task SaveSettingsAsync(WorkbenchAutoMergeSettings settings, CancellationToken ct = default)
    {
        var orgId = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; service mutation called outside an authenticated request.");
        var row = await _db.OrganizationSettings.FirstOrDefaultAsync(s => s.OrganizationId == orgId, ct);
        if (row is null)
        {
            row = new Domain.Entities.OrganizationSettings { OrganizationId = orgId };
            _db.OrganizationSettings.Add(row);
        }
        if (row.AutoMergeVersionUpdates == settings.VersionUpdates && row.AutoMergeWorkspaceFiles == settings.WorkspaceFiles)
        {
            return;
        }
        row.AutoMergeVersionUpdates = settings.VersionUpdates;
        row.AutoMergeWorkspaceFiles = settings.WorkspaceFiles;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _config.InvalidateCache(orgId);
        _logger.LogInformation(
            "Org {OrgId} set auto-merge of version updates = {VersionUpdates}, workspace files = {WorkspaceFiles}.",
            orgId, settings.VersionUpdates, settings.WorkspaceFiles);
    }

    /// <summary>
    /// Merges pull request <paramref name="number"/> of <paramref name="repositoryFullName"/>
    /// when it is one the workbench opened, the organisation lets it, and everything on
    /// GitHub agrees; the caller has already established that the workbench's build of
    /// <paramref name="headSha"/> passed. Never throws for GitHub's refusals: a pull
    /// request that is not merged simply stays open, and the reason is logged.
    /// </summary>
    public async Task<WorkbenchMergeOutcome> TryMergeAsync(
        long installationId, string repositoryFullName, int number, string headSha, CancellationToken ct = default)
    {
        var parts = repositoryFullName.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return WorkbenchMergeOutcome.NotWorkbenchPullRequest;
        var (owner, repo) = (parts[0], parts[1]);

        var settings = await GetSettingsAsync(ct);
        if (!settings.VersionUpdates && !settings.WorkspaceFiles) return WorkbenchMergeOutcome.TurnedOff;

        try
        {
            var token = await _github.GetInstallationTokenAsync(installationId, ct);

            var state = await _github.GetPullRequestMergeStateAsync(token, owner, repo, number, ct);
            if (state is null || !state.IsOpen) return WorkbenchMergeOutcome.NotOpen;

            var kind = Classify(state.HeadRef);
            // A fork can name its branch anything; only the repository's own branch is ours.
            if (kind == WorkbenchPullRequestKind.None
                || !string.Equals(state.HeadRepositoryFullName, repositoryFullName, StringComparison.OrdinalIgnoreCase))
            {
                return WorkbenchMergeOutcome.NotWorkbenchPullRequest;
            }
            var allowed = kind == WorkbenchPullRequestKind.VersionUpdate ? settings.VersionUpdates : settings.WorkspaceFiles;
            if (!allowed) return WorkbenchMergeOutcome.TurnedOff;

            // A version update counts only if the workbench recorded opening it. A branch a
            // person happened to name the same way is theirs to merge.
            if (kind == WorkbenchPullRequestKind.VersionUpdate)
            {
                var key = repositoryFullName.ToLowerInvariant();
                var recorded = await _db.GitHubUpdatePullRequests.AsNoTracking()
                    .AnyAsync(p => p.Repository == key && p.PullRequestNumber == number, ct);
                if (!recorded) return WorkbenchMergeOutcome.NotWorkbenchPullRequest;
            }

            if (!string.Equals(state.HeadSha, headSha, StringComparison.OrdinalIgnoreCase))
            {
                return Skip(WorkbenchMergeOutcome.HeadMoved, repositoryFullName, number, "a newer commit was pushed after the build");
            }

            // GitHub works out "mergeable" in the background after each push, so it can
            // still be unknown when the build finishes.
            for (var attempt = 1; state.Mergeable is null && attempt < MergeablePollAttempts; attempt++)
            {
                if (MergeablePollDelay > TimeSpan.Zero) await Task.Delay(MergeablePollDelay, ct);
                state = await _github.GetPullRequestMergeStateAsync(token, owner, repo, number, ct);
                if (state is null || !state.IsOpen) return WorkbenchMergeOutcome.NotOpen;
            }
            if (state.Mergeable is null)
            {
                return Skip(WorkbenchMergeOutcome.StillWorkingOut, repositoryFullName, number, "GitHub had not yet worked out whether it merges cleanly");
            }
            if (state.Mergeable == false || state.MergeableState == "dirty")
            {
                return Skip(WorkbenchMergeOutcome.Conflicts, repositoryFullName, number, "it has conflicts");
            }

            // Every other check on the commit has to have finished and passed: the
            // workbench's build is one opinion, a repository's own workflows are others.
            var runs = await _github.ListCheckRunsAsync(token, owner, repo, headSha, ct);
            var notPassed = runs
                .Where(r => r.Status != "completed" || r.Conclusion is null || !PassingConclusions.Contains(r.Conclusion))
                .Select(r => r.Name)
                .ToList();
            var combined = await _github.GetCombinedStatusAsync(token, owner, repo, headSha, ct);
            if (combined is not null && combined != "success") notPassed.Add("commit status");
            if (notPassed.Count > 0)
            {
                return Skip(WorkbenchMergeOutcome.OtherChecksNotPassed, repositoryFullName, number,
                    $"these checks have not passed: {string.Join(", ", notPassed)}");
            }

            var methods = await _github.GetMergeMethodsAsync(token, owner, repo, ct);
            var method = methods.Squash ? "squash" : methods.MergeCommit ? "merge" : "rebase";
            var refusal = await _github.MergePullRequestAsync(token, owner, repo, number, headSha, method, ct);
            if (refusal is not null)
            {
                return Skip(WorkbenchMergeOutcome.Refused, repositoryFullName, number, $"GitHub refused the merge: {refusal}");
            }

            _logger.LogInformation(
                "Merged the workbench's pull request #{PullRequestNumber} on {Repository} ({Kind}) after a green build of {HeadSha}.",
                number, repositoryFullName, kind, headSha);
            return WorkbenchMergeOutcome.Merged;
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex,
                "Could not merge pull request #{PullRequestNumber} on {Repository}; it stays open.", number, repositoryFullName);
            return WorkbenchMergeOutcome.Refused;
        }
    }

    private WorkbenchMergeOutcome Skip(WorkbenchMergeOutcome outcome, string repository, int number, string reason)
    {
        _logger.LogInformation(
            "Left the workbench's pull request #{PullRequestNumber} on {Repository} open: {Reason}.", number, repository, reason);
        return outcome;
    }
}
