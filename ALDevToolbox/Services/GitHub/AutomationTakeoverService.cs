using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>What <see cref="AutomationTakeoverService.TakeOverAsync"/> changed on one solution.</summary>
/// <param name="PullRequests">Its automatic pull requests now run on the caller's standing.</param>
/// <param name="Builds">How many paused automatic builds (nightly checks, builds on new commits) now do.</param>
/// <param name="PullRequestsRefused">Its pull requests stayed paused: the caller can read the repositories but not write to them.</param>
/// <param name="Unreachable">The solution's repositories GitHub says the caller cannot open; the runs skip them.</param>
public sealed record AutomationTakeover(
    bool PullRequests, int Builds, bool PullRequestsRefused, IReadOnlyList<string> Unreachable)
{
    /// <summary>True when the solution had nothing paused to take over.</summary>
    public bool NothingPaused => !PullRequests && Builds == 0 && !PullRequestsRefused;

    /// <summary>What the person who pressed Take over is told about this solution.</summary>
    public string Message
    {
        get
        {
            if (NothingPaused) return "Nothing is paused on this solution.";
            if (PullRequestsRefused)
            {
                return "Automatic builds taken over. Automatic pull requests are still paused: you can read this solution's repositories on GitHub but not change them. "
                    + "Ask a GitHub owner for write access, then choose Take over again.";
            }
            var what = (PullRequests, Builds > 0) switch
            {
                (true, true) => "automatic pull requests and builds",
                (true, false) => "automatic pull requests",
                _ => "automatic builds",
            };
            return $"Taken over. Its {what} now run for as long as you can reach the repositories on GitHub.";
        }
    }
}

/// <summary>
/// "Take over" on the Repositories list (#1990, part 2): the person pressing it becomes
/// the one a solution's paused automations run on the standing of, after GitHub is asked
/// - with the GitHub App's installation, as the runs themselves ask
/// (<see cref="GitHubAccessService.TryGetLinkedPermissionAsync"/>) - whether their linked
/// account can reach the solution's repositories. The rule is the runs' own: automatic
/// pull requests need write access to at least one repository, automatic builds need
/// read access to at least one, and a repository outside the connected GitHub
/// organisation is left to the person's own credentials as before
/// (<see cref="AutomationReach"/>). An answer GitHub did
/// not give is never a yes.
///
/// <para>Only what is paused is taken over; an automation that is running keeps the
/// person it has. See <c>.design/github-integration-phase2.md</c>, "When the person
/// behind an automation leaves".</para>
/// </summary>
public sealed class AutomationTakeoverService
{
    private const string RefusedAs = AutomationReach.NotTakenOver;

    /// <summary>What someone with no GitHub account connected is told.</summary>
    public const string NotLinkedRefusal = RefusedAs + ": " + AutomationReach.NotLinkedReason;

    /// <summary>What someone is told when GitHub could not be asked.</summary>
    public const string UnansweredRefusal = RefusedAs + ": " + AutomationReach.UnansweredReason;

    private readonly AppDbContext _db;
    private readonly ProjectAccess _access;
    private readonly GitHubAccessService _github;
    private readonly IOrganizationContext _orgContext;
    private readonly ILogger<AutomationTakeoverService> _logger;

    public AutomationTakeoverService(
        AppDbContext db,
        ProjectAccess access,
        GitHubAccessService github,
        IOrganizationContext orgContext,
        ILogger<AutomationTakeoverService> logger)
    {
        _db = db;
        _access = access;
        _github = github;
        _orgContext = orgContext;
        _logger = logger;
    }

