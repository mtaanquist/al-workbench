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
    NotWorkbenchCommit,
    NotTargetingDefaultBranch,
    Blocked,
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
/// branch rule GitHub says is not met yet (other than a required review, which the
/// workbench merges past for its own commits), or a commit pushed after the build. The merge itself
/// names the head commit that was built, so GitHub refuses it if the branch moved in
/// between.</para>
///
/// <para>Only two kinds of branch qualify, and only from the repository itself, never a fork:
/// <see cref="DependencyDriftService.BranchPrefix"/> and <see cref="RepositoryFilesService.Branch"/> (or its <c>-2</c>, <c>-3</c>... successors),
/// and only at a commit the workbench pushed itself on top of nothing but its own
/// (<see cref="Domain.Entities.GitHubWorkbenchBranchHead"/>). Merging is done on the
/// installation token, and a ruleset may let the app past required reviews, so that record
/// is what stops somebody's own commits riding in on the workbench's pull request.
/// <see cref="WorkbenchPullRequestMergeScheduler"/> asks again every few minutes for a pull
/// request left open because a check was still running.</para>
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

    /// <summary>Whether the current attempt logs a pull request left open at Debug. See <see cref="TryMergeAsync"/>.</summary>
    private bool _quiet;

    /// <summary>
    /// Why the last <see cref="TryMergeAsync"/> left its pull request open, in words, or null
    /// when it merged or had nothing to say. <see cref="WorkbenchPullRequestMergeScheduler"/>
    /// logs it whenever it changes, since the sweep's own attempts log at Debug.
    /// </summary>
    public string? LastSkipReason { get; private set; }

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

    /// <summary>
    /// Records a commit the workbench pushed to one of its own pull-request branches, so a
    /// later merge can tell its work from anybody else's (#1938). Called by the two places
    /// that push them. <paramref name="fromDefaultBranch"/> is true when the branch was just
    /// created from the default branch; otherwise the commit is trusted only if it was built
    /// on the commit recorded here before, so a commit somebody else slipped in underneath
    /// keeps the branch untrusted until a fresh branch replaces it.
    /// </summary>
    public static async Task RecordPushAsync(
        AppDbContext db, int organizationId, string repositoryFullName, string branch, int pullRequestNumber,
        string parentSha, string headSha, bool fromDefaultBranch, DateTime nowUtc, CancellationToken ct)
    {
        var key = repositoryFullName.ToLowerInvariant();
        var row = await db.GitHubWorkbenchBranchHeads
            .FirstOrDefaultAsync(h => h.Repository == key && h.Branch == branch, ct);
        var trusted = fromDefaultBranch
            || (row is { Trusted: true } && string.Equals(row.HeadSha, parentSha, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            row = new Domain.Entities.GitHubWorkbenchBranchHead
            {
                OrganizationId = organizationId,
                Repository = key,
                Branch = branch,
            };
            db.GitHubWorkbenchBranchHeads.Add(row);
        }
        row.PullRequestNumber = pullRequestNumber;
        row.HeadSha = headSha;
        row.Trusted = trusted;
        row.UpdatedAt = nowUtc;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Which kind of workbench pull request a branch name is, if any.</summary>
    /// <remarks>
    /// The workspace files branch is <see cref="RepositoryFilesService.Branch"/> or, when that
    /// name was still taken, the same name with <c>-2</c>, <c>-3</c>... on the end (see
    /// <c>RepositoryFilesService.ChooseBranchAsync</c>). Anything else after it is somebody's.
    /// </remarks>
    public static WorkbenchPullRequestKind Classify(string headRef)
    {
        if (string.Equals(headRef, RepositoryFilesService.Branch, StringComparison.Ordinal)
            || IsNumberedWorkspaceFilesBranch(headRef))
        {
            return WorkbenchPullRequestKind.WorkspaceFiles;
        }
        return headRef.StartsWith(DependencyDriftService.BranchPrefix, StringComparison.Ordinal)
            ? WorkbenchPullRequestKind.VersionUpdate
            : WorkbenchPullRequestKind.None;
    }

    private static bool IsNumberedWorkspaceFilesBranch(string headRef)
    {
        var prefix = RepositoryFilesService.Branch + "-";
        if (!headRef.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var suffix = headRef.AsSpan(prefix.Length);
        if (suffix.IsEmpty || suffix[0] == '0') return false;
        foreach (var c in suffix)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return true;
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
    /// GitHub agrees. Never throws for GitHub's refusals: a pull request that is not merged
    /// simply stays open, and the reason is logged.
    /// </summary>
    /// <param name="fromSweep">
    /// False when called straight after the workbench's own build of <paramref name="headSha"/>
    /// passed. True from <see cref="WorkbenchPullRequestMergeScheduler"/>, which has no build
    /// in hand: then the workbench's own check run on the commit has to be there and green,
    /// and a pull request left open is logged at Debug, since it asks again every few minutes.
    /// </param>
    public async Task<WorkbenchMergeOutcome> TryMergeAsync(
        long installationId, string repositoryFullName, int number, string headSha, CancellationToken ct = default,
        bool fromSweep = false)
    {
        _quiet = fromSweep;
        LastSkipReason = null;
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
            if (!allowed)
            {
                return Skip(WorkbenchMergeOutcome.TurnedOff, repositoryFullName, number,
                    kind == WorkbenchPullRequestKind.VersionUpdate
                        ? "merging version update pull requests is turned off"
                        : "merging workspace files pull requests is turned off");
            }

            // Only commits the workbench pushed itself: anyone who can push to the branch
            // could otherwise get their own commits merged past the repository's reviews,
            // since the merge goes through the app.
            var key = repositoryFullName.ToLowerInvariant();
            var recorded = await _db.GitHubWorkbenchBranchHeads.AsNoTracking()
                .FirstOrDefaultAsync(h => h.Repository == key && h.Branch == state.HeadRef, ct);
            if (recorded is not { Trusted: true } || recorded.PullRequestNumber != number
                || !string.Equals(recorded.HeadSha, headSha, StringComparison.OrdinalIgnoreCase))
            {
                return Skip(WorkbenchMergeOutcome.NotWorkbenchCommit, repositoryFullName, number,
                    "the commit was not pushed by the workbench, or somebody else pushed to the branch");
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
            var settingsOnGitHub = await _github.GetMergeMethodsAsync(token, owner, repo, ct);
            if (!string.Equals(state.BaseRef, settingsOnGitHub.DefaultBranch, StringComparison.Ordinal))
            {
                return Skip(WorkbenchMergeOutcome.NotTargetingDefaultBranch, repositoryFullName, number,
                    $"it targets {state.BaseRef}, not the default branch");
            }

            // Every check on the commit has to have finished and passed: the workbench's
            // build is one opinion, a repository's own workflows are others.
            var checks = await _github.ListCheckRunsAsync(token, owner, repo, headSha, ct);
            var notPassed = checks.Runs
                .Where(r => r.Status != "completed" || r.Conclusion is null || !PassingConclusions.Contains(r.Conclusion))
                .Select(r => r.Name)
                .ToList();
            if (checks.TotalCount > checks.Runs.Count) notPassed.Add($"{checks.TotalCount - checks.Runs.Count} more not read");
            if (fromSweep && !checks.Runs.Any(r => r.Name.StartsWith(GitHubCheckRunService.BuildCheckName, StringComparison.Ordinal)
                    && r.Conclusion == GitHubCheckConclusion.Success))
            {
                notPassed.Add("the workbench's own build");
            }
            var combined = await _github.GetCombinedStatusAsync(token, owner, repo, headSha, ct);
            if (combined is not null && combined != "success") notPassed.Add("commit status");
            if (notPassed.Count > 0)
            {
                return Skip(WorkbenchMergeOutcome.OtherChecksNotPassed, repositoryFullName, number,
                    $"these checks have not passed: {string.Join(", ", notPassed)}");
            }

            // GitHub says "blocked" for a required review as well as for a required check.
            // The app may be on the ruleset's bypass list, but only a missing review is
            // let past, and only for the workbench's own commits: a required check that
            // is missing, or any rule not understood here, leaves the pull request open.
            if (state.MergeableState == "blocked"
                && await WhyBlockedAsync(token, owner, repo, state.BaseRef, headSha, checks, ct) is { } blockedBy)
            {
                return Skip(WorkbenchMergeOutcome.Blocked, repositoryFullName, number, blockedBy);
            }

            var methods = settingsOnGitHub;
            var method = methods.Squash ? "squash" : methods.MergeCommit ? "merge" : "rebase";
            var refusal = await _github.MergePullRequestAsync(token, owner, repo, number, headSha, method, ct);
            if (refusal is not null)
            {
                return Skip(WorkbenchMergeOutcome.Refused, repositoryFullName, number, $"GitHub refused the merge: {refusal}");
            }

            await _db.GitHubWorkbenchBranchHeads.Where(h => h.Id == recorded.Id).ExecuteDeleteAsync(ct);
            _logger.LogInformation(
                "Merged the workbench's pull request #{PullRequestNumber} on {Repository} ({Kind}) after a green build of {HeadSha}.",
                number, repositoryFullName, kind, headSha);
            await DeleteMergedBranchAsync(token, owner, repo, state.HeadRef, ct);
            return WorkbenchMergeOutcome.Merged;
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex,
                "Could not merge pull request #{PullRequestNumber} on {Repository}; it stays open.", number, repositoryFullName);
            return WorkbenchMergeOutcome.Refused;
        }
    }

    /// <summary>
    /// Ruleset rules that do not stop the workbench merging its own pull request once every
    /// check has passed: the review rule (the one thing let past), the required checks (each
    /// confirmed passed by name), and rules about pushes and history that a merge meets.
    /// </summary>
    private static readonly HashSet<string> RulesMetByOwnMerge = new(StringComparer.Ordinal)
    {
        "pull_request", "required_status_checks", "deletion", "non_fast_forward",
        "required_linear_history", "creation", "required_signatures",
    };

    /// <summary>
    /// Why a pull request GitHub calls blocked must stay open, or null when the only thing
    /// missing is a review the workbench may merge past. Reads the base branch's ruleset
    /// rules: without a review rule there, the block comes from somewhere this cannot see
    /// (classic branch protection, say), so it stays open.
    /// </summary>
    private async Task<string?> WhyBlockedAsync(
        string token, string owner, string repo, string baseRef, string headSha, GitHubCheckRuns checks, CancellationToken ct)
    {
        var rules = await _github.GetBranchRulesAsync(token, owner, repo, baseRef, ct);
        var other = rules.RuleTypes.Where(t => !RulesMetByOwnMerge.Contains(t)).Distinct().ToList();
        if (other.Count > 0)
        {
            return $"the repository's rules do not allow it yet (rules: {string.Join(", ", other)})";
        }
        if (!rules.RuleTypes.Contains("pull_request"))
        {
            return "the repository's rules do not allow it yet";
        }
        if (rules.RequiredCheckContexts.Count > 0)
        {
            var passed = checks.Runs
                .Where(r => r.Status == "completed" && r.Conclusion is not null && PassingConclusions.Contains(r.Conclusion))
                .Select(r => r.Name)
                .Concat(await _github.ListPassedStatusContextsAsync(token, owner, repo, headSha, ct))
                .ToHashSet(StringComparer.Ordinal);
            var missing = rules.RequiredCheckContexts.Where(c => !passed.Contains(c)).Distinct().ToList();
            if (missing.Count > 0)
            {
                return $"these required checks have not passed: {string.Join(", ", missing)}";
            }
        }
        _logger.LogInformation(
            "Merging the workbench's pull request on {Owner}/{Repo} without the review its rules ask for: every check passed and every commit is the workbench's own.",
            owner, repo);
        return null;
    }

    /// <summary>
    /// Deletes the head branch of a pull request the workbench just merged, so its next
    /// update opens on the plain branch name again instead of stepping to <c>-2</c>,
    /// <c>-3</c>... past a branch nobody needs. Only repositories the workbench created
    /// delete merged branches on their own. The branch is the workbench's own: the caller
    /// only gets here for a branch <see cref="Classify"/> recognised, in the repository
    /// itself, at a commit the workbench pushed. Best effort: the merge has happened, so a
    /// branch left behind is only untidy.
    /// </summary>
    private async Task DeleteMergedBranchAsync(string token, string owner, string repo, string branch, CancellationToken ct)
    {
        try
        {
            await _github.DeleteBranchAsync(token, owner, repo, branch, ct);
        }
        catch (Exception ex) when (ex is GitHubApiException or HttpRequestException)
        {
            _logger.LogWarning(ex,
                "Merged the workbench's pull request on {Owner}/{Repo} but could not delete its branch {Branch}.",
                owner, repo, branch);
        }
    }

    private WorkbenchMergeOutcome Skip(WorkbenchMergeOutcome outcome, string repository, int number, string reason)
    {
        LastSkipReason = reason;
        _logger.Log(_quiet ? LogLevel.Debug : LogLevel.Information,
            "Left the workbench's pull request #{PullRequestNumber} on {Repository} open: {Reason}.", number, repository, reason);
        return outcome;
    }
}
