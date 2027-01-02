using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.Notifications;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>Why the person behind an automation no longer stands behind it.</summary>
public enum AuthoriserDeparture
{
    /// <summary>GitHub says their linked account can no longer reach the repositories.</summary>
    NoGitHubAccess,

    /// <summary>Their AL Workbench account is no longer active.</summary>
    Deactivated,
}

/// <summary>The three things the workbench does on its own on a named person's standing.</summary>
public enum PausedAutomationKind
{
    /// <summary>A solution's automatic pull requests (<c>OeProject.AutoUpdatePullRequestsByUserId</c>).</summary>
    PullRequests,

    /// <summary>A pipeline's nightly preview check (<c>OePipeline.PreviewCheckByUserId</c>).</summary>
    PreviewCheck,

    /// <summary>A pipeline's builds on new commits (<c>OePipeline.BuildOnPushByUserId</c>).</summary>
    BuildOnPush,
}

/// <summary>One automation: a solution id for pull requests, a pipeline id for the two kinds of build.</summary>
public readonly record struct AutomationRef(PausedAutomationKind Kind, int Id)
{
    public static AutomationRef PullRequests(int projectId) => new(PausedAutomationKind.PullRequests, projectId);

    public static AutomationRef PreviewCheck(int pipelineId) => new(PausedAutomationKind.PreviewCheck, pipelineId);

    public static AutomationRef BuildOnPush(int pipelineId) => new(PausedAutomationKind.BuildOnPush, pipelineId);
}

/// <summary>
/// Treats a person who left as one event for the organisation (#1990, part 2). When a
/// run finds that the person who turned an automation on can no longer reach the
/// repositories on GitHub, or an Admin disables their account, the other automations
/// they turned on in the organisation are paused with the same reason naming them, and
/// the organisation's Admins hear about it once (<see cref="AutomationPauseNotifier"/>).
///
/// <para><strong>Only what GitHub says no to.</strong> Losing one customer's
/// repositories is not losing them all, and automatic pull requests need write access
/// where a build needs read. So before another automation is paused for lost GitHub
/// access, GitHub is asked about that solution's repositories at the level that
/// automation needs (<see cref="AutomationReach.TryAskAsync"/>, part 1's check); it is
/// paused only on a definite no and left alone when GitHub does not answer. A disabled
/// account is a no everywhere, so nothing is asked.</para>
///
/// <para><strong>Once per event.</strong> A run calls this every time it finds the
/// person gone, every night and on every push. Only the first of those is an event:
/// the automation that noticed was not already paused for this person for this cause.
/// That is read from who the automation runs for and which of the two sentences it
/// carries, not from the name in the sentence, so a rename tells nobody twice. An
/// automation the person can in fact still run clears its own pause on its next run,
/// as any pause does.</para>
///
/// <para><strong>Nobody told, nothing paused.</strong> The notice goes out before the
/// pause commits. When it reaches nobody the pause is undone and the run keeps its own
/// reason, so the next run finds the departure again and tries again.</para>
///
/// <para>Runs in the current organisation's scope, through the query filter; no
/// <c>IgnoreQueryFilters()</c>. See <c>.design/github-integration-phase2.md</c>,
/// "When the person behind an automation leaves".</para>
/// </summary>
public sealed class AutomationPauseService
{
    /// <summary>How the pause for lost GitHub access ends, after the person's name.</summary>
    public const string NoGitHubAccessSuffix = " no longer has access on GitHub.";

    /// <summary>How the pause for a disabled account ends, after the person's name.</summary>
    public const string DeactivatedSuffix = " is no longer active in AL Workbench.";

    private readonly AppDbContext _db;
    private readonly GitHubAccessService _github;
    private readonly AutomationPauseNotifier _notifier;
    private readonly ILogger<AutomationPauseService> _logger;

    public AutomationPauseService(
        AppDbContext db, GitHubAccessService github, AutomationPauseNotifier notifier, ILogger<AutomationPauseService> logger)
    {
        _db = db;
        _github = github;
        _notifier = notifier;
        _logger = logger;
    }

    /// <summary>The pause every automation of <paramref name="name"/> shows, in the words the pages put after "paused:".</summary>
    public static string ReasonFor(AuthoriserDeparture departure, string name)
    {
        name = name.Trim();
        if (name.Length > 200) name = name[..200];
        return name + SuffixFor(departure);
    }

    private static string SuffixFor(AuthoriserDeparture departure) =>
        departure == AuthoriserDeparture.Deactivated ? DeactivatedSuffix : NoGitHubAccessSuffix;

