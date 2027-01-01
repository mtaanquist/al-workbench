using System.Text.RegularExpressions;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>What a rename came to: the repository's new <c>owner/name</c>, and whether GitHub was already there.</summary>
/// <param name="FullName">The repository's <c>owner/name</c> now.</param>
/// <param name="AlreadyRenamed">True when it already had that name on GitHub, so only the workbench's records moved.</param>
public sealed record RepositoryRenameResult(string FullName, bool AlreadyRenamed);

/// <summary>
/// Renames a solution's GitHub repository from the Repositories list, and moves
/// everything the workbench keeps about it to the new name.
///
/// <para>Before this, a repository renamed on GitHub kept its old address here: the
/// list's checks and update pull requests read the old name, which GitHub answers
/// with a redirect the client does not follow, and changing the address on the
/// solution's Repositories tab replaced the row, so pipelines lost it. A rename
/// here keeps the row - and so its pipelines, builds and branch history - and
/// re-keys the facts stored by <c>owner/name</c>.</para>
///
/// <para>A repository already renamed on GitHub is caught too: its old name still
/// answers, pointing at the new one, and when that is the name asked for nothing is
/// sent to GitHub.</para>
/// </summary>
public sealed class RepositoryRenameService
{
    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ProjectAccess _access;
    private readonly GitHubAppClient _github;
    private readonly GitHubAccessService _gitHubAccess;
    private readonly GitHubConnectionService _connection;
    private readonly ProjectDiscoveryService _discovery;
    private readonly ILogger<RepositoryRenameService> _logger;

    /// <summary>The field key a refusal is reported under, so the dialog can show it beside the name.</summary>
    public const string NameField = "Name";

    public RepositoryRenameService(
        AppDbContext db,
        IOrganizationContext orgContext,
        ProjectAccess access,
        GitHubAppClient github,
        GitHubAccessService gitHubAccess,
        GitHubConnectionService connection,
        ProjectDiscoveryService discovery,
        ILogger<RepositoryRenameService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _access = access;
        _github = github;
        _gitHubAccess = gitHubAccess;
        _connection = connection;
        _discovery = discovery;
        _logger = logger;
    }

