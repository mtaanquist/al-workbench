using System.Text;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.Migration;

/// <summary>What the Admin asked a migration to create.</summary>
/// <param name="ReplaceSolutionId">
/// The solution of the same name to delete first, when the Admin chose to replace
/// it. Only ever one that came from an earlier migration whose repository is gone.
/// </param>
/// <param name="PinnedCommits">
/// The commit of the default branch the preview read in each repository, by
/// Azure DevOps repository id (a name can change in between). A run that finds
/// that branch has moved since, or a repository the preview did not read, stops,
/// so what is pushed is what was previewed.
/// </param>
/// <param name="Companions">
/// The repositories with no extension that get a repository of their own (#1827),
/// by Azure DevOps id; a companion left out of the list stays behind.
/// </param>
/// <param name="LockSources">
/// Make the moved Azure DevOps repositories read-only once the GitHub repository
/// holds the code (#1829). Off unless the Admin turns it on.
/// </param>
/// <param name="RenameSources">Also rename each locked repository to <c>&lt;name&gt;-ARCHIVED</c>.</param>
public sealed record MigrationCreateRequest(
    string RepositoryName,
    bool IsPrivate,
    bool AddPipelines,
    int? ReplaceSolutionId,
    IReadOnlyDictionary<string, string> PinnedCommits,
    IReadOnlyList<MigrationCompanionRequest>? Companions = null,
    bool LockSources = false,
    bool RenameSources = false)
{
    /// <summary>The companion repositories asked for; never null.</summary>
    public IReadOnlyList<MigrationCompanionRequest> CompanionRepositories => Companions ?? [];
}

/// <summary>What a migration created, for the page's success state.</summary>
/// <param name="Warnings">What GitHub or the solution refused beside the success, in words the Admin can act on.</param>
/// <param name="LockedSources">The Azure DevOps repositories that were locked, by their name before any rename.</param>
/// <param name="RenamedSources">The Azure DevOps repositories that were renamed, by their name before the rename.</param>
public sealed record MigrationOutcome(
    string RepositoryFullName,
    string RepositoryUrl,
    int? SolutionId,
    string? SolutionName,
    string? SolutionSlug,
    int FileCount,
    IReadOnlyList<string> Branches,
    IReadOnlyList<string> PipelineNames,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<MigrationCompanionOutcome>? Companions = null,
    IReadOnlyList<string>? LockedSources = null,
    IReadOnlyList<string>? RenamedSources = null)
{
    /// <summary>The companion repositories created beside it (#1827); never null.</summary>
    public IReadOnlyList<MigrationCompanionOutcome> CompanionRepositories => Companions ?? [];
}

/// <summary>The GitHub organisation a migration would create the repository in, or why it can't.</summary>
public sealed record MigrationGitHubReadiness(string? OrgLogin, string? Blocker);

/// <summary>A solution that already has the customer's name.</summary>
/// <param name="Slug">Its web address key, for a link to it; null on a row that predates slugs.</param>
/// <param name="CanJoin">
/// True when it has no GitHub repository yet: the migration adds the new repository
/// (and its pipelines) to it instead of creating a second solution. Most customers
/// were set up as solutions before their code moved to GitHub (Mads, 2026-11-04).
/// </param>
/// <param name="CanReplace">
/// True when it already has a GitHub repository, came from an earlier migration, and
/// that migration's repository is gone from GitHub, which is what makes deleting it
/// safe to offer (Mads, #1701).
/// </param>
/// <param name="OtherKind">
/// True when it is the other kind of solution: a customer's, when a shared extension
/// is moving, or a shared extension, when a customer's repositories are (#1875).
/// Neither joining nor replacing is offered then.
/// </param>
public sealed record MigrationSolutionClash(int Id, string Name, string? Slug, bool CanJoin, bool CanReplace, bool OtherKind = false);

