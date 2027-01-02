using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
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
/// repositories on GitHub, or an Admin disables their account, every automation they
/// turned on in the organisation is paused with the same reason naming them, and the
/// organisation's Admins hear about it once (<see cref="AutomationPauseNotifier"/>).
///
/// <para><strong>Once per event.</strong> A run calls this every time it finds the
/// person gone, every night and on every push. Only the first of those is an event:
/// the automation that noticed did not already say so. After that the stored reason
/// matches and nothing is written or sent. An automation the person can in fact still
/// run (they lost one solution's repositories, not the rest) clears its own pause on
/// its next run, as any pause does, and is not paused again by the ones still stuck.</para>
///
/// <para>Runs in the current organisation's scope, through the query filter; no
/// <c>IgnoreQueryFilters()</c>. See <c>.design/github-integration-phase2.md</c>,
/// "When the person behind an automation leaves".</para>
/// </summary>
public sealed class AutomationPauseService
{
    private readonly AppDbContext _db;
    private readonly AutomationPauseNotifier _notifier;
    private readonly ILogger<AutomationPauseService> _logger;

    public AutomationPauseService(AppDbContext db, AutomationPauseNotifier notifier, ILogger<AutomationPauseService> logger)
    {
        _db = db;
        _notifier = notifier;
        _logger = logger;
    }

    /// <summary>The pause every automation of <paramref name="name"/> shows, in the words the pages put after "paused:".</summary>
    public static string ReasonFor(AuthoriserDeparture departure, string name)
    {
        name = name.Trim();
        if (name.Length > 200) name = name[..200];
        return departure == AuthoriserDeparture.Deactivated
            ? $"{name} is no longer active in AL Workbench."
            : $"{name} no longer has access on GitHub.";
    }

    /// <summary>
    /// Called by a run in place of storing <paramref name="blocked"/> on
    /// <paramref name="trigger"/>. When that reason means the person who turned the
    /// automation on is gone (no access to any of its repositories on GitHub, or no
    /// active account), pauses everything they turned on and returns true: the caller
    /// must not store its own reason. False for any other reason, when nobody is named
    /// on the automation, or when the pause could not be written; the caller then stores
    /// <paramref name="blocked"/> as before. Never throws, except for cancellation.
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

    private async Task<int> PauseAsync(
        int userId, string name, AuthoriserDeparture departure, AutomationRef? trigger, CancellationToken ct)
    {
        var reason = ReasonFor(departure, name);
        var affected = new HashSet<int>();

        // One person's pause at a time: a push and the nightly run that both find them
        // gone queue here, and the second finds its own automation already paused. The
        // queue is the person's own row, locked by an update that changes nothing and
        // goes through the query filter: the house pattern is raw SQL (FOR UPDATE or an
        // advisory lock), and a new raw statement is the maintainer's to approve.
        var outer = _db.Database.CurrentTransaction is not null;
        await using var tx = outer ? null : await _db.Database.BeginTransactionAsync(ct);
        await _db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, u => u.DisplayName), ct);

        if (trigger is { } noticed)
        {
            // Already says so: this is the same departure seen again, not a new one.
            if (await SetReasonAsync(noticed, userId, reason, ct) == 0)
            {
                if (tx is not null) await tx.CommitAsync(ct);
                return 0;
            }
            if (await ProjectOfAsync(noticed, ct) is { } projectId) affected.Add(projectId);
        }

        var solutions = await _db.OeProjects.AsNoTracking()
            .Where(p => p.DeletedAt == null
                && (p.AutoUpdatePullRequests || p.AutoWorkspaceFilesPullRequests)
                && p.AutoUpdatePullRequestsByUserId == userId
                && p.AutoUpdatePullRequestsBlocked != reason)
            .Select(p => p.Id)
            .ToListAsync(ct);
        await _db.OeProjects.Where(p => solutions.Contains(p.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoUpdatePullRequestsBlocked, reason), ct);
        affected.UnionWith(solutions);

        var checks = await _db.OePipelines.AsNoTracking()
            .Where(p => p.DeletedAt == null && p.Project!.DeletedAt == null
                && p.PreviewCheck && p.PreviewCheckByUserId == userId && p.PreviewCheckBlocked != reason)
            .Select(p => new { p.Id, p.ProjectId })
            .ToListAsync(ct);
        var checkIds = checks.Select(p => p.Id).ToList();
        await _db.OePipelines.Where(p => checkIds.Contains(p.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PreviewCheckBlocked, reason), ct);
        affected.UnionWith(checks.Select(p => p.ProjectId));

        var pushes = await _db.OePipelines.AsNoTracking()
            .Where(p => p.DeletedAt == null && p.Project!.DeletedAt == null
                && p.BuildOnPush && p.BuildOnPushByUserId == userId && p.BuildOnPushBlocked != reason)
            .Select(p => new { p.Id, p.ProjectId })
            .ToListAsync(ct);
        var pushIds = pushes.Select(p => p.Id).ToList();
        await _db.OePipelines.Where(p => pushIds.Contains(p.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.BuildOnPushBlocked, reason), ct);
        affected.UnionWith(pushes.Select(p => p.ProjectId));

        if (tx is not null) await tx.CommitAsync(ct);
        if (affected.Count == 0) return 0;

        _logger.LogInformation(
            "Paused the automations user {UserId} turned on, on {SolutionCount} solution(s): {Departure}.",
            userId, affected.Count, departure);
        await _notifier.NotifyAsync(name, departure, affected, ct);
        return affected.Count;
    }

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

    /// <summary>Stores the reason on one automation, when it is still this person's and does not say so already.</summary>
    private Task<int> SetReasonAsync(AutomationRef automation, int userId, string reason, CancellationToken ct) => automation.Kind switch
    {
        PausedAutomationKind.PullRequests => _db.OeProjects
            .Where(p => p.Id == automation.Id && p.AutoUpdatePullRequestsByUserId == userId && p.AutoUpdatePullRequestsBlocked != reason)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoUpdatePullRequestsBlocked, reason), ct),
        PausedAutomationKind.PreviewCheck => _db.OePipelines
            .Where(p => p.Id == automation.Id && p.PreviewCheckByUserId == userId && p.PreviewCheckBlocked != reason)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PreviewCheckBlocked, reason), ct),
        _ => _db.OePipelines
            .Where(p => p.Id == automation.Id && p.BuildOnPushByUserId == userId && p.BuildOnPushBlocked != reason)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.BuildOnPushBlocked, reason), ct),
    };
}
