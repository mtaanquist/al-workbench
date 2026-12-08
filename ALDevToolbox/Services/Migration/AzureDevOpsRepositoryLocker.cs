using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Account;

namespace ALDevToolbox.Services.Migration;

/// <summary>What locking the moved Azure DevOps repositories did.</summary>
/// <param name="Locked">The repositories nobody can push to any more, by name before any rename.</param>
/// <param name="Renamed">The repositories renamed to their archived name, by name before the rename.</param>
/// <param name="Warnings">What could not be done, in words the Admin can act on.</param>
/// <param name="Asked">How many repositories were to be locked.</param>
public sealed record AzureDevOpsLockResult(
    IReadOnlyList<string> Locked,
    IReadOnlyList<string> Renamed,
    IReadOnlyList<string> Warnings,
    int Asked = 0)
{
    /// <summary>True when every repository that was to be locked is.</summary>
    public bool AllLocked => Asked > 0 && Locked.Count == Asked;
}

/// <summary>
/// Makes the Azure DevOps repositories a migration moved read-only, and
/// optionally renames them to <c>&lt;name&gt;-ARCHIVED</c> (issue #1829): what
/// Admins did by hand with a PowerShell script after each move. On the Git
/// Repositories namespace it denies <see cref="DenyBits"/> to every group in the
/// project and every Build Service identity, so neither people nor pipelines can
/// push. Reading and cloning stay as they are.
///
/// <para>The one thing Migrate repositories ever changes in Azure DevOps, and only
/// when the Admin asks for it. Manage permissions is deliberately not denied, so
/// anyone who can manage the repository's security can undo the lock there.</para>
///
/// <para>Always with the acting Admin's own Azure DevOps token, so it can only do
/// what that person may do in Azure DevOps.</para>
/// </summary>
public sealed class AzureDevOpsRepositoryLocker
{
    /// <summary>
    /// Contribute 4, Force push 8, Create branch 16, Create tag 32, Manage notes 64,
    /// Bypass policies when pushing 128, Contribute to pull requests 16384, Bypass
    /// policies when completing pull requests 32768. Not Manage permissions 8192.
    /// </summary>
    public const int DenyBits = 4 | 8 | 16 | 32 | 64 | 128 | 16384 | 32768;

    /// <summary>The permission the Admin needs on each repository to lock it.</summary>
    public const int ManagePermissionsBit = 8192;

    /// <summary>The permission the Admin needs on each repository to rename it.</summary>
    public const int RenameRepositoryBit = 1024;

    /// <summary>What a renamed repository's name ends with.</summary>
    public const string ArchivedSuffix = "-ARCHIVED";

    private const string SecurityScope = "Security (Manage)";
    private const string GraphScope = "Graph (Read)";
    private const string IdentityScope = "Identity (Read)";
    private const string CodeManageScope = "Code (Read, write & manage)";

    private readonly AzureDevOpsClient _azureDevOps;
    private readonly UserRepositoryTokenService _tokens;
    private readonly ILogger<AzureDevOpsRepositoryLocker> _logger;

    public AzureDevOpsRepositoryLocker(
        AzureDevOpsClient azureDevOps,
        UserRepositoryTokenService tokens,
        ILogger<AzureDevOpsRepositoryLocker> logger)
    {
        _azureDevOps = azureDevOps;
        _tokens = tokens;
        _logger = logger;
    }

    /// <summary>The name a repository gets when it is renamed; unchanged when it already ends with <see cref="ArchivedSuffix"/>.</summary>
    public static string ArchivedName(string name) =>
        name.EndsWith(ArchivedSuffix, StringComparison.OrdinalIgnoreCase) ? name : name + ArchivedSuffix;

    /// <summary>The repository's security token in the Git Repositories namespace.</summary>
    public static string SecurityToken(string projectId, string repositoryId) => $"repoV2/{projectId}/{repositoryId}";