/// <summary>
/// The last step of a migration (issue #1701): creates the GitHub repository and
/// pushes the workspace <see cref="MigrationWorkspaceBuilder"/> built into it as
/// one commit, then lets <see cref="GitHubWorkspaceRepositoryService"/> do what
/// every new repository gets: branches, branch rules, the solution and its build
/// pipelines. Records each run in <c>repository_migrations</c>.
///
/// <para><strong>One git push, not the Contents API.</strong> A customer's source
/// is thousands of files; committing them one API call each would spend the
/// installation's hourly allowance that builds and webhooks share. The push rides
/// the installation token, like every other write to a repository the app has just
/// created.</para>
/// </summary>
public sealed class RepositoryMigrationPublisher
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(30);

    private readonly GitHubWorkspaceRepositoryService _repositories;
    private readonly GitHubConnectionService _connection;
    private readonly GitHubAppClient _github;
    private readonly ProjectService _projects;
    private readonly IProcessRunner _processes;
    private readonly AzureDevOpsRepositoryLocker _locker;
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;
    private readonly ILogger<RepositoryMigrationPublisher> _logger;
    private GitHubCommitAuthor? _appAuthor;
    private bool _appAuthorLooked;

    public RepositoryMigrationPublisher(
        GitHubWorkspaceRepositoryService repositories,
        GitHubConnectionService connection,
        GitHubAppClient github,
        ProjectService projects,
        IProcessRunner processes,
        AzureDevOpsRepositoryLocker locker,
        AppDbContext db,
        TimeProvider clock,
        ILogger<RepositoryMigrationPublisher> logger)
    {
        _locker = locker;
        _clock = clock;
        _repositories = repositories;
        _connection = connection;
        _github = github;
        _projects = projects;
        _processes = processes;
        _db = db;
        _logger = logger;
    }

    /// <summary>Where the push goes. Settable so a test can push to a local repository instead of GitHub.</summary>
    internal Func<GitHubRepositorySummary, string> PushUrl { get; set; } = repository => repository.CloneUrl;

    /// <summary>
    /// Everything that would refuse <see cref="PublishAsync"/> before anything is
    /// created: the repository name, GitHub, and a solution that already has the
    /// customer's name and may not be replaced.
    /// </summary>
    /// <exception cref="PlanValidationException">Keyed to the repository-name, repository or solution field.</exception>
    public async Task CheckAsync(
        string customerName, MigrationCreateRequest request, CancellationToken ct, ProjectKind kind = ProjectKind.Customer)
    {
        var solution = await CheckSolutionAsync(customerName, request.ReplaceSolutionId, kind, ct);
        await _repositories.CheckCanCreateAsync(request.RepositoryName, solution.JoinId, ct);
        await CheckCompanionNamesAsync(request, ct);
    }

    /// <summary>
    /// Refuses a companion repository name that is already taken in the GitHub
    /// organisation, before anything is created: once the main repository exists,
    /// a companion that cannot be made is only a warning, and the Admin would have
    /// to move that repository by hand. The names themselves are checked by
    /// <see cref="RepositoryMigrationService"/>. A repository the installation
    /// cannot see is not caught here; the creation then reports it.
    /// </summary>
    private async Task CheckCompanionNamesAsync(MigrationCreateRequest request, CancellationToken ct)
    {
        if (request.CompanionRepositories.Count == 0) return;
        var connection = await _connection.GetStatusAsync(ct);
        if (connection.InstallationId is not { } installationId || connection.OrgLogin is not { } org) return;
        var token = await _github.GetInstallationTokenAsync(installationId, ct);
        var errors = new Dictionary<string, string>();
        foreach (var companion in request.CompanionRepositories)
        {
            // GitHub answers a renamed repository's old name with the new one: that name is free.
            if (await _github.GetRepositoryAsync(token, org, companion.RepositoryName, ct) is { } existing
                && string.Equals(existing.FullName, $"{org}/{companion.RepositoryName}", StringComparison.OrdinalIgnoreCase))
            {
                errors[RepositoryMigrationService.CompanionField(companion.SourceRepositoryId)] =
                    $"{org} already has a repository called {companion.RepositoryName}. Pick a different name.";
            }
        }
        if (errors.Count > 0) throw new PlanValidationException(errors);
    }

    /// <summary>
    /// Where a repository would go, and what stops one being created at all
    /// (GitHub not set up, the Admin not linked or not a member), asked when the
    /// page offers step 5 rather than after the Admin presses the button.
    /// </summary>
    public async Task<MigrationGitHubReadiness> CheckGitHubAsync(CancellationToken ct)
    {
        try
        {
            // Any legal name: only the refusals that do not depend on it can come back.
            var gate = await _repositories.CheckCanCreateAsync("migration-check", solutionId: null, ct);
            return new MigrationGitHubReadiness(gate.OrgLogin, null);
        }
        catch (PlanValidationException ex)
        {
            var status = await _connection.GetStatusAsync(ct);
            return new MigrationGitHubReadiness(status.OrgLogin, string.Join(" ", ex.Errors.Values));
        }
    }

    /// <summary>
    /// The solution that already has <paramref name="customerName"/>, if any, and
    /// whether the migration joins it or may replace it. Null when the name is free.
    /// </summary>
    public async Task<MigrationSolutionClash?> FindSolutionClashAsync(
        string customerName, CancellationToken ct, ProjectKind kind = ProjectKind.Customer)
    {
        var name = (customerName ?? string.Empty).Trim();
        if (name.Length == 0) return null;
        var lower = name.ToLowerInvariant();
        var existing = await _db.OeProjects.AsNoTracking()
            .Where(p => p.DeletedAt == null && p.Name.ToLower() == lower)
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.Slug,
                p.Kind,
                HasGitHub = p.Repositories.Any(r => r.Provider == RepositoryProvider.GitHub),
            })
            .FirstOrDefaultAsync(ct);
        if (existing is null) return null;
        if (existing.Kind != kind)
        {
            return new MigrationSolutionClash(existing.Id, existing.Name, existing.Slug, CanJoin: false, CanReplace: false, OtherKind: true);
        }
        if (!existing.HasGitHub) return new MigrationSolutionClash(existing.Id, existing.Name, existing.Slug, CanJoin: true, CanReplace: false);

        var migrated = await _db.RepositoryMigrations.AsNoTracking()
            .Where(m => m.ProjectId == existing.Id && m.Succeeded && m.RepositoryFullName != null)
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => new { FullName = m.RepositoryFullName!, m.RepositoryGitHubId })
            .FirstOrDefaultAsync(ct);
        return new MigrationSolutionClash(existing.Id, existing.Name, existing.Slug, CanJoin: false,
            CanReplace: migrated is not null
                && await RepositoryIsGoneAsync(migrated.FullName, migrated.RepositoryGitHubId, ct));
    }

    /// <summary>
    /// Creates the repository, pushes the workspace in <paramref name="workspace"/>
    /// into it, registers the solution, and records the run.
    /// </summary>
    /// <param name="commits">The commit read in each source repository, by name, for the commit message and the history.</param>
    /// <exception cref="PlanValidationException">A refusal, before or after the repository was created; the message says which.</exception>
    /// <param name="companionSources">
    /// The clones of the repositories with no extension; those the request names
    /// get a repository of their own once the main one is done (#1827).
    /// </param>
    public async Task<MigrationOutcome> PublishAsync(
        MigrationPreviewJob job, MigrationCreateRequest request, string workspace,
        IReadOnlyDictionary<string, string> commits, CancellationToken ct,
        IReadOnlyList<ClonedSource>? companionSources = null)
    {
        var plan = job.Target.Plan;
        var sources = Sources(job, commits);
        GitHubRepositorySummary? made = null;
        GitHubWorkspaceRepository created;
        RepositoryCreationGate gate;
        GitHubCommitAuthor? commitAuthor = null;
        try
        {
            var (joinId, replace) = await CheckSolutionAsync(job.Target.CustomerName, request.ReplaceSolutionId, KindOf(job.Target), ct);
            gate = await _repositories.CheckCanCreateAsync(request.RepositoryName, joinId, ct);
            await CheckCompanionNamesAsync(request, ct);
            created = await _repositories.CreateAndFillAsync(
                gate, plan, request.IsPrivate, joinId, request.AddPipelines,
                async (token, repository, standards, author, fillCt) =>
                {
                    made = repository;
                    commitAuthor = author;
                    if (request is { LockSources: true, RenameSources: true }) await PointArchiveAtRenamedAsync(job, workspace, fillCt);
                    var filled = await PushAsync(job, workspace, commits, token, repository, standards, author, fillCt,
                        (companionSources ?? []).Select(c => c.RepositoryName).ToHashSet(StringComparer.Ordinal));
                    // Only once the new repository holds the code: a refusal before
                    // this point (the name is taken, the push failed) leaves the old
                    // solution where it was.
                    if (replace is { } old) await DeleteReplacedAsync(job, old, fillCt);
                    return filled;
                },
                ct,
                KindOf(job.Target));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = ex is PlanValidationException refusal
                ? string.Join(" ", refusal.Errors.Values)
                : made is null
                    ? "The migration failed unexpectedly before the repository was created."
                    : $"The migration failed unexpectedly after {made.FullName} was created. Check it on GitHub, and delete it before you try again.";
            await RecordAsync(job, sources, made, null, false, message, ct);
            throw;
        }

        var warnings = new[] { created.StandardsWarning, created.BranchesWarning, created.SolutionWarning, created.PipelinesWarning }
            .OfType<string>()
            .ToList();
        var companions = await CreateCompanionsAsync(
            job, request, gate, commitAuthor, created.Repository, companionSources ?? [], Path.GetDirectoryName(Path.GetFullPath(workspace))!, commits, warnings, ct);

        // Only now that the code is safely on GitHub: the one change a migration
        // ever makes in Azure DevOps, and only when the Admin asked for it (#1829).
        AzureDevOpsLockResult? locked = null;
        if (request.LockSources && ct.IsCancellationRequested)
        {
            var toLock = SourcesToLock(job, (companionSources ?? []).Select(c => c.RepositoryName).ToHashSet(StringComparer.Ordinal), companions);
            warnings.Add("The Azure DevOps repositories were not locked: the server stopped. Lock them by hand in Azure DevOps.");
            if (request.RenameSources) warnings.AddRange(MissedRenames(toLock, []));
        }
        else if (request.LockSources)
        {
            locked = await LockSourcesAsync(job, request,
                (companionSources ?? []).Select(c => c.RepositoryName).ToHashSet(StringComparer.Ordinal), companions, ct);
            warnings.AddRange(locked.Warnings);
        }

        // The repository exists whatever happened above, so the run is recorded
        // even when the server is stopping.
        await RecordAsync(job, sources, created.Repository, created.SolutionId, true,
            warnings.Count == 0 ? null : string.Join(" ", warnings), CancellationToken.None, companions, locked);

        _logger.LogInformation(
            "Migration {RunId} moved {RepositoryCount} repositories from {Project} into {RepoFullName} ({FileCount} files, solution {SolutionId}).",
            job.Id, job.Repositories.Count, job.Project.DisplayName, created.Repository.FullName, created.FileCount, created.SolutionId);
        var slug = created.SolutionId is { } solutionId
            ? await _db.OeProjects.AsNoTracking().Where(p => p.Id == solutionId).Select(p => p.Slug).FirstOrDefaultAsync(CancellationToken.None)
            : null;
        return new MigrationOutcome(
            created.Repository.FullName, created.Repository.HtmlUrl, created.SolutionId, created.SolutionName, slug,
            created.FileCount, created.Branches ?? [], created.PipelineNames ?? [], warnings, companions,
            locked?.Locked ?? [], locked?.Renamed ?? []);
    }

    /// <summary>
    /// Locks the Azure DevOps repositories whose code is now on GitHub. Never
    /// throws: the repository exists, so anything at all is a warning.
    /// </summary>
    private async Task<AzureDevOpsLockResult> LockSourcesAsync(
        MigrationPreviewJob job, MigrationCreateRequest request, IReadOnlySet<string> companionSourceNames,
        IReadOnlyList<MigrationCompanionOutcome> companions, CancellationToken ct)
    {
        var toLock = SourcesToLock(job, companionSourceNames, companions);
        AzureDevOpsLockResult result;
        try
        {
            result = await _locker.LockAsync(job.Project, toLock, request.RenameSources, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Migration {RunId} could not lock the Azure DevOps repositories of {Project}.", job.Id, job.Project.DisplayName);
            result = new AzureDevOpsLockResult([], [],
                ["The Azure DevOps repositories were not locked: something went wrong on the way. Lock them by hand in Azure DevOps."], toLock.Count);
        }
        if (!request.RenameSources) return result;

        // ARCHIVE.md was pushed linking the archived names, whatever happened to
        // the renames since, so each one that did not happen needs doing by hand.
        var missed = MissedRenames(toLock, result.Renamed);
        return missed.Count == 0 ? result : result with { Warnings = [.. result.Warnings, .. missed] };
    }

    /// <summary>A "rename it by hand" line for each repository ARCHIVE.md links by an archived name it does not have yet.</summary>
    private static List<string> MissedRenames(IEnumerable<AzureDevOpsRepository> toLock, IReadOnlyCollection<string> renamed) => toLock
        .Where(r => AzureDevOpsRepositoryLocker.ArchivedName(r.Name) != r.Name && !renamed.Contains(r.Name))
        .Select(r => $"ARCHIVE.md links {r.Name} as {AzureDevOpsRepositoryLocker.ArchivedName(r.Name)}, so rename it to that in Azure DevOps.")
        .ToList();

    /// <summary>
    /// Gives each repository with no extension that the Admin kept a plain
    /// repository of its own (#1827): created beside the main one with the same
    /// visibility, holding the source's default branch as it was plus an <c>ARCHIVE.md</c>, in one
    /// commit by the same person.
    ///
    /// <para>Nothing else a new repository gets here: no template, solution,
    /// pipelines or working branches, and none of the organisation's standards.
    /// The standard ruleset can require AL Workbench's build check, which never
    /// runs on a repository that holds no AL, so it would block every pull
    /// request there.</para>
    ///
    /// <para><strong>Nothing here may throw.</strong> The main repository and its
    /// solution exist by now, so a companion that cannot be made is a warning,
    /// added to <paramref name="warnings"/>, that says what to do by hand.</para>
    /// </summary>
    private async Task<List<MigrationCompanionOutcome>> CreateCompanionsAsync(
        MigrationPreviewJob job, MigrationCreateRequest request, RepositoryCreationGate gate, GitHubCommitAuthor? author,
        GitHubRepositorySummary main, IReadOnlyList<ClonedSource> sources, string workRoot,
        IReadOnlyDictionary<string, string> commits, List<string> warnings, CancellationToken ct)
    {
        var outcomes = new List<MigrationCompanionOutcome>();
        var index = 0;
        foreach (var asked in request.CompanionRepositories)
        {
            if (ct.IsCancellationRequested)
            {
                // The main repository exists: say what was not moved rather than
                // let the stop lose the run's record.
                var name = job.Repositories.FirstOrDefault(r => string.Equals(r.Id, asked.SourceRepositoryId, StringComparison.OrdinalIgnoreCase))?.Name
                    ?? asked.SourceRepositoryId;
                warnings.Add($"{name} was not moved: the server stopped. Move it to GitHub by hand.");
                continue;
            }
            var sourceName = job.Repositories.FirstOrDefault(r => string.Equals(r.Id, asked.SourceRepositoryId, StringComparison.OrdinalIgnoreCase))?.Name;
            var source = sources.FirstOrDefault(s => s.RepositoryName == sourceName);
            if (source is null)
            {
                // The service only asks for companions the preview found; a clone
                // missing here means the run read something else.
                warnings.Add($"{sourceName ?? asked.SourceRepositoryId} was not moved: it could not be read again. Move it to GitHub by hand.");
                continue;
            }

            GitHubRepositorySummary? repository = null;
            try
            {
                var token = await _github.GetInstallationTokenAsync(gate.InstallationId, ct);
                var created = await _github.CreateOrganizationRepositoryAsync(
                    token, gate.OrgLogin, asked.RepositoryName, request.IsPrivate, description: null, ct);
                if (created.Outcome != GitHubRepositoryCreationOutcome.Created)
                {
                    warnings.Add(created.Outcome == GitHubRepositoryCreationOutcome.NameTaken
                        ? $"{source.RepositoryName} was not moved: {gate.OrgLogin} already has a repository called {asked.RepositoryName}. Move it to GitHub by hand."
                        : $"{source.RepositoryName} was not moved: GitHub would not let AL Workbench create {asked.RepositoryName}. Move it to GitHub by hand.");
                    continue;
                }
                repository = created.Repository!;

                var folder = Path.Combine(workRoot, $"companion-{index++}");
                MigrationCompanions.Copy(source, folder, _clock.GetUtcNow().UtcDateTime, job.Project, commits);
                if (request is { LockSources: true, RenameSources: true }) await PointArchiveAtRenamedAsync(job, folder, ct);
                var (fileCount, _) = await CommitAndPushAsync(folder, CompanionCommitMessage(job, source, main, commits), author, token, repository, ct);
                outcomes.Add(new MigrationCompanionOutcome(source.RepositoryName, repository.FullName, repository.HtmlUrl));
                _logger.LogInformation(
                    "Migration {RunId} moved {Repository} into its own repository {RepoFullName} ({FileCount} files).",
                    job.Id, source.RepositoryName, repository.FullName, fileCount);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                warnings.Add(repository is null
                    ? $"{source.RepositoryName} was not moved: the server stopped. Move it to GitHub by hand."
                    : $"{repository.FullName} was created, but the server stopped before the files of {source.RepositoryName} were pushed to it. Push them by hand.");
            }
            catch (Exception ex)
            {
                // Anything at all: the main repository and its solution exist, and
                // the run must still be recorded and reported as the success it is.
                _logger.LogWarning(ex, "Migration {RunId} could not move {Repository} into its own repository.", job.Id, source.RepositoryName);
                warnings.Add(repository is null
                    ? $"{source.RepositoryName} was not moved: GitHub refused to create {asked.RepositoryName}. Move it to GitHub by hand."
                    : $"{repository.FullName} was created, but the files of {source.RepositoryName} could not be pushed to it"
                      + (ex is GitStepFailedException { Detail.Length: > 0 } git ? $" ({git.Detail})" : string.Empty)
                      + ". Push them by hand, or delete the repository and move it again by hand.");
            }
        }
        return outcomes;
    }

    /// <summary>The commit names where a companion came from, and the repository it belongs beside.</summary>
    private static string CompanionCommitMessage(
        MigrationPreviewJob job, ClonedSource source, GitHubRepositorySummary main, IReadOnlyDictionary<string, string> commits)
    {
        var message = new StringBuilder();
        message.Append("Move ").Append(source.RepositoryName).AppendLine(" from Azure DevOps");
        message.AppendLine();
        message.Append("From ").Append(job.Project.WebUrl).Append(", the default branch of ").Append(source.RepositoryName);
        if (commits.TryGetValue(source.RepositoryName, out var commit)) message.Append(" at ").Append(commit);
        message.AppendLine(".");
        message.AppendLine();
        message.Append("Moved by AL Workbench with ").Append(main.FullName).Append(", for ").Append(job.Target.CustomerName).AppendLine(".");
        return message.ToString();
    }

    /// <summary>
    /// The Azure DevOps repositories a successful run locks when asked: every one
    /// whose code was moved. That is each repository that went into the main
    /// repository, plus each companion (#1827) that was created; a repository with
    /// no extension that was left behind, or whose companion failed, stays open.
    /// </summary>
    internal static IReadOnlyList<AzureDevOpsRepository> SourcesToLock(
        MigrationPreviewJob job, IReadOnlySet<string>? companionSourceNames, IReadOnlyList<MigrationCompanionOutcome>? companions)
    {
        var companionSources = companionSourceNames ?? new HashSet<string>(StringComparer.Ordinal);
        var moved = (companions ?? []).Select(c => c.SourceRepositoryName).ToHashSet(StringComparer.Ordinal);
        return job.Repositories
            .Where(r => !companionSources.Contains(r.Name) || moved.Contains(r.Name))
            .ToList();
    }

    /// <summary>
    /// Records a migration run that stopped before it reached GitHub (main moved,
    /// a repository could not be read again), so Earlier migrations shows every
    /// run the Admin started.
    /// </summary>
    public Task RecordStoppedAsync(MigrationPreviewJob job, IReadOnlyDictionary<string, string> commits, string message, CancellationToken ct) =>
        RecordAsync(job, Sources(job, commits), null, null, false, message, ct);

    private static string Sources(MigrationPreviewJob job, IReadOnlyDictionary<string, string> commits) =>
        string.Join("\n", job.Repositories.Select(r => $"{r.Name}@{commits.GetValueOrDefault(r.Name) ?? "?"}"));

    private async Task DeleteReplacedAsync(MigrationPreviewJob job, MigrationSolutionClash old, CancellationToken ct)
    {
        await _projects.SoftDeleteProjectAsync(old.Id, ct);
        _logger.LogInformation(
            "Migration {RunId} deleted solution {SolutionId} ({Name}), which came from an earlier migration whose repository is gone.",
            job.Id, old.Id, old.Name);
    }

    /// <summary>
    /// Where the repository goes: <c>JoinId</c> is an existing solution with no
    /// GitHub repository to add it to, <c>Replace</c> the solution to delete once
    /// the new repository holds the code when the Admin chose to replace one, and
    /// neither means a new solution. Refuses any other clash.
    /// </summary>
    private async Task<(int? JoinId, MigrationSolutionClash? Replace)> CheckSolutionAsync(
        string customerName, int? replaceSolutionId, ProjectKind kind, CancellationToken ct)
    {
        var clash = await FindSolutionClashAsync(customerName, ct, kind);
        if (clash is null) return (null, null);
        if (clash.OtherKind)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                [RepositoryMigrationService.SolutionField] = OtherKindMessage(clash.Name, kind),
            });
        }
        if (clash.CanJoin) return (clash.Id, null);
        if (clash.CanReplace && replaceSolutionId == clash.Id) return (null, clash);
        throw new PlanValidationException(new Dictionary<string, string>
        {
            [RepositoryMigrationService.SolutionField] = clash.CanReplace
                ? $"A solution called {clash.Name} already exists, from an earlier migration whose repository has since been deleted. "
                  + "Turn on Replace the existing solution to delete it and its pipelines, or use another customer name."
                : $"A solution called {clash.Name} already exists and already has a GitHub repository. Use another customer name, "
                  + "or remove that repository from the solution first.",
        });
    }

    /// <summary>The kind of solution a migration of <paramref name="target"/> creates or joins.</summary>
    public static ProjectKind KindOf(MigrationTarget target) =>
        target.IsSharedExtension ? ProjectKind.SharedExtension : ProjectKind.Customer;

    /// <summary>Why a solution of the other kind can't take the new repository.</summary>
    public static string OtherKindMessage(string name, ProjectKind moving) => moving == ProjectKind.SharedExtension
        ? $"{name} is a customer's solution, so a shared extension can't be added to it. Use another name."
        : $"{name} is a shared extension, so a customer's repository can't be added to it. Use another customer name.";

    /// <summary>
    /// The fill: the organisation's standard files laid over the workspace, one
    /// commit naming every source repository and commit, and one push to the
    /// default branch on the installation token.
    /// </summary>
    private async Task<RepositoryFillResult> PushAsync(
        MigrationPreviewJob job, string workspace, IReadOnlyDictionary<string, string> commits,
        string token, GitHubRepositorySummary repository, IReadOnlyList<GitHubRepositoryStandardFile> standards,
        GitHubCommitAuthor? author, CancellationToken ct, IReadOnlySet<string> notHere)
    {
        foreach (var standard in standards)
        {
            var path = Path.GetFullPath(Path.Combine(workspace, standard.Path));
            if (!path.StartsWith(Path.GetFullPath(workspace) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, standard.Content, ct);
        }

        // --force on add: the preview already removed what the template's
        // .gitignore leaves out of the moved extensions, and whatever is left is
        // what the preview listed - including template files and standard files
        // that a .gitignore (perhaps a standard one) would otherwise skip.
        (int FileCount, string Head) pushed;
        try
        {
            pushed = await CommitAndPushAsync(workspace, CommitMessage(job, commits, notHere), author, token, repository, ct);
        }
        catch (GitStepFailedException failed)
        {
            throw Refused(failed.Detail, repository);
        }
        return new RepositoryFillResult(pushed.FileCount, standards.Count, pushed.Head);
    }

    /// <summary>
    /// Commits everything in <paramref name="folder"/> as one commit by
    /// <paramref name="author"/> and pushes it to the default branch of
    /// <paramref name="repository"/> on the installation token.
    /// </summary>
    /// <exception cref="GitStepFailedException">A git step failed; carries what git said, without the token.</exception>
    private async Task<(int FileCount, string Head)> CommitAndPushAsync(
        string folder, string message, GitHubCommitAuthor? author, string token, GitHubRepositorySummary repository, CancellationToken ct)
    {
        var git = RepositoryMigrationPreviewer.GitPath();
        // The app's bot account is the author (Mads, 2026-12-21): a migration is a
        // machine copy of code others wrote. The person who ran it stays on the
        // commit as a co-author, and on the history row and in the audit log.
        var app = await AppAuthorAsync(token, ct);
        var name = app?.Name ?? author?.Name ?? "AL Workbench";
        var email = app?.Email ?? author?.Email ?? "noreply@users.noreply.github.com";
        if (app is not null && author is not null)
        {
            message = $"{message.TrimEnd()}\n\nCo-authored-by: {author.Name} <{author.Email}>";
        }
        string[] identity = ["-c", $"user.name={name}", "-c", $"user.email={email}", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false"];

        await RunAsync(git, ["init", "--quiet", "--initial-branch", repository.DefaultBranch, folder], folder, null, token, repository, ct);
        await RunAsync(git, [.. identity, "-C", folder, "add", "--all", "--force"], folder, null, token, repository, ct);
        await RunAsync(git, [.. identity, "-C", folder, "commit", "--quiet", "--no-verify", "--allow-empty", "-m", message], folder, null, token, repository, ct);
        var listed = await RunAsync(git, ["-C", folder, "ls-files", "-z"], folder, null, token, repository, ct);
        var fileCount = listed.Split('\0', StringSplitOptions.RemoveEmptyEntries).Length;
        await RunAsync(git, ["-C", folder, "push", "--quiet", PushUrl(repository), $"HEAD:refs/heads/{repository.DefaultBranch}"],
            folder, ProjectBuildService.GitAuthEnv(RepositoryProvider.GitHub, token), token, repository, ct);
        var head = (await RunAsync(git, ["-C", folder, "rev-parse", "HEAD"], folder, null, token, repository, ct)).Trim();

        _logger.LogInformation("Pushed {FileCount} files to {RepoFullName} at {Commit}.", fileCount, repository.FullName, head);
        return (fileCount, head);
    }

    /// <summary>
    /// The GitHub App's bot account as a commit author, <c>{slug}[bot]</c> with
    /// the noreply address GitHub links to it, or null when it cannot be looked
    /// up: the commit is then the person's, as New Workspace's are. Looked up
    /// once per run, since the main repository and each companion share it.
    /// </summary>
    private async Task<GitHubCommitAuthor?> AppAuthorAsync(string token, CancellationToken ct)
    {
        if (_appAuthorLooked) return _appAuthor;
        _appAuthorLooked = true;
        try
        {
            // GitHub's own answer first: the saved slug goes stale when the App is
            // renamed, and the bot account follows the new name (#1862).
            var saved = (await _connection.GetStatusAsync(ct)).AppSlug;
            var slug = await CurrentAppSlugAsync(ct) ?? saved;
            if (string.IsNullOrWhiteSpace(slug))
            {
                _logger.LogWarning("The GitHub App's name is not known; the migration commit is the person's.");
                return null;
            }
            if (saved is not null && !string.Equals(saved, slug, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("The GitHub App is called {AppSlug} on GitHub but {SavedSlug} in the site settings; update the settings.", slug, saved);
            }
            var bot = await _github.GetUserAsync(token, $"{slug}[bot]", ct);
            if (bot is null)
            {
                _logger.LogWarning("GitHub has no bot account for the app {AppSlug}; the migration commit is the person's.", slug);
                return null;
            }
            _appAuthor = new GitHubCommitAuthor(bot.Login, $"{bot.Id}+{bot.Login}@users.noreply.github.com");
        }
        catch (GitHubApiException ex)
        {
            _logger.LogWarning(ex, "Could not look up the GitHub App's bot account; the migration commit is the person's.");
        }
        return _appAuthor;
    }

    private async Task<string?> CurrentAppSlugAsync(CancellationToken ct)
    {
        try
        {
            return await _github.GetAppSlugAsync(ct);
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException)
        {
            _logger.LogWarning(ex, "Could not ask GitHub for the App's name; using the one in the site settings.");
            return null;
        }
    }

    /// <summary>
    /// The repositories are renamed after the push, so <c>ARCHIVE.md</c> links the
    /// names they are about to get rather than names that will stop resolving.
    /// </summary>
    private static async Task PointArchiveAtRenamedAsync(MigrationPreviewJob job, string workspace, CancellationToken ct)
    {
        var path = Path.Combine(workspace, MigrationWorkspaceBuilder.ArchiveFile);
        if (!File.Exists(path)) return;
        var text = await File.ReadAllTextAsync(path, ct);
        // Every source: a link to one that ends up not renamed is not in this file.
        foreach (var repository in job.Repositories)
        {
            var archived = AzureDevOpsRepositoryLocker.ArchivedName(repository.Name);
            if (archived == repository.Name) continue;
            var renamedUrl = $"{job.Project.WebUrl}/_git/{Uri.EscapeDataString(archived)}";
            text = text.Replace($"]({repository.WebUrl})", $"]({renamedUrl})", StringComparison.Ordinal)
                .Replace($"]({repository.WebUrl}/commit/", $"]({renamedUrl}/commit/", StringComparison.Ordinal);
        }
        await File.WriteAllTextAsync(path, text, ct);
    }

    private async Task<string> RunAsync(
        string git, string[] args, string workDir, IReadOnlyDictionary<string, string>? env, string token,
        GitHubRepositorySummary repository, CancellationToken ct)
    {
        var result = await _processes.RunAsync(new ProcessRunRequest(git, args, workDir, env, GitTimeout), ct);
        if (result.Succeeded) return result.StdOut;

        var detail = RepositoryMigrationPreviewer.GitDetail(result, token);
        _logger.LogWarning("git {Step} for {RepoFullName} failed (exit {Exit}): {Detail}", args.FirstOrDefault(a => !a.StartsWith('-') && !a.Contains('=') && a != workDir), repository.FullName, result.ExitCode, detail);
        throw new GitStepFailedException(detail);
    }

    /// <summary>A git step of a push that failed, with what git said (token removed).</summary>
    private sealed class GitStepFailedException : Exception
    {
        public GitStepFailedException(string detail) : base("A git step of the migration push failed.")
        {
            Detail = detail;
        }

        public string Detail { get; }
    }

    /// <summary>The refusal a failed push of the main repository gives, in words the Admin can act on.</summary>
    private static PlanValidationException Refused(string detail, GitHubRepositorySummary repository)
    {
        if (detail.Contains("GH013", StringComparison.Ordinal) || detail.Contains("protected branch", StringComparison.OrdinalIgnoreCase))
        {
            // The organisation's branch rules refused the push; running again
            // fails the same way until an owner lets the app past them.
            return new PlanValidationException(new Dictionary<string, string>
            {
                [GitHubWorkspaceRepositoryService.RepositoryField] =
                    $"The branch rules in your GitHub organisation would not let AL Workbench push to {repository.DefaultBranch}. "
                    + "An owner of the organisation can fix that under Repository → Rulesets: open the ruleset that covers "
                    + $"{repository.DefaultBranch} and add AL Workbench to its bypass list. Then delete {repository.FullName} on GitHub and migrate again.",
            });
        }
        return new PlanValidationException(new Dictionary<string, string>
        {
            [GitHubWorkspaceRepositoryService.RepositoryField] =
                $"{repository.FullName} was created, but the files could not be pushed to it"
                + (detail.Length > 0 ? $" ({detail})" : string.Empty)
                + $". Delete {repository.FullName} on GitHub, then migrate again.",
        });
    }

    /// <summary>The commit names where everything came from, so the repository records it.</summary>
    /// <param name="notHere">Repositories with no extension, which did not go into this one (#1827).</param>
    private static string CommitMessage(MigrationPreviewJob job, IReadOnlyDictionary<string, string> commits, IReadOnlySet<string> notHere)
    {
        var message = new StringBuilder();
        message.Append("Move ").Append(job.Target.CustomerName).AppendLine(" from Azure DevOps");
        message.AppendLine();
        message.Append("From ").Append(job.Project.WebUrl).AppendLine(", the default branch of:");
        foreach (var repository in job.Repositories.Where(r => !notHere.Contains(r.Name)))
        {
            message.Append("- ").Append(repository.Name);
            if (commits.TryGetValue(repository.Name, out var commit)) message.Append(" at ").Append(commit);
            message.AppendLine();
        }
        message.AppendLine();
        message.Append("Laid out by the ").Append(job.Target.TemplateName).AppendLine(" template in AL Workbench.");
        return message.ToString();
    }

    /// <summary>
    /// Whether the repository an earlier migration created is gone from the
    /// connected GitHub organisation. Asked by GitHub's number for it when the
    /// history row has one, so a renamed repository is not taken for a deleted
    /// one; by name on rows from before the number was kept.
    /// </summary>
    private async Task<bool> RepositoryIsGoneAsync(string fullName, long? gitHubId, CancellationToken ct)
    {
        var parts = fullName.Split('/', 2);
        if (parts.Length != 2) return false;
        var connection = await _connection.GetStatusAsync(ct);
        if (connection.InstallationId is not { } installationId) return false;
        // Another GitHub organisation's repository is merely out of sight of this
        // installation, not gone, so it never makes a solution replaceable.
        if (!string.Equals(parts[0], connection.OrgLogin, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var token = await _github.GetInstallationTokenAsync(installationId, ct);
            // The app made this repository, so it can always see it while it exists.
            var found = gitHubId is { } id
                ? await _github.GetRepositoryByIdAsync(token, id, ct)
                : await _github.GetRepositoryAsync(token, parts[0], parts[1], ct);
            return found is null;
        }
        catch (GitHubApiException ex)
        {
            _logger.LogWarning(ex, "Could not ask GitHub whether {RepoFullName} still exists.", fullName);
            return false;
        }
    }

    private async Task RecordAsync(
        MigrationPreviewJob job, string sources, GitHubRepositorySummary? repository, int? solutionId, bool succeeded,
        string? message, CancellationToken ct, IReadOnlyList<MigrationCompanionOutcome>? companions = null,
        AzureDevOpsLockResult? locked = null)
    {
        try
        {
            // A failure inside the creation can leave unsaved entities behind on
            // this run's own context; only the history row should be saved here.
            _db.ChangeTracker.Clear();
            _db.RepositoryMigrations.Add(new RepositoryMigration
            {
                OrganizationId = job.Identity.OrganizationId,
                CreatedByUserId = job.Identity.UserId,
                CreatedAt = _clock.GetUtcNow().UtcDateTime,
                SourceProject = job.Project.DisplayName,
                SourceProjectUrl = job.Project.WebUrl,
                Sources = sources,
                SourceRepositoryIds = string.Join("\n", job.Repositories.Select(r => r.Id)),
                CustomerName = job.Target.CustomerName,
                ShortName = string.IsNullOrWhiteSpace(job.Target.Plan.ShortName) ? null : job.Target.Plan.ShortName,
                TemplateKey = job.Target.TemplateKey,
                AddTemplateExtensions = job.Target.AddTemplateExtensions,
                SharedExtension = job.Target.IsSharedExtension,
                RepositoryFullName = repository?.FullName,
                RepositoryUrl = repository?.HtmlUrl,
                RepositoryGitHubId = repository?.Id,
                CompanionRepositories = companions is { Count: > 0 }
                    ? string.Join("\n", companions.Select(c => c.RepositoryFullName))
                    : null,
                ProjectId = solutionId,
                Succeeded = succeeded,
                Message = message,
                SourcesLocked = locked is { AllLocked: true },
                // "Locked and renamed" only when every repository was both.
                SourcesRenamed = locked is { AllLocked: true } && (locked.Renamed.Count > 0 || job.Create is { RenameSources: true })
                    && locked.Locked.All(n => locked.Renamed.Contains(n) || AzureDevOpsRepositoryLocker.ArchivedName(n) == n),
            });
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            // InvalidOperationException: the context is unusable after a failed
            // operation inside the creation.
            // The repository exists either way; a lost history row is not worth failing the run over.
            _logger.LogWarning(ex, "Could not record migration {RunId} in the history.", job.Id);
        }
    }
}