    /// <summary>
    /// Called by a run in place of storing <paramref name="blocked"/> on
    /// <paramref name="trigger"/>. When that reason means the person who turned the
    /// automation on is gone (no access to any of its repositories on GitHub, or no
    /// active account), pauses it and whatever else of theirs GitHub says no to, and
    /// returns true: the caller must not store its own reason. False for any other
    /// reason, when nobody is named on the automation, or when the pause could not be
    /// written or nobody could be told; the caller then stores <paramref name="blocked"/>
    /// as before. Never throws, except for cancellation.
    /// </summary>
    public async Task<bool> PauseIfDepartedAsync(AutomationRef trigger, string? blocked, CancellationToken ct = default)
    {
        AuthoriserDeparture? departure = blocked switch
        {
            AutomatedBuilds.NoGitHubAccessMessage or DependencyDriftService.AutomaticNoGitHubAccessMessage => AuthoriserDeparture.NoGitHubAccess,
            AutomatedBuilds.NoOwnerMessage or DependencyDriftService.AutomaticNoOwnerMessage => AuthoriserDeparture.Deactivated,
            _ => null,
        };
        if (departure is not { } why) return false;

        try
        {
            if (await AuthoriserOfAsync(trigger, ct) is not { } userId) return false;
            var person = await PersonAsync(userId, ct);
            // "No active account" about someone who is active would be a lie with a name on it.
            if (person is null || (why == AuthoriserDeparture.Deactivated && person.Active)) return false;
            await PauseAsync(userId, person.Name, why, trigger, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex,
                "Could not pause the other automations behind {Kind} {Id}; it keeps the reason of its own run.",
                trigger.Kind, trigger.Id);
            return false;
        }
    }

