using ALDevToolbox.Components.Email;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services.GitHub;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.Notifications;

/// <summary>
/// Tells the organisation's Admins that the automations one person turned on have been
/// paused because that person left (#1990): one notification for the whole event,
/// listing the solutions, not one per solution or per night.
/// <see cref="AutomationPauseService"/> decides what an event is and calls this once for
/// it. See <c>.design/notifications.md</c>, "Paused automation".
/// </summary>
public sealed class AutomationPauseNotifier
{
    /// <summary>The Repositories list with its Paused filter on, where Take over is.</summary>
    public const string RepositoriesPath = "/repositories?show=paused";

    /// <summary>How many solution names the one-line form carries before "and N more".</summary>
    internal const int NamesInDetail = 5;

    private readonly AppDbContext _db;
    private readonly NotificationService _notifications;
    private readonly ILogger<AutomationPauseNotifier> _logger;

    public AutomationPauseNotifier(AppDbContext db, NotificationService notifications, ILogger<AutomationPauseNotifier> logger)
    {
        _db = db;
        _notifications = notifications;
        _logger = logger;
    }

    /// <summary>
    /// Sends the one notification for <paramref name="personName"/> leaving, and says
    /// whether it got anywhere: false means nobody was told, and the caller undoes the
    /// pause so the next run finds the departure again and tries again. Never throws,
    /// except when <paramref name="ct"/> itself is cancelled.
    /// </summary>
    public async Task<bool> NotifyAsync(
        string personName, AuthoriserDeparture departure, IReadOnlyCollection<int> projectIds, CancellationToken ct = default)
    {
        try
        {
            var solutions = await _db.OeProjects.AsNoTracking()
                .Where(p => projectIds.Contains(p.Id) && p.DeletedAt == null)
                .OrderBy(p => p.Name)
                .Select(p => p.Name)
                .ToListAsync(ct);
            if (solutions.Count == 0) return true;

            var admins = await _db.Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Admin && u.Status == UserStatus.Active)
                .Select(u => u.Id)
                .ToListAsync(ct);
            var deactivated = departure == AuthoriserDeparture.Deactivated;
            var told = await _notifications.TryNotifyAsync(new Notification(
                NotificationCategory.Automation,
                admins,
                new NotificationSummary(
                    AutomationPausedEmail.SubjectFor(personName, deactivated),
                    DetailFor(solutions),
                    RepositoriesPath,
                    SolutionName: null),
                (email, token) => AutomationPausedEmail.RenderAsync(
                    email.Renderer, email.Recipient.DisplayName, email.OrganizationName, personName, deactivated,
                    solutions, email.ItemUrl, email.SettingsUrl, token)),
                ct);
            if (told)
            {
                _logger.LogInformation(
                    "Told {Count} admin(s) that automation is paused on {SolutionCount} solution(s).", admins.Count, solutions.Count);
            }
            return told;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not send the paused automation notification.");
            return false;
        }
    }

    /// <summary>"Paused on 7 solutions: A, B, C, D, E and 2 more. Take over ...".</summary>
    internal static string DetailFor(IReadOnlyList<string> solutions)
    {
        var named = string.Join(", ", solutions.Take(NamesInDetail));
        var more = solutions.Count - NamesInDetail;
        if (more > 0) named += $" and {more} more";
        return $"Paused on {solutions.Count} {(solutions.Count == 1 ? "solution" : "solutions")}: {named}. "
            + "Open the Repositories list and choose Take over on the solutions you look after.";
    }
}
