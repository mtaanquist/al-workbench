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
                return "Automatic builds taken over. Automatic pull requests are still paused: you can read this solution's repositories on GitHub but not change them.";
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
    private const string RefusedAs = "Not taken over";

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

        var project = await _db.OeProjects
            .FirstOrDefaultAsync(p => p.Id == projectId && p.DeletedAt == null, ct)
            ?? throw Refuse("This solution no longer exists.");
        await _access.EnsureCanManageAsync(project.Id, project.CreatedByUserId, ct);

        var pullRequestsPaused = (project.AutoUpdatePullRequests || project.AutoWorkspaceFilesPullRequests)
            && !string.IsNullOrEmpty(project.AutoUpdatePullRequestsBlocked);
        var pipelines = await _db.OePipelines
            .Where(p => p.ProjectId == projectId && p.DeletedAt == null
                && ((p.PreviewCheck && p.PreviewCheckBlocked != null && p.PreviewCheckBlocked != "")
                    || (p.BuildOnPush && p.BuildOnPushBlocked != null && p.BuildOnPushBlocked != "")))
            .ToListAsync(ct);
        if (!pullRequestsPaused && pipelines.Count == 0) return new AutomationTakeover(false, 0, false, []);

        var reach = await AutomationReach.AskAsync(_db, _github, userId, projectId, RefusedAs, ct);
        var takePullRequests = pullRequestsPaused && reach.MayWrite;
        var takeBuilds = reach.MayBuild ? pipelines : [];
        if (!takePullRequests && takeBuilds.Count == 0) throw reach.Refusal(RefusedAs);
        var unreachable = reach.Unreachable;

        var now = DateTime.UtcNow;
        if (takePullRequests)
        {
            project.AutoUpdatePullRequestsByUserId = userId;
            project.AutoUpdatePullRequestsBlocked = null;
            project.UpdatedAt = now;
        }
        var builds = 0;
        foreach (var pipeline in takeBuilds)
        {
            if (pipeline.PreviewCheck && !string.IsNullOrEmpty(pipeline.PreviewCheckBlocked))
            {
                pipeline.PreviewCheckByUserId = userId;
                pipeline.PreviewCheckBlocked = null;
                builds++;
            }
            if (pipeline.BuildOnPush && !string.IsNullOrEmpty(pipeline.BuildOnPushBlocked))
            {
                pipeline.BuildOnPushByUserId = userId;
                pipeline.BuildOnPushBlocked = null;
                builds++;
            }
            pipeline.UpdatedAt = now;
        }
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation(
            "User {UserId} took over the paused automation of solution {ProjectId}: pull requests {PullRequests}, {Builds} automatic build(s), {Unreachable} repository(ies) they cannot reach.",
            userId, projectId, takePullRequests, builds, unreachable.Count);
        return new AutomationTakeover(takePullRequests, builds, pullRequestsPaused && !takePullRequests, unreachable);
    }

    private static PlanValidationException Refuse(string message) =>
        new(new Dictionary<string, string> { ["Automation"] = message });
}