    /// <summary>
    /// Pauses everything <paramref name="userId"/> turned on, because an Admin disabled
    /// their account. Called after the disable has committed; a failure here is logged
    /// and never undoes it, since each automation's next run reaches the same pause.
    /// Returns how many solutions were affected.
    /// </summary>
    public async Task<int> PauseForDeactivatedAsync(int userId, CancellationToken ct = default)
    {
        try
        {
            if (await PersonAsync(userId, ct) is not { } person) return 0;
            return await PauseAsync(userId, person.Name, AuthoriserDeparture.Deactivated, trigger: null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not pause the automations of disabled user {UserId}; each pauses on its next run.", userId);
            return 0;
        }
    }

    /// <summary>
    /// Clears the "is no longer active in AL Workbench" pause from everything
    /// <paramref name="userId"/> turned on, because an Admin enabled their account again.
    /// Any other pause stays: it has its own cause. Called after the enable has
    /// committed; a failure is logged and leaves the pauses for a Resume button or the
    /// next run. Returns how many automations run again.
    /// </summary>
    public async Task<int> ResumeForReactivatedAsync(int userId, CancellationToken ct = default)
    {
        try
        {
            var resumed = await _db.OeProjects
                .Where(p => p.AutoUpdatePullRequestsByUserId == userId
                    && p.AutoUpdatePullRequestsBlocked != null && p.AutoUpdatePullRequestsBlocked.EndsWith(DeactivatedSuffix))
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoUpdatePullRequestsBlocked, (string?)null), ct);
            resumed += await _db.OePipelines
                .Where(p => p.PreviewCheckByUserId == userId
                    && p.PreviewCheckBlocked != null && p.PreviewCheckBlocked.EndsWith(DeactivatedSuffix))
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PreviewCheckBlocked, (string?)null), ct);
            resumed += await _db.OePipelines
                .Where(p => p.BuildOnPushByUserId == userId
                    && p.BuildOnPushBlocked != null && p.BuildOnPushBlocked.EndsWith(DeactivatedSuffix))
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.BuildOnPushBlocked, (string?)null), ct);
            if (resumed > 0)
            {
                _logger.LogInformation("Resumed {Count} automation(s) of user {UserId}, whose account is active again.", resumed, userId);
            }
            return resumed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not resume the automations of re-enabled user {UserId}.", userId);
            return 0;
        }
    }

    private async Task<int> PauseAsync(
        int userId, string name, AuthoriserDeparture departure, AutomationRef? trigger, CancellationToken ct)
    {
        var reason = ReasonFor(departure, name);
        var suffix = SuffixFor(departure);

        // The same departure seen again, the common case every night after the first:
        // answered without asking GitHub or locking anything.
        if (trigger is { } seen && !await NotYetPaused(seen, userId, suffix).AnyAsync(ct)) return 0;

        // What GitHub says about the rest, asked before anything is locked. Null sets
        // mean "everything": a disabled account can run nothing anywhere.
        var (noWrite, noRead) = departure == AuthoriserDeparture.NoGitHubAccess
            ? await AskGitHubAsync(userId, suffix, ct)
            : (null, null);

        // One person's pause at a time: a push and the nightly run that both find them
        // gone queue here, and the second finds its own automation already paused. The
        // queue is the person's own row, locked by an update that changes nothing and
        // goes through the query filter: the house pattern is raw SQL (FOR UPDATE or an
        // advisory lock), and a new raw statement is the maintainer's to approve.
        const string savepoint = "automation_pause";
        var outer = _db.Database.CurrentTransaction;
        await using var tx = outer is null ? await _db.Database.BeginTransactionAsync(ct) : null;
        if (outer is not null) await outer.CreateSavepointAsync(savepoint, ct);
        await _db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, u => u.DisplayName), ct);

        var affected = new HashSet<int>();
        if (trigger is { } noticed)
        {
            // Paused while this call waited its turn: the same departure, not a new one.
            if (await NotYetPaused(noticed, userId, suffix).ExecuteUpdateReasonAsync(noticed.Kind, reason, ct) == 0)
            {
                if (tx is not null) await tx.CommitAsync(ct);
                return 0;
            }
            if (await ProjectOfAsync(noticed, ct) is { } projectId) affected.Add(projectId);
        }

        var pullRequests = PullRequestsOf(userId, suffix);
        if (noWrite is not null) pullRequests = pullRequests.Where(p => noWrite.Contains(p.Id));
        var solutions = await pullRequests.Select(p => p.Id).ToListAsync(ct);
        await _db.OeProjects.Where(p => solutions.Contains(p.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoUpdatePullRequestsBlocked, reason), ct);
        affected.UnionWith(solutions);

        var previewChecks = PreviewChecksOf(userId, suffix);
        if (noRead is not null) previewChecks = previewChecks.Where(p => noRead.Contains(p.ProjectId));
        var checks = await previewChecks.Select(p => new { p.Id, p.ProjectId }).ToListAsync(ct);
        var checkIds = checks.Select(p => p.Id).ToList();
        await _db.OePipelines.Where(p => checkIds.Contains(p.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PreviewCheckBlocked, reason), ct);
        affected.UnionWith(checks.Select(p => p.ProjectId));

        var pushBuilds = PushBuildsOf(userId, suffix);
        if (noRead is not null) pushBuilds = pushBuilds.Where(p => noRead.Contains(p.ProjectId));
        var pushes = await pushBuilds.Select(p => new { p.Id, p.ProjectId }).ToListAsync(ct);
        var pushIds = pushes.Select(p => p.Id).ToList();
        await _db.OePipelines.Where(p => pushIds.Contains(p.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.BuildOnPushBlocked, reason), ct);
        affected.UnionWith(pushes.Select(p => p.ProjectId));

        // Told before it commits: a pause nobody heard about would never be mentioned
        // again, since every later run finds it already there. Undone instead, so the
        // next run finds the departure and tries again.
        if (affected.Count > 0 && !await _notifier.NotifyAsync(name, departure, affected, ct))
        {
            if (tx is not null) await tx.RollbackAsync(ct);
            else await outer!.RollbackToSavepointAsync(savepoint, ct);
            throw new InvalidOperationException(
                $"Nobody could be told that the automations of user {userId} are paused; the pause was undone.");
        }
        if (tx is not null) await tx.CommitAsync(ct);
        if (affected.Count == 0) return 0;

        _logger.LogInformation(
            "Paused automations user {UserId} turned on, on {SolutionCount} solution(s): {Departure}.",
            userId, affected.Count, departure);
        return affected.Count;
    }

    /// <summary>
    /// Asks GitHub what the person can still do in each solution they have an automation
    /// on, and returns the solutions where the answer is a definite no: to writing
    /// (automatic pull requests) and to reading (automatic builds). A solution GitHub
    /// gave no answer about is in neither.
    /// </summary>
    private async Task<(HashSet<int> NoWrite, HashSet<int> NoRead)> AskGitHubAsync(int userId, string suffix, CancellationToken ct)
    {
        var projectIds = await PullRequestsOf(userId, suffix).Select(p => p.Id)
            .Union(PreviewChecksOf(userId, suffix).Select(p => p.ProjectId))
            .Union(PushBuildsOf(userId, suffix).Select(p => p.ProjectId))
            .ToListAsync(ct);
        var (noWrite, noRead) = (new HashSet<int>(), new HashSet<int>());
        foreach (var projectId in projectIds)
        {
            if (await AutomationReach.TryAskAsync(_db, _github, userId, projectId, ct) is not { } reach) continue;
            // No account connected is its own pause with its own fix, not a lost repository.
            if (!reach.MayWrite && !reach.NeedsAccount) noWrite.Add(projectId);
            if (!reach.MayBuild) noRead.Add(projectId);
        }
        return (noWrite, noRead);
    }

    // The person's running automations that are not already paused for this cause. A
    // disabled pipeline runs nothing, so it has nothing to pause; the lists leave it out too.

    private IQueryable<OeProject> PullRequestsOf(int userId, string suffix) => _db.OeProjects.AsNoTracking()
        .Where(p => p.DeletedAt == null
            && (p.AutoUpdatePullRequests || p.AutoWorkspaceFilesPullRequests)
            && p.AutoUpdatePullRequestsByUserId == userId
            && (p.AutoUpdatePullRequestsBlocked == null || !p.AutoUpdatePullRequestsBlocked.EndsWith(suffix)));

    private IQueryable<OePipeline> PreviewChecksOf(int userId, string suffix) => _db.OePipelines.AsNoTracking()
        .Where(p => p.DeletedAt == null && p.DisabledAt == null && p.Project!.DeletedAt == null
            && p.PreviewCheck && p.PreviewCheckByUserId == userId
            && (p.PreviewCheckBlocked == null || !p.PreviewCheckBlocked.EndsWith(suffix)));

    private IQueryable<OePipeline> PushBuildsOf(int userId, string suffix) => _db.OePipelines.AsNoTracking()
        .Where(p => p.DeletedAt == null && p.DisabledAt == null && p.Project!.DeletedAt == null
            && p.BuildOnPush && p.BuildOnPushByUserId == userId
            && (p.BuildOnPushBlocked == null || !p.BuildOnPushBlocked.EndsWith(suffix)));

    private sealed record Person(string Name, bool Active);

    private async Task<Person?> PersonAsync(int userId, CancellationToken ct)
    {
        var user = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.DisplayName, u.Email, u.Status })
            .FirstOrDefaultAsync(ct);
        if (user is null) return null;
        return new Person(
            string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email : user.DisplayName,
            user.Status == UserStatus.Active);
    }

    private Task<int?> AuthoriserOfAsync(AutomationRef automation, CancellationToken ct) => automation.Kind switch
    {
        PausedAutomationKind.PullRequests => _db.OeProjects.AsNoTracking()
            .Where(p => p.Id == automation.Id).Select(p => p.AutoUpdatePullRequestsByUserId).FirstOrDefaultAsync(ct),
        PausedAutomationKind.PreviewCheck => _db.OePipelines.AsNoTracking()
            .Where(p => p.Id == automation.Id).Select(p => p.PreviewCheckByUserId).FirstOrDefaultAsync(ct),
        _ => _db.OePipelines.AsNoTracking()
            .Where(p => p.Id == automation.Id).Select(p => p.BuildOnPushByUserId).FirstOrDefaultAsync(ct),
    };

    private async Task<int?> ProjectOfAsync(AutomationRef automation, CancellationToken ct) =>
        automation.Kind == PausedAutomationKind.PullRequests
            ? automation.Id
            : await _db.OePipelines.AsNoTracking()
                .Where(p => p.Id == automation.Id && p.Project!.DeletedAt == null)
                .Select(p => (int?)p.ProjectId)
                .FirstOrDefaultAsync(ct);

    /// <summary>
    /// One automation, when it still runs for this person and is not already paused for
    /// this cause: the key an event is recognised by is who and why, never the name.
    /// </summary>
    private PausedQuery NotYetPaused(AutomationRef automation, int userId, string suffix) => automation.Kind switch
    {
        PausedAutomationKind.PullRequests => new(_db.OeProjects.Where(p => p.Id == automation.Id
            && p.AutoUpdatePullRequestsByUserId == userId
            && (p.AutoUpdatePullRequestsBlocked == null || !p.AutoUpdatePullRequestsBlocked.EndsWith(suffix))), null),
        PausedAutomationKind.PreviewCheck => new(null, _db.OePipelines.Where(p => p.Id == automation.Id
            && p.PreviewCheckByUserId == userId
            && (p.PreviewCheckBlocked == null || !p.PreviewCheckBlocked.EndsWith(suffix)))),
        _ => new(null, _db.OePipelines.Where(p => p.Id == automation.Id
            && p.BuildOnPushByUserId == userId
            && (p.BuildOnPushBlocked == null || !p.BuildOnPushBlocked.EndsWith(suffix)))),
    };

    private sealed record PausedQuery(IQueryable<OeProject>? Projects, IQueryable<OePipeline>? Pipelines)
    {
        public Task<bool> AnyAsync(CancellationToken ct) =>
            Projects is not null ? Projects.AnyAsync(ct) : Pipelines!.AnyAsync(ct);

        public Task<int> ExecuteUpdateReasonAsync(PausedAutomationKind kind, string reason, CancellationToken ct) => kind switch
        {
            PausedAutomationKind.PullRequests =>
                Projects!.ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoUpdatePullRequestsBlocked, reason), ct),
            PausedAutomationKind.PreviewCheck =>
                Pipelines!.ExecuteUpdateAsync(s => s.SetProperty(p => p.PreviewCheckBlocked, reason), ct),
            _ => Pipelines!.ExecuteUpdateAsync(s => s.SetProperty(p => p.BuildOnPushBlocked, reason), ct),
        };
    }
}