    /// <summary>
    /// Why <paramref name="repositories"/> could not be locked (and renamed, when
    /// <paramref name="rename"/>) with the acting person's token, or null when they
    /// can. Asked before anything is created, so a missing scope or permission is
    /// said up front rather than after the GitHub repository exists. Changes nothing.
    /// </summary>
    public async Task<string?> CheckAsync(
        AzureDevOpsProject project, IReadOnlyList<AzureDevOpsRepository> repositories, bool rename, CancellationToken ct)
    {
        var token = await _tokens.ResolveTokenAsync(RepositoryProvider.AzureDevOps, ct);
        if (string.IsNullOrEmpty(token))
        {
            return "You don't have an Azure DevOps token any more. Add one under Account → Repository access.";
        }
        try
        {
            await PrepareAsync(project, repositories, rename, token, ct);
            return null;
        }
        catch (Exception ex) when (ex is AzureDevOpsApiException or LockRefusedException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Locks <paramref name="repositories"/>, then renames each one that was locked
    /// when <paramref name="rename"/>. Never throws for something Azure DevOps
    /// refused: the repository on GitHub already exists, so a refusal is a warning.
    /// </summary>
    public async Task<AzureDevOpsLockResult> LockAsync(
        AzureDevOpsProject project, IReadOnlyList<AzureDevOpsRepository> repositories, bool rename, CancellationToken ct)
    {
        var locked = new List<string>();
        var renamed = new List<string>();
        var warnings = new List<string>();
        if (repositories.Count == 0) return new AzureDevOpsLockResult(locked, renamed, warnings, repositories.Count);

        var token = await _tokens.ResolveTokenAsync(RepositoryProvider.AzureDevOps, ct);
        if (string.IsNullOrEmpty(token))
        {
            warnings.Add("The Azure DevOps repositories were not locked: your Azure DevOps token is gone. Lock them by hand in Azure DevOps.");
            return new AzureDevOpsLockResult(locked, renamed, warnings, repositories.Count);
        }

        IReadOnlyList<string> descriptors;
        try
        {
            descriptors = await PrepareAsync(project, repositories, rename, token, ct);
        }
        catch (Exception ex) when (ex is AzureDevOpsApiException or LockRefusedException)
        {
            warnings.Add("The Azure DevOps repositories were not locked: " + ex.Message);
            return new AzureDevOpsLockResult(locked, renamed, warnings, repositories.Count);
        }

        foreach (var repository in repositories)
        {
            try
            {
                await _azureDevOps.DenyAsync(project, SecurityToken(repository.ProjectId!, repository.Id), descriptors, DenyBits,
                    token, SecurityScope, ct);
                locked.Add(repository.Name);
            }
            catch (AzureDevOpsApiException ex)
            {
                warnings.Add($"{repository.Name} in Azure DevOps was not locked: {ex.Message}");
                continue;
            }

            var archived = ArchivedName(repository.Name);
            if (!rename || archived == repository.Name) continue;
            try
            {
                await _azureDevOps.RenameRepositoryAsync(project, repository.Id, archived, token, CodeManageScope, ct);
                renamed.Add(repository.Name);
            }
            catch (AzureDevOpsApiException ex)
            {
                warnings.Add($"{repository.Name} in Azure DevOps was locked but not renamed: {ex.Message} "
                    + $"The new repository's ARCHIVE.md links it as {archived}, so rename it to that in Azure DevOps.");
            }
        }

        _logger.LogInformation(
            "Locked {LockedCount} of {RepositoryCount} Azure DevOps repositories in {Project} for {SubjectCount} groups and service accounts; renamed {RenamedCount}.",
            locked.Count, repositories.Count, project.DisplayName, descriptors.Count, renamed.Count);
        return new AzureDevOpsLockResult(locked, renamed, warnings, repositories.Count);
    }

    /// <summary>
    /// Everything up to the first write: the scopes and permissions locking needs,
    /// a free name for each rename, and the identities to deny, which it returns.
    /// </summary>
    private async Task<IReadOnlyList<string>> PrepareAsync(
        AzureDevOpsProject project, IReadOnlyList<AzureDevOpsRepository> repositories, bool rename, string token, CancellationToken ct)
    {
        var projectIds = repositories.Select(r => r.ProjectId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (projectIds is not [{ Length: > 0 } projectId])
        {
            throw new LockRefusedException("Azure DevOps did not say which project the repositories are in. Show the repositories again and retry.");
        }

        if (rename)
        {
            var listed = await _azureDevOps.ListRepositoriesAsync(project, token, ct);
            // A name stays taken unless its holder is renamed away in this run;
            // one that already ends in the suffix keeps its name.
            var renamedAway = repositories.Where(r => ArchivedName(r.Name) != r.Name).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var takenNames = listed.Where(l => !renamedAway.Contains(l.Id)).Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var taken = repositories
                .Where(r => renamedAway.Contains(r.Id) && takenNames.Contains(ArchivedName(r.Name)))
                .Select(r => ArchivedName(r.Name))
                .ToList();
            if (taken.Count > 0)
            {
                throw new LockRefusedException(
                    $"{Join(taken)} already {(taken.Count == 1 ? "exists" : "exist")} in Azure DevOps, so the repositories can't be renamed. "
                    + "Turn off the rename, or rename or delete the old one in Azure DevOps first.");
            }
        }

        var tokens = repositories.Select(r => SecurityToken(projectId, r.Id)).ToList();
        await RequirePermissionAsync(project, repositories, tokens, ManagePermissionsBit, "Manage permissions", "locked", token, ct);
        if (rename)
        {
            await RequirePermissionAsync(project, repositories, tokens, RenameRepositoryBit, "Rename repository", "renamed", token, ct);
        }

        var scope = await _azureDevOps.GetScopeDescriptorAsync(project, projectId, token, GraphScope, ct);
        var groups = await _azureDevOps.ListGroupsAsync(project, scope, token, GraphScope, ct);
        var services = (await _azureDevOps.ListServiceIdentitiesAsync(project, token, GraphScope, ct))
            // A Build Service account's principal name is a GUID; its domain and
            // display name are what say what it is.
            .Where(IsBuildService)
            .ToList();
        if (groups.Count == 0)
        {
            throw new LockRefusedException("Azure DevOps listed no groups in the project, so there is nobody to lock out. Lock the repositories by hand.");
        }

        var subjects = groups.Concat(services).Select(s => s.Descriptor).Distinct(StringComparer.Ordinal).ToList();
        var resolved = await _azureDevOps.ResolveIdentityDescriptorsAsync(project, subjects, token, IdentityScope, ct);
        var missing = subjects.Count(s => !resolved.ContainsKey(s));
        if (missing > 0)
        {
            // Locking only some of them would leave a way in that looks closed.
            throw new LockRefusedException(
                $"Azure DevOps could not look up {missing} of the project's groups and build service accounts. Try again in a moment.");
        }
        return resolved.Values.Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool IsBuildService(AzureDevOpsSubject subject) =>
        string.Equals(subject.Domain, "Build", StringComparison.OrdinalIgnoreCase)
        || (subject.DisplayName?.Contains("Build Service", StringComparison.OrdinalIgnoreCase) ?? false);

    private async Task RequirePermissionAsync(
        AzureDevOpsProject project, IReadOnlyList<AzureDevOpsRepository> repositories, IReadOnlyList<string> tokens, int bit,
        string permission, string done, string token, CancellationToken ct)
    {
        var allowed = await _azureDevOps.HasPermissionsAsync(project, tokens, bit, token, SecurityScope, ct);
        var refused = repositories.Where((_, i) => !allowed[i]).Select(r => r.Name).ToList();
        if (refused.Count > 0)
        {
            throw new LockRefusedException(
                $"You don't have the \"{permission}\" permission on {Join(refused)} in Azure DevOps, so {(refused.Count == 1 ? "it" : "they")} can't be {done}. "
                + "A Project Administrator can give it to you under Project settings → Repositories → Security.");
        }
    }

    private static string Join(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    /// <summary>A reason not to lock that is not Azure DevOps refusing a call.</summary>
    private sealed class LockRefusedException(string message) : Exception(message);
}
