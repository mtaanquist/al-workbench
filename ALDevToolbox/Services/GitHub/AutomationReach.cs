using ALDevToolbox.Data;
using ALDevToolbox.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// What GitHub says a person may do across one solution's repositories, asked the way
/// the automatic runs ask (<see cref="GitHubAccessService.TryGetLinkedPermissionAsync"/>,
/// #1990): the answer behind taking a paused automation over, from the Repositories
/// list or from a Resume button on the solution or pipeline page, so nobody becomes the
/// person behind an automation its next run would pause again.
/// </summary>
/// <param name="MayWrite">Automatic pull requests would run: write access to at least one repository, or one written with their own account.</param>
/// <param name="MayBuild">Automatic builds would run: read access to at least one repository, or one cloned with their own credentials.</param>
/// <param name="NeedsAccount">Writing is only out of reach because they have no GitHub account connected.</param>
/// <param name="Unreachable">The repositories GitHub says they cannot open; the runs leave them out.</param>
public sealed record AutomationReach(bool MayWrite, bool MayBuild, IReadOnlyList<string> Unreachable, bool NeedsAccount = false)
{
    /// <summary>What someone with no GitHub account connected is told, after "Not taken over: ".</summary>
    public const string NotLinkedReason =
        "connect your GitHub account first, on your account page under Repository access, "
        + "so AL Workbench can check that you can reach the repositories.";

    /// <summary>What someone is told when GitHub could not be asked.</summary>
    public const string UnansweredReason =
        "GitHub could not be asked about your access just now. Try again in a moment.";

    /// <summary>
    /// Asks GitHub about <paramref name="userId"/> in every GitHub repository of
    /// <paramref name="projectId"/>. A repository the GitHub App does not cover, or that
    /// nobody has confirmed, is not asked about: the runs use the person's own
    /// credentials there, so it counts as one they can reach when they have a GitHub
    /// account connected. An answer GitHub did not give is never a yes.
    /// </summary>
    /// <param name="refusedAs">How a refusal starts: "Not taken over" or "Not resumed".</param>
    /// <exception cref="PlanValidationException">
    /// GitHub could not be asked, the person has no GitHub account connected, or the
    /// GitHub App is no longer installed for the organisation.
    /// </exception>
    public static async Task<AutomationReach> AskAsync(
        AppDbContext db, GitHubAccessService github, int userId, int projectId, string refusedAs, CancellationToken ct)
    {
        var repositories = (await db.OeProjectRepositories.AsNoTracking()
                .Where(r => r.ProjectId == projectId && r.Provider == RepositoryProvider.GitHub)
                .Select(r => new { r.Url, Confirmed = r.AccessConfirmedAt != null })
                .ToListAsync(ct))
            .Select(r => new { Name = DependencyDriftService.ToFullName(r.Url), r.Confirmed })
            .Where(r => r.Name is not null)
            .GroupBy(r => r.Name!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var (writable, readable, own) = (0, 0, 0);
        var unreachable = new List<string>();
        foreach (var repository in repositories)
        {
            if (!repository.Any(r => r.Confirmed))
            {
                own++;
                continue;
            }
            switch ((await github.TryGetLinkedPermissionAsync(userId, repository.Key, ct)).Permission)
            {
                case GitHubLinkedPermission.Unknown: throw Refuse(refusedAs, UnansweredReason);
                case GitHubLinkedPermission.NotLinked: throw Refuse(refusedAs, NotLinkedReason);
                // The organisation's problem, not this person's: nobody can take it over until GitHub is connected again.
                case GitHubLinkedPermission.AppNotInstalled: throw Refuse(refusedAs, GitHubAccessService.AppNotInstalledMessage);
                case GitHubLinkedPermission.Write: writable++; break;
                case GitHubLinkedPermission.Read: readable++; break;
                case GitHubLinkedPermission.None: unreachable.Add(repository.Key); break;
                default: own++; break;
            }
        }

        // Their own account writes where the App does not; without one connected there is nothing to write with.
        var linked = own > 0 || repositories.Count == 0
            ? await db.UserExternalLogins.AsNoTracking()
                .AnyAsync(l => l.UserId == userId && l.Provider == GitHubAccessService.ProviderName, ct)
            : true;
        var ownToWrite = own > 0 || repositories.Count == 0;
        return new AutomationReach(
            MayWrite: writable > 0 || (ownToWrite && linked),
            MayBuild: writable + readable > 0 || ownToWrite,
            unreachable,
            NeedsAccount: writable == 0 && ownToWrite && !linked);
    }

    /// <summary>Why this reach is not enough, in the words the pages show.</summary>
    public PlanValidationException Refusal(string refusedAs)
    {
        if (Unreachable.Count > 0 && !MayBuild)
        {
            var named = string.Join(", ", Unreachable.Take(3));
            if (Unreachable.Count > 3) named += $" and {Unreachable.Count - 3} more";
            return Refuse(refusedAs, $"you cannot reach {named} on GitHub.");
        }
        return NeedsAccount
            ? Refuse(refusedAs, NotLinkedReason)
            : Refuse(refusedAs, "you can read this solution's repositories on GitHub but not change them, which automatic pull requests need.");
    }

    private static PlanValidationException Refuse(string refusedAs, string reason) =>
        new(new Dictionary<string, string> { ["Automation"] = $"{refusedAs}: {reason}" });
}