    /// <summary>
    /// Renames solution repository <paramref name="repositoryId"/> to
    /// <paramref name="newName"/> on GitHub, as the acting person, and updates its
    /// address here. For an Editor or Admin who may manage the solution; GitHub
    /// additionally asks for admin rights on the repository.
    /// </summary>
    /// <exception cref="PlanValidationException">The name, the repository or GitHub refused, keyed <see cref="NameField"/>.</exception>
    /// <exception cref="ProjectAccessDeniedException">The caller is not an Editor or Admin, or may not manage the solution.</exception>
    public async Task<RepositoryRenameResult> RenameAsync(int repositoryId, string newName, CancellationToken ct = default)
    {
        _ = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; renaming a repository needs a signed-in person.");
        var userId = _orgContext.CurrentUserId
            ?? throw new InvalidOperationException("No user in scope; renaming a repository needs a signed-in person.");
        if (!await IsEditorAsync(userId, ct)) throw new ProjectAccessDeniedException();

        var name = (newName ?? string.Empty).Trim();
        if (!Regex.IsMatch(name, GitHubWorkspaceRepositoryService.NamePattern))
        {
            throw Refuse("Not renamed: use letters, digits, hyphens, underscores and full stops, at most 100 characters.");
        }

        var repository = await _db.OeProjectRepositories
            .Include(r => r.Project)
            .FirstOrDefaultAsync(r => r.Id == repositoryId && r.Project!.DeletedAt == null, ct)
            ?? throw Refuse("Not renamed: this repository is no longer on a solution. Reload the page.");
        await _access.EnsureCanManageAsync(repository.ProjectId, repository.Project!.CreatedByUserId, ct);

        var oldFullName = repository.Provider == RepositoryProvider.GitHub
            ? DependencyDriftService.ToFullName(repository.Url)
            : null;
        if (oldFullName is null) throw Refuse("Not renamed: only GitHub repositories can be renamed from here.");
        var oldOwner = oldFullName.Split('/')[0];
        var oldName = oldFullName.Split('/')[1];
        if (string.Equals(oldName, name, StringComparison.Ordinal)) throw Refuse($"Not renamed: the repository is already called {name}.");

        var orgLogin = (await _connection.GetStatusAsync(ct)).OrgLogin;
        if (orgLogin is null || !string.Equals(oldOwner, orgLogin, StringComparison.OrdinalIgnoreCase))
        {
            throw Refuse(orgLogin is null
                ? "Not renamed: GitHub is not connected for your organisation in AL Workbench yet. An admin can connect it under Administration."
                : $"Not renamed: only repositories in the {orgLogin} GitHub organisation can be renamed from here.");
        }
        var token = await _gitHubAccess.ResolveUserTokenAsync(userId, ct)
            ?? throw Refuse("Not renamed: connect your GitHub account under Account → Repository access first, then try again.");

        // Where the repository is now. Its old name still answers after a rename on
        // GitHub, pointing at the new one, so this also catches a rename made there.
        var current = await _github.GetRepositoryFollowingMoveAsync(token, oldOwner, oldName, ct)
            ?? throw Refuse($"Not renamed: your GitHub account cannot open {oldFullName}. Check you have access on GitHub and try again.");
        if (!string.Equals(current.Owner, orgLogin, StringComparison.OrdinalIgnoreCase))
        {
            throw Refuse($"Not renamed: {oldFullName} has moved to {current.FullName} on GitHub, outside {orgLogin}, so it cannot be followed from here.");
        }

        // A repository belongs to one solution (#1200). Another solution may already have
        // been pointed at the new name by hand after a rename on GitHub.
        if (await IsClaimedElsewhereAsync(repository.ProjectId, $"{current.Owner}/{name}", ct))
        {
            throw Refuse($"Not renamed: another solution already has {current.Owner}/{name}. A repository can belong to only one solution, so remove it from the other solution first.");
        }

        var alreadyRenamed = string.Equals(current.Name, name, StringComparison.Ordinal);
        var renamed = current;
        if (!alreadyRenamed)
        {
            var result = await _github.RenameRepositoryAsync(token, current.Owner, current.Name, name, ct);
            renamed = result.Outcome switch
            {
                GitHubRepositoryRenameOutcome.Renamed => result.Repository!,
                GitHubRepositoryRenameOutcome.NameTaken => throw Refuse($"Not renamed: {current.Owner} already has a repository called {name}. Pick another name."),
                GitHubRepositoryRenameOutcome.Invalid => throw Refuse($"Not renamed: GitHub would not take that name ({result.Message})."),
                _ => throw Refuse($"Not renamed: GitHub did not let your account rename {current.FullName}. Renaming needs admin rights on the repository in GitHub."),
            };
        }

        await MoveRecordsAsync(repository, oldFullName, renamed.FullName, ct);
        _logger.LogInformation(
            "User {UserId} renamed repository {RepositoryId} of solution {ProjectId} from {OldFullName} to {NewFullName} (already renamed on GitHub: {AlreadyRenamed}).",
            userId, repository.Id, repository.ProjectId, oldFullName, renamed.FullName, alreadyRenamed);

        try
        {
            await _discovery.RequestDiscoveryAsync(repository.ProjectId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not enqueue extension discovery for project {ProjectId} after a repository rename.", repository.ProjectId);
        }

        return new RepositoryRenameResult(renamed.FullName, alreadyRenamed);
    }

    /// <summary>
    /// Points the row at the new address, keeps a display name that only repeated the
    /// old name in step, and re-keys what is stored by <c>owner/name</c>: the last
    /// check, its findings, the workspace-files check, the update pull requests, the
    /// translation files already learned from, the organisation's repository list and
    /// template modules copied from it. In one transaction, so the list
    /// never shows half a rename.
    /// </summary>
    private async Task MoveRecordsAsync(OeProjectRepository repository, string oldFullName, string newFullName, CancellationToken ct)
    {
        var oldKey = oldFullName.ToLowerInvariant();
        var newKey = newFullName.ToLowerInvariant();
        var caseOnly = oldKey == newKey;

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);

        repository.Url = NewUrl(repository.Url, newFullName);
        var oldName = oldFullName.Split('/')[1];
        if (string.IsNullOrWhiteSpace(repository.DisplayName)
            || string.Equals(repository.DisplayName.Trim(), oldName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(repository.DisplayName.Trim(), oldFullName, StringComparison.OrdinalIgnoreCase))
        {
            repository.DisplayName = newFullName.Split('/')[1];
        }
        repository.Project!.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        // Anything already filed under the new name is from a repository that had it
        // before; it would collide with the rows moving in, and says nothing true now.
        if (!caseOnly)
        {
            await _db.GitHubRepositoryChecks.Where(r => r.Repository.ToLower() == newKey).ExecuteDeleteAsync(ct);
            await _db.GitHubRepositoryDrift.Where(r => r.Repository.ToLower() == newKey).ExecuteDeleteAsync(ct);
            await _db.GitHubRepositoryFileChecks.Where(r => r.Repository.ToLower() == newKey).ExecuteDeleteAsync(ct);
            await _db.GitHubUpdatePullRequests.Where(r => r.Repository.ToLower() == newKey).ExecuteDeleteAsync(ct);
            await _db.GitHubWorkbenchBranchHeads.Where(r => r.Repository == newKey).ExecuteDeleteAsync(ct);
            await _db.GitHubWorkspaceFilesOffers.Where(r => r.Repository == newKey).ExecuteDeleteAsync(ct);
            await _db.TranslationMemorySources.Where(r => r.Repository.ToLower() == newKey).ExecuteDeleteAsync(ct);
            await _db.GitHubRepositoryCandidates.Where(r => r.FullName.ToLower() == newKey).ExecuteDeleteAsync(ct);
        }

        // Some of these tables store the name lower-cased and some as GitHub spells
        // it; each row keeps the convention it was written with.
        await _db.GitHubRepositoryChecks.Where(r => r.Repository.ToLower() == oldKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Repository, r => r.Repository == oldKey ? newKey : newFullName), ct);
        await _db.GitHubRepositoryDrift.Where(r => r.Repository.ToLower() == oldKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Repository, r => r.Repository == oldKey ? newKey : newFullName), ct);
        await _db.GitHubRepositoryFileChecks.Where(r => r.Repository.ToLower() == oldKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Repository, r => r.Repository == oldKey ? newKey : newFullName), ct);
        await _db.GitHubUpdatePullRequests.Where(r => r.Repository.ToLower() == oldKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Repository, r => r.Repository == oldKey ? newKey : newFullName), ct);
        await _db.GitHubWorkbenchBranchHeads.Where(r => r.Repository == oldKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Repository, newKey), ct);
        await _db.GitHubWorkspaceFilesOffers.Where(r => r.Repository == oldKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Repository, newKey), ct);
        await _db.TranslationMemorySources.Where(r => r.Repository.ToLower() == oldKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Repository, r => r.Repository == oldKey ? newKey : newFullName), ct);
        // The organisation's repository list: matched against the solutions by address,
        // so a stale entry would list the repository as on no solution.
        var htmlUrl = $"https://github.com/{newFullName}";
        var cloneUrl = $"https://github.com/{newFullName}.git";
        await _db.GitHubRepositoryCandidates.Where(r => r.FullName.ToLower() == oldKey)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.FullName, newFullName)
                .SetProperty(r => r.HtmlUrl, htmlUrl)
                .SetProperty(r => r.CloneUrl, cloneUrl), ct);
        // Template modules copied from it: a push is matched to them by name.
        await _db.Modules.Where(m => m.SourceRepository != null && m.SourceRepository.ToLower() == oldKey)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.SourceRepository, newFullName), ct);

        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Whether an active solution other than <paramref name="projectId"/> has
    /// <paramref name="fullName"/> among its repositories. Org-scoped by the query
    /// filter; addresses are compared in memory as <c>owner/name</c>, since they are
    /// typed with and without <c>.git</c>.
    /// </summary>
    private async Task<bool> IsClaimedElsewhereAsync(int projectId, string fullName, CancellationToken ct)
    {
        var urls = await (
                from r in _db.OeProjectRepositories.AsNoTracking()
                join p in _db.OeProjects.AsNoTracking() on r.ProjectId equals p.Id
                where p.DeletedAt == null && p.Id != projectId && r.Provider == RepositoryProvider.GitHub
                select r.Url)
            .ToListAsync(ct);
        return urls.Any(u => string.Equals(DependencyDriftService.ToFullName(u), fullName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The repository's address with its new name, keeping a <c>.git</c> ending when it had one.</summary>
    internal static string NewUrl(string oldUrl, string newFullName) =>
        $"https://github.com/{newFullName}{(oldUrl.Trim().TrimEnd('/').EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? ".git" : string.Empty)}";

    /// <summary>True for an Editor or Admin (or a SiteAdmin): the people the Repositories list offers Rename to.</summary>
    private async Task<bool> IsEditorAsync(int userId, CancellationToken ct)
    {
        if (_orgContext.IsSiteAdmin) return true;
        var role = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (UserRole?)u.Role)
            .FirstOrDefaultAsync(ct);
        return role is UserRole.Editor or UserRole.Admin;
    }

    private static PlanValidationException Refuse(string message) =>
        new(new Dictionary<string, string> { [NameField] = message });
}