    /// <summary>
    /// Makes the caller the person the paused automations of <paramref name="projectId"/>
    /// run on the standing of, and clears their pauses.
    /// </summary>
    /// <exception cref="PlanValidationException">
    /// The solution is gone, the caller has no GitHub account connected, GitHub could not
    /// be asked, or GitHub says the caller cannot reach any of its repositories (the
    /// message names them). Nothing is changed.
    /// </exception>
    /// <exception cref="ProjectAccessDeniedException">The caller may not manage this solution.</exception>
    public async Task<AutomationTakeover> TakeOverAsync(int projectId, CancellationToken ct = default)
    {
        _ = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; taking over automation needs an authenticated request.");
        var userId = _orgContext.CurrentUserId
            ?? throw new InvalidOperationException("No user in scope; taking over automation needs a signed-in person.");

        var project = await _db.OeProjects.AsNoTracking()
            .Where(p => p.Id == projectId && p.DeletedAt == null)
            .Select(p => new
            {
                p.CreatedByUserId,
                PullRequestsPaused = (p.AutoUpdatePullRequests || p.AutoWorkspaceFilesPullRequests)
                    && p.AutoUpdatePullRequestsBlocked != null && p.AutoUpdatePullRequestsBlocked != "",
            })
            .FirstOrDefaultAsync(ct)
            ?? throw Refuse("This solution no longer exists.");
        await _access.EnsureCanManageAsync(projectId, project.CreatedByUserId, ct);

        var buildsPaused = await PausedChecks(projectId).AnyAsync(ct) || await PausedPushBuilds(projectId).AnyAsync(ct);
        if (!project.PullRequestsPaused && !buildsPaused) return new AutomationTakeover(false, 0, false, []);

        var reach = await AutomationReach.AskAsync(_db, _github, userId, projectId, RefusedAs, ct);
        var takePullRequests = project.PullRequestsPaused && reach.MayWrite;
        if (!takePullRequests && !(buildsPaused && reach.MayBuild)) throw reach.Refusal(RefusedAs);

        // Each write names "still paused" itself, so two people pressing Take over at
        // once, or one pressing it as a run clears the pause, cannot both win: whoever
        // is second changes no row, and is told what they in fact took.
        var now = DateTime.UtcNow;
        var (tookPullRequests, builds) = (false, 0);
        await using (var tx = await _db.Database.BeginTransactionAsync(ct))
        {
            if (takePullRequests)
            {
                tookPullRequests = await _db.OeProjects
                    .Where(p => p.Id == projectId && p.DeletedAt == null
                        && (p.AutoUpdatePullRequests || p.AutoWorkspaceFilesPullRequests)
                        && p.AutoUpdatePullRequestsBlocked != null && p.AutoUpdatePullRequestsBlocked != "")
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.AutoUpdatePullRequestsByUserId, userId)
                        .SetProperty(p => p.AutoUpdatePullRequestsBlocked, (string?)null)
                        .SetProperty(p => p.UpdatedAt, now), ct) > 0;
            }
            if (reach.MayBuild)
            {
                builds += await PausedChecks(projectId).ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.PreviewCheckByUserId, userId)
                    .SetProperty(p => p.PreviewCheckBlocked, (string?)null)
                    .SetProperty(p => p.UpdatedAt, now), ct);
                builds += await PausedPushBuilds(projectId).ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.BuildOnPushByUserId, userId)
                    .SetProperty(p => p.BuildOnPushBlocked, (string?)null)
                    .SetProperty(p => p.UpdatedAt, now), ct);
            }
            await tx.CommitAsync(ct);
        }
        _logger.LogInformation(
            "User {UserId} took over the paused automation of solution {ProjectId}: pull requests {PullRequests}, {Builds} automatic build(s), {Unreachable} repository(ies) they cannot reach.",
            userId, projectId, tookPullRequests, builds, reach.Unreachable.Count);
        // Somebody else got there first: nothing is paused any more, which is what they wanted.
        if (!tookPullRequests && builds == 0) return new AutomationTakeover(false, 0, false, []);
        return new AutomationTakeover(tookPullRequests, builds, project.PullRequestsPaused && !reach.MayWrite, reach.Unreachable);
    }

    // A disabled pipeline is not running anything to take over; the lists leave it out too.
    private IQueryable<OePipeline> PausedChecks(int projectId) => _db.OePipelines
        .Where(p => p.ProjectId == projectId && p.DeletedAt == null && p.DisabledAt == null
            && p.PreviewCheck && p.PreviewCheckBlocked != null && p.PreviewCheckBlocked != "");

    private IQueryable<OePipeline> PausedPushBuilds(int projectId) => _db.OePipelines
        .Where(p => p.ProjectId == projectId && p.DeletedAt == null && p.DisabledAt == null
            && p.BuildOnPush && p.BuildOnPushBlocked != null && p.BuildOnPushBlocked != "");

    private static PlanValidationException Refuse(string message) =>
        new(new Dictionary<string, string> { ["Automation"] = message });
}
