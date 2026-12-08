using System.Text;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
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
/// The commit of <c>main</c> the preview read in each repository, by Azure
/// DevOps repository id (a name can change in between). A run that finds
/// <c>main</c> has moved since, or a repository the preview did not read, stops,
/// so what is pushed is what was previewed.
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
    bool LockSources = false,
    bool RenameSources = false);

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
    IReadOnlyList<string>? LockedSources = null,
    IReadOnlyList<string>? RenamedSources = null);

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
public sealed record MigrationSolutionClash(int Id, string Name, string? Slug, bool CanJoin, bool CanReplace);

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
    public async Task CheckAsync(string customerName, MigrationCreateRequest request, CancellationToken ct)
    {
        var solution = await CheckSolutionAsync(customerName, request.ReplaceSolutionId, ct);
        await _repositories.CheckCanCreateAsync(request.RepositoryName, solution.JoinId, ct);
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
    public async Task<MigrationSolutionClash?> FindSolutionClashAsync(string customerName, CancellationToken ct)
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
                HasGitHub = p.Repositories.Any(r => r.Provider == RepositoryProvider.GitHub),
            })
            .FirstOrDefaultAsync(ct);
        if (existing is null) return null;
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
    public async Task<MigrationOutcome> PublishAsync(
        MigrationPreviewJob job, MigrationCreateRequest request, string workspace,
        IReadOnlyDictionary<string, string> commits, CancellationToken ct)
    {
        var plan = job.Target.Plan;
        var sources = Sources(job, commits);
        GitHubRepositorySummary? made = null;
        GitHubWorkspaceRepository created;
        try
        {
            var (joinId, replace) = await CheckSolutionAsync(job.Target.CustomerName, request.ReplaceSolutionId, ct);
            var gate = await _repositories.CheckCanCreateAsync(request.RepositoryName, joinId, ct);
            created = await _repositories.CreateAndFillAsync(
                gate, plan, request.IsPrivate, joinId, request.AddPipelines,
                async (token, repository, standards, author, fillCt) =>
                {
                    made = repository;
                    if (request is { LockSources: true, RenameSources: true }) await PointArchiveAtRenamedAsync(job, workspace, fillCt);
                    var filled = await PushAsync(job, workspace, commits, token, repository, standards, author, fillCt);
                    // Only once the new repository holds the code: a refusal before
                    // this point (the name is taken, the push failed) leaves the old
                    // solution where it was.
                    if (replace is { } old) await DeleteReplacedAsync(job, old, fillCt);
                    return filled;
                },
                ct);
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

        // Only now that the code is safely on GitHub: the one change a migration
        // ever makes in Azure DevOps, and only when the Admin asked for it (#1829).
        AzureDevOpsLockResult? locked = null;
        if (request.LockSources)
        {
            locked = await _locker.LockAsync(job.Project, SourcesToLock(job), request.RenameSources, ct);
            warnings.AddRange(locked.Warnings);
        }

        await RecordAsync(job, sources, created.Repository, created.SolutionId, true,
            warnings.Count == 0 ? null : string.Join(" ", warnings), ct, locked);

        _logger.LogInformation(
            "Migration {RunId} moved {RepositoryCount} repositories from {Project} into {RepoFullName} ({FileCount} files, solution {SolutionId}).",
            job.Id, job.Repositories.Count, job.Project.DisplayName, created.Repository.FullName, created.FileCount, created.SolutionId);
        var slug = created.SolutionId is { } solutionId
            ? await _db.OeProjects.AsNoTracking().Where(p => p.Id == solutionId).Select(p => p.Slug).FirstOrDefaultAsync(ct)
            : null;
        return new MigrationOutcome(
            created.Repository.FullName, created.Repository.HtmlUrl, created.SolutionId, created.SolutionName, slug,
            created.FileCount, created.Branches ?? [], created.PipelineNames ?? [], warnings,
            locked?.Locked ?? [], locked?.Renamed ?? []);
    }

    /// <summary>
    /// The Azure DevOps repositories a successful run locks when asked: every one
    /// whose code was moved. The one place to change when a run can leave some behind.
    /// </summary>
    internal static IReadOnlyList<AzureDevOpsRepository> SourcesToLock(MigrationPreviewJob job) => job.Repositories;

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
        string customerName, int? replaceSolutionId, CancellationToken ct)
    {
        var clash = await FindSolutionClashAsync(customerName, ct);
        if (clash is null) return (null, null);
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

    /// <summary>
    /// The fill: the organisation's standard files laid over the workspace, one
    /// commit naming every source repository and commit, and one push to the
    /// default branch on the installation token.
    /// </summary>
    private async Task<RepositoryFillResult> PushAsync(
        MigrationPreviewJob job, string workspace, IReadOnlyDictionary<string, string> commits,
        string token, GitHubRepositorySummary repository, IReadOnlyList<GitHubRepositoryStandardFile> standards,
        GitHubCommitAuthor? author, CancellationToken ct)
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
        var git = RepositoryMigrationPreviewer.GitPath();
        var name = author?.Name ?? "AL Workbench";
        var email = author?.Email ?? "noreply@users.noreply.github.com";
        string[] identity = ["-c", $"user.name={name}", "-c", $"user.email={email}", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false"];

        await RunAsync(git, ["init", "--quiet", "--initial-branch", repository.DefaultBranch, workspace], workspace, null, token, repository, ct);
        await RunAsync(git, [.. identity, "-C", workspace, "add", "--all", "--force"], workspace, null, token, repository, ct);
        await RunAsync(git, [.. identity, "-C", workspace, "commit", "--quiet", "--no-verify", "-m", CommitMessage(job, commits)], workspace, null, token, repository, ct);
        var listed = await RunAsync(git, ["-C", workspace, "ls-files", "-z"], workspace, null, token, repository, ct);
        var fileCount = listed.Split('\0', StringSplitOptions.RemoveEmptyEntries).Length;
        await RunAsync(git, ["-C", workspace, "push", "--quiet", PushUrl(repository), $"HEAD:refs/heads/{repository.DefaultBranch}"],
            workspace, ProjectBuildService.GitAuthEnv(RepositoryProvider.GitHub, token), token, repository, ct);
        var head = (await RunAsync(git, ["-C", workspace, "rev-parse", "HEAD"], workspace, null, token, repository, ct)).Trim();

        _logger.LogInformation("Pushed {FileCount} files to {RepoFullName} at {Commit}.", fileCount, repository.FullName, head);
        return new RepositoryFillResult(fileCount, standards.Count, head);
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
        foreach (var repository in SourcesToLock(job))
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
        if (detail.Contains("GH013", StringComparison.Ordinal) || detail.Contains("protected branch", StringComparison.OrdinalIgnoreCase))
        {
            // The organisation's branch rules refused the push; running again
            // fails the same way until an owner lets the app past them.
            throw new PlanValidationException(new Dictionary<string, string>
            {
                [GitHubWorkspaceRepositoryService.RepositoryField] =
                    $"The branch rules in your GitHub organisation would not let AL Workbench push to {repository.DefaultBranch}. "
                    + "An owner of the organisation can fix that under Repository → Rulesets: open the ruleset that covers "
                    + $"{repository.DefaultBranch} and add AL Workbench to its bypass list. Then delete {repository.FullName} on GitHub and migrate again.",
            });
        }
        throw new PlanValidationException(new Dictionary<string, string>
        {
            [GitHubWorkspaceRepositoryService.RepositoryField] =
                $"{repository.FullName} was created, but the files could not be pushed to it"
                + (detail.Length > 0 ? $" ({detail})" : string.Empty)
                + $". Delete {repository.FullName} on GitHub, then migrate again.",
        });
    }

    /// <summary>The commit names where everything came from, so the repository records it.</summary>
    private static string CommitMessage(MigrationPreviewJob job, IReadOnlyDictionary<string, string> commits)
    {
        var message = new StringBuilder();
        message.Append("Move ").Append(job.Target.CustomerName).AppendLine(" from Azure DevOps");
        message.AppendLine();
        message.Append("From ").Append(job.Project.WebUrl).AppendLine(", main of:");
        foreach (var repository in job.Repositories)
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
        string? message, CancellationToken ct, AzureDevOpsLockResult? locked = null)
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
                RepositoryFullName = repository?.FullName,
                RepositoryUrl = repository?.HtmlUrl,
                RepositoryGitHubId = repository?.Id,
                ProjectId = solutionId,
                Succeeded = succeeded,
                Message = message,
                SourcesLocked = locked is { Locked.Count: > 0 } && locked.Locked.Count == SourcesToLock(job).Count,
                SourcesRenamed = locked is { Renamed.Count: > 0 },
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
