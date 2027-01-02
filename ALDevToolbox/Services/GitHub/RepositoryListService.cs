using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.Templates;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>The last build that included a repository.</summary>
/// <param name="Status">One of <see cref="ProjectBuildStatus"/>.</param>
/// <param name="At">When it finished, or started if it has not finished.</param>
/// <param name="Href">The build's page.</param>
public sealed record RepositoryListBuild(int Id, string Status, DateTime At, string Href);

/// <summary>An update pull request already open for a repository.</summary>
public sealed record RepositoryListPullRequest(int Number, string HtmlUrl);

/// <summary>What the last workspace files check found in a repository.</summary>
/// <param name="Missing">Files the organisation expects that the repository does not have.</param>
/// <param name="Changed">Files the repository has with different content.</param>
/// <param name="PullRequest">The workspace files pull request open when it was checked, if any.</param>
/// <param name="TemplateKey">
/// The template its saved settings name; empty when they name none, null when the check
/// that read it did not record templates yet.
/// </param>
/// <param name="TemplateName">
/// That template's name, or the key when the organisation has no template by it (any more).
/// </param>
/// <param name="OpenPullRequestCount">How many pull requests are open on it, when known (#1944).</param>
/// <param name="BranchCount">How many branches it has, when known.</param>
public sealed record RepositoryListFiles(
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Changed,
    RepositoryListPullRequest? PullRequest,
    DateTime CheckedAt,
    string? TemplateKey = null,
    string? TemplateName = null,
    int? OpenPullRequestCount = null,
    int? BranchCount = null)
{
    /// <summary>How many files an update pull request would write.</summary>
    public int Count => Missing.Count + Changed.Count;
}

/// <summary>
/// The automatic pull requests or automatic builds of a row's solution are paused
/// (#1990): what stopped, and the stored reason, which is a sentence of its own.
/// </summary>
/// <param name="What">"Automatic pull requests", "Automatic builds" or "Automatic pull requests and builds".</param>
/// <param name="CanTakeOver">
/// False when the person looking cannot take it over: they do not manage the solution,
/// or the GitHub App is no longer installed for the organisation, which an administrator
/// fixes by connecting GitHub again.
/// </param>
/// <param name="Instead">What to do when it cannot be taken over and the reason does not already say.</param>
public sealed record RepositoryListPause(string What, string Reason, bool CanTakeOver = true, string? Instead = null)
{
    /// <summary>What someone who does not manage the solution is told beside its pause.</summary>
    public const string AskAManager = "Ask someone who manages this solution to take it over.";
}

/// <summary>One repository on the Repositories list (issue #1719).</summary>
/// <param name="Repository">
/// <c>owner/name</c> for a GitHub repository, else the display name it was added with.
/// </param>
/// <param name="CloneUrl">The address the repository was added with, for the Clone in VS Code link.</param>
/// <param name="FullName">The GitHub <c>owner/name</c>, or null for a repository elsewhere.</param>
/// <param name="Environment">What the customer runs: the solution's production environment, else its sandbox. Null when it has none.</param>
/// <param name="AppJsonApplication">
/// The oldest Business Central application its app.json files ask for, as
/// <c>major.minor</c>, from the last check. Null when it has not been checked.
/// </param>
/// <param name="Changes">What an update pull request would move. Empty when it is up to date.</param>
/// <param name="PullRequest">The update pull request already open for the version it would move to, if any.</param>
/// <param name="Files">What the last workspace files check found. Null when it has not been checked.</param>
/// <param name="Paused">What on its solution has stopped running on its own, and why. Null when nothing has.</param>
public sealed record RepositoryListRow(
    int RepositoryId,
    string Repository,
    string HtmlUrl,
    string CloneUrl,
    string? FullName,
    int SolutionId,
    string SolutionName,
    string? SolutionShortName,
    string SolutionHref,
    RepositoryListBuild? LastBuild,
    YardstickEnvironment? Environment,
    string? AppJsonApplication,
    DateTime? CheckedAt,
    IReadOnlyList<DependencyDriftChange> Changes,
    RepositoryListPullRequest? PullRequest,
    RepositoryListFiles? Files = null,
    IReadOnlyList<AppVersionOffer>? VersionOffers = null,
    bool SolutionOnPremises = false,
    RepositoryListPause? Paused = null)
{
    /// <summary>
    /// The extensions here that number themselves rather than after Business Central,
    /// and what they would become if the person opening the pull request chooses to
    /// switch them. Not part of <see cref="Changes"/>: nothing is behind until they ask.
    /// </summary>
    public IReadOnlyList<AppVersionOffer> Offers => VersionOffers ?? [];

    /// <summary>The customer's Business Central as <c>major.minor</c>, the way the Solutions list shows it.</summary>
    public string? BcVersion => Environment is null ? null : BcArtifactIndex.ToMajorMinor(Environment.Version);

    /// <summary>True when an update pull request would change something.</summary>
    public bool HasAppJsonUpdate => Changes.Count > 0;
}

/// <summary>One extension that could switch to Business Central's numbering in the update pull request.</summary>
/// <param name="Extension">What the person knows it by: its folder, or the repository's name for a root app.json.</param>
public sealed record AppVersionOffer(string Extension, string Current, string Proposed);

/// <summary>
/// The rows behind the Repositories list (issue #1719): every repository on a solution
/// the viewer may see, with its last build, what the customer runs, and what its
/// app.json asks for. Reads the database only - what GitHub said comes from the last
/// drift scan - so a slow GitHub cannot hold the page up.
///
/// <para>See <c>.design/github-integration-phase2.md</c>, "The Repositories list".</para>
/// </summary>
public sealed class RepositoryListService
{
    private readonly AppDbContext _db;
    private readonly ProjectAccess _projectAccess;
    private readonly DependencyDriftService _drift;
    private readonly CatalogService _catalog;
    private readonly IOrganizationContext _orgContext;

    public RepositoryListService(
        AppDbContext db,
        ProjectAccess projectAccess,
        DependencyDriftService drift,
        CatalogService catalog,
        IOrganizationContext orgContext)
    {
        _db = db;
        _projectAccess = projectAccess;
        _drift = drift;
        _catalog = catalog;
        _orgContext = orgContext;
    }

    /// <summary>
    /// Only the "Last build" of every repository <see cref="GetAsync"/> lists, by repository
    /// id: what the Repositories page reads again while a build is queued or running
    /// (#1939), without the GitHub checks and drift the full list reads.
    /// </summary>
    public async Task<Dictionary<int, RepositoryListBuild>> GetLastBuildsAsync(CancellationToken ct = default)
    {
        _ = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; the repository list was read outside an authenticated request.");

        var snapshot = await _projectAccess.GetSnapshotAsync(ct);
        var repositories = await _db.OeProjectRepositories.AsNoTracking()
            .Where(r => _db.OeProjects
                .Where(ProjectAccess.VisibleProjectPredicate(snapshot))
                .Any(p => p.Id == r.ProjectId && p.DeletedAt == null))
            .Select(r => new RepositoryBuildKey(r.Id, r.ProjectId, r.Project!.Slug))
            .ToListAsync(ct);
        return await LastBuildsAsync(repositories, ct);
    }

    private sealed record RepositoryBuildKey(int RepositoryId, int ProjectId, string? Slug);

    /// <summary>
    /// The newest build per repository. Pull request builds and preview checks are left
    /// out: the column answers "does what is on the branch build", not "did somebody's pull
    /// request". A finished build is found by the commits it recorded; a queued or running
    /// one has not cloned yet, so it is found by its solution instead, since every build of
    /// a solution's pipeline builds all of its repositories. The running test is the one the
    /// Build button uses, so a build row whose job was lost never reads as running.
    /// </summary>
    private async Task<Dictionary<int, RepositoryListBuild>> LastBuildsAsync(List<RepositoryBuildKey> repositories, CancellationToken ct)
    {
        if (repositories.Count == 0) return [];
        var repositoryIds = repositories.Select(r => r.RepositoryId).ToList();
        var projectIds = repositories.Select(r => r.ProjectId).Distinct().ToList();

        var recorded = (await _db.OeProjectBuildRepoCommits.AsNoTracking()
                .Where(c => c.ProjectRepositoryId != null && repositoryIds.Contains(c.ProjectRepositoryId.Value))
                .Where(c => c.ProjectBuild!.Trigger != ProjectBuildTrigger.PullRequest
                    && c.ProjectBuild.Trigger != ProjectBuildTrigger.PreviewCheck)
                .GroupBy(c => c.ProjectRepositoryId!.Value)
                .Select(g => g.OrderByDescending(c => c.ProjectBuild!.StartedAt).ThenByDescending(c => c.ProjectBuildId)
                    .Select(c => new
                    {
                        RepositoryId = g.Key,
                        c.ProjectBuildId,
                        c.ProjectBuild!.Status,
                        c.ProjectBuild.StartedAt,
                        c.ProjectBuild.FinishedAt,
                        c.ProjectBuild.PipelineId,
                    })
                    .First())
                .ToListAsync(ct))
            .ToDictionary(b => b.RepositoryId,
                b => new BuildRow(b.RepositoryId, b.ProjectBuildId, b.Status, b.StartedAt, b.FinishedAt, b.PipelineId));

        var running = (await _db.OeProjectBuilds.AsNoTracking()
                .Where(b => projectIds.Contains(b.ProjectId)
                    && b.Trigger != ProjectBuildTrigger.PullRequest && b.Trigger != ProjectBuildTrigger.PreviewCheck)
                .Where(ProjectBuildImporter.BlocksManualBuild)
                .Select(b => new { b.ProjectId, Row = new BuildRow(0, b.Id, b.Status, b.StartedAt, b.FinishedAt, b.PipelineId) })
                .ToListAsync(ct))
            .GroupBy(b => b.ProjectId)
            .ToDictionary(g => g.Key, g => g.Select(b => b.Row)
                .OrderByDescending(b => b.StartedAt).ThenByDescending(b => b.BuildId).First());

        var answers = new Dictionary<int, RepositoryListBuild>(repositories.Count);
        foreach (var r in repositories)
        {
            var b = recorded.GetValueOrDefault(r.RepositoryId);
            // A queued or running build newer than the last one this repository took part
            // in is the answer: it will build the repository's branch as it stands now.
            if (running.GetValueOrDefault(r.ProjectId) is { } live
                && (b is null || live.StartedAt > b.StartedAt || (live.StartedAt == b.StartedAt && live.BuildId >= b.BuildId)))
            {
                b = live;
            }
            if (b is null) continue;
            answers[r.RepositoryId] = new RepositoryListBuild(
                b.BuildId, b.Status, b.FinishedAt ?? b.StartedAt,
                b.PipelineId is { } pipelineId
                    ? $"/pipelines/{pipelineId}?build={b.BuildId}"
                    : SolutionLinks.Solution(r.Slug, r.ProjectId));
        }
        return answers;
    }

    /// <summary>
    /// What has stopped running on its own on each of <paramref name="projectIds"/>, by
    /// solution: its automatic pull requests, and the nightly check or builds on new
    /// commits of any of its pipelines. The reason shown is the pull requests' when both
    /// stopped; when one person left, they are the same sentence.
    /// </summary>
    private async Task<Dictionary<int, RepositoryListPause>> PausedAsync(
        List<int> projectIds, ProjectAccess.AccessSnapshot snapshot, CancellationToken ct)
    {
        var pullRequests = await _db.OeProjects.AsNoTracking()
            .Where(p => projectIds.Contains(p.Id)
                && (p.AutoUpdatePullRequests || p.AutoWorkspaceFilesPullRequests)
                && p.AutoUpdatePullRequestsBlocked != null && p.AutoUpdatePullRequestsBlocked != "")
            .Select(p => new { p.Id, Reason = p.AutoUpdatePullRequestsBlocked! })
            .ToDictionaryAsync(p => p.Id, p => p.Reason, ct);
        var builds = (await _db.OePipelines.AsNoTracking()
                .Where(p => projectIds.Contains(p.ProjectId) && p.DeletedAt == null && p.DisabledAt == null
                    && ((p.BuildOnPush && p.BuildOnPushBlocked != null && p.BuildOnPushBlocked != "")
                        || (p.PreviewCheck && p.PreviewCheckBlocked != null && p.PreviewCheckBlocked != "")))
                .OrderBy(p => p.Id)
                .Select(p => new { p.ProjectId, p.BuildOnPush, p.BuildOnPushBlocked, p.PreviewCheckBlocked })
                .ToListAsync(ct))
            .GroupBy(p => p.ProjectId)
            .ToDictionary(g => g.Key, g => g
                .Select(p => p.BuildOnPush && !string.IsNullOrEmpty(p.BuildOnPushBlocked) ? p.BuildOnPushBlocked! : p.PreviewCheckBlocked!)
                .First());

        var paused = new Dictionary<int, RepositoryListPause>();
        var pausedIds = pullRequests.Keys.Union(builds.Keys).ToList();
        if (pausedIds.Count == 0) return paused;
        // Only decides what is offered: the take over itself checks again.
        var manageable = (await _db.OeProjects.AsNoTracking()
                .Where(p => pausedIds.Contains(p.Id))
                .Where(ProjectAccess.ManageProjectPredicate(snapshot))
                .Select(p => p.Id)
                .ToListAsync(ct))
            .ToHashSet();
        foreach (var projectId in pausedIds)
        {
            var hasPullRequests = pullRequests.TryGetValue(projectId, out var pullRequestReason);
            var hasBuilds = builds.TryGetValue(projectId, out var buildReason);
            var reason = hasPullRequests ? pullRequestReason! : buildReason!;
            // An uninstalled App is the organisation's to fix, and its reason says how.
            var appGone = reason == GitHubAccessService.AppNotInstalledMessage;
            var manages = manageable.Contains(projectId);
            paused[projectId] = new RepositoryListPause(
                (hasPullRequests, hasBuilds) switch
                {
                    (true, true) => "Automatic pull requests and builds",
                    (true, false) => "Automatic pull requests",
                    _ => "Automatic builds",
                },
                reason,
                CanTakeOver: !appGone && manages,
                Instead: !appGone && !manages ? RepositoryListPause.AskAManager : null);
        }
        return paused;
    }

    private sealed record BuildRow(int RepositoryId, int BuildId, string Status, DateTime StartedAt, DateTime? FinishedAt, int? PipelineId);

    /// <summary>
    /// Every repository on a live solution the viewer may see, ordered by solution and
    /// then repository. A Private solution the viewer is not on contributes nothing:
    /// its repositories are a fact about its customer.
    /// </summary>
    public async Task<List<RepositoryListRow>> GetAsync(CancellationToken ct = default)
    {
        _ = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; the repository list was read outside an authenticated request.");

        var snapshot = await _projectAccess.GetSnapshotAsync(ct);
        var repositories = await _db.OeProjectRepositories.AsNoTracking()
            .Where(r => _db.OeProjects
                .Where(ProjectAccess.VisibleProjectPredicate(snapshot))
                .Any(p => p.Id == r.ProjectId && p.DeletedAt == null))
            .Select(r => new
            {
                r.Id,
                r.ProjectId,
                r.Provider,
                r.Url,
                r.DisplayName,
                ProjectName = r.Project!.Name,
                r.Project.ShortName,
                r.Project.Slug,
                r.Project.HostingType,
            })
            .ToListAsync(ct);
        if (repositories.Count == 0) return [];

        var projectIds = repositories.Select(r => r.ProjectId).Distinct().ToList();

        var lastBuilds = await LastBuildsAsync(
            repositories.Select(r => new RepositoryBuildKey(r.Id, r.ProjectId, r.Slug)).ToList(), ct);

        var environments = await _drift.YardstickEnvironmentsAsync(projectIds, ct);
        var paused = await PausedAsync(projectIds, snapshot, ct);

        var checks = (await _db.GitHubRepositoryChecks.AsNoTracking().ToListAsync(ct))
            .ToDictionary(c => c.Repository, StringComparer.OrdinalIgnoreCase);
        var findings = (await _db.GitHubRepositoryDrift.AsNoTracking()
                .OrderBy(d => d.Path).ThenBy(d => d.Field)
                .ToListAsync(ct))
            .GroupBy(d => d.Repository, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var pullRequests = (await _db.GitHubUpdatePullRequests.AsNoTracking()
                .Where(p => p.SupersededAt == null)
                .ToListAsync(ct))
            .GroupBy(p => (p.Repository, p.Version))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.OpenedAt).First());
        var fileChecks = (await _db.GitHubRepositoryFileChecks.AsNoTracking().ToListAsync(ct))
            .ToDictionary(c => c.Repository, StringComparer.OrdinalIgnoreCase);
        // Deleted ones too: a repository still naming one shows by its name, not its key.
        var templateNames = (await _db.RuntimeTemplates.AsNoTracking()
                .OrderBy(t => t.DeletedAt != null)
                .Select(t => new { t.Key, t.Name })
                .ToListAsync(ct))
            .GroupBy(t => t.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal);
        var dependencyNames = (await _catalog.GetAllAsync(ct))
            .GroupBy(w => AppJsonValueEditor.NormaliseId(w.DepId))
            .ToDictionary(g => g.Key, g => g.First().DepName);

        var rows = new List<RepositoryListRow>(repositories.Count);
        foreach (var r in repositories)
        {
            var fullName = r.Provider == RepositoryProvider.GitHub ? DependencyDriftService.ToFullName(r.Url) : null;
            var htmlUrl = fullName is not null
                ? $"https://github.com/{fullName}"
                : RepositoryDiscoveryService.CanonicalUrl(r.Url) is { Length: > 0 } canonical ? canonical : r.Url;

            var lastBuild = lastBuilds.GetValueOrDefault(r.Id);

            var check = fullName is not null && checks.TryGetValue(fullName, out var c) ? c : null;
            var found = fullName is not null && findings.TryGetValue(fullName, out var rowsFound) ? rowsFound : [];
            var changes = found
                .Where(d => d.Field != DependencyDriftService.AdoptVersionField)
                .Select(d => new DependencyDriftChange(
                    d.Field, DependencyDriftService.FieldLabel(d.Field, dependencyNames), d.Current, d.Proposed))
                .ToList();
            var offers = found
                .Where(d => d.Field == DependencyDriftService.AdoptVersionField)
                .Select(d => new AppVersionOffer(ExtensionName(d.Path, fullName!), d.Current, d.Proposed))
                .ToList();

            RepositoryListPullRequest? pullRequest = null;
            if (changes.Count > 0 && fullName is not null)
            {
                var proposed = changes
                    .Where(x => x.Field == DependencyDriftService.ApplicationField)
                    .Select(x => BcArtifactIndex.ToMajorMinor(x.Proposed))
                    .FirstOrDefault();
                if (proposed is not null
                    && pullRequests.TryGetValue((fullName.ToLowerInvariant(), proposed), out var open))
                {
                    pullRequest = new RepositoryListPullRequest(open.PullRequestNumber, open.HtmlUrl);
                }
            }

            rows.Add(new RepositoryListRow(
                r.Id,
                fullName ?? (string.IsNullOrWhiteSpace(r.DisplayName) ? htmlUrl : r.DisplayName),
                htmlUrl,
                r.Url,
                fullName,
                r.ProjectId,
                r.ProjectName,
                string.IsNullOrWhiteSpace(r.ShortName) ? null : r.ShortName,
                SolutionLinks.Solution(r.Slug, r.ProjectId),
                lastBuild,
                environments.TryGetValue(r.ProjectId, out var environment) ? environment : null,
                check?.Application,
                check?.CheckedAt,
                changes,
                pullRequest,
                fullName is not null && fileChecks.TryGetValue(fullName, out var files)
                    ? new RepositoryListFiles(
                        files.MissingPaths,
                        files.ChangedPaths,
                        files.PullRequestNumber is { } number && files.PullRequestUrl is { } url
                            ? new RepositoryListPullRequest(number, url)
                            : null,
                        files.CheckedAt,
                        files.TemplateKey,
                        files.TemplateKey is { Length: > 0 } templateKey
                            ? templateNames.GetValueOrDefault(templateKey, templateKey)
                            : null,
                        files.OpenPullRequestCount,
                        files.BranchCount)
                    : null,
                offers,
                OeProject.IsOnPremisesHosting(r.HostingType),
                paused.GetValueOrDefault(r.ProjectId)));
        }

        return rows
            .OrderBy(r => r.SolutionName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.Repository, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// True when the files the workspace files column compares were edited after at
    /// least one repository was last checked: an always-included file, a template (which
    /// files it opts into), or a repository standard. The column is only read on "Check
    /// all again", so without this a new file would never show up as something to roll
    /// out. A removed file does not count, as an update pull request never deletes one.
    /// </summary>
    public async Task<bool> WorkspaceFilesChangedSinceCheckAsync(CancellationToken ct = default)
    {
        _ = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; the repository list was read outside an authenticated request.");

        var oldestCheck = await _db.GitHubRepositoryFileChecks.AsNoTracking()
            .MinAsync(c => (DateTime?)c.CheckedAt, ct);
        if (oldestCheck is not { } checkedAt) return false;

        return await _db.OrganizationFiles.AsNoTracking().AnyAsync(f => f.UpdatedAt > checkedAt, ct)
            || await _db.RuntimeTemplates.AsNoTracking().AnyAsync(t => t.DeletedAt == null && t.UpdatedAt > checkedAt, ct)
            || await _db.GitHubRepositoryStandardFiles.AsNoTracking().AnyAsync(f => f.UpdatedAt > checkedAt, ct);
    }

    /// <summary>
    /// An extension as the person knows it: the folder its <c>app.json</c> sits in, or the
    /// repository's own name when the manifest is at the root.
    /// </summary>
    internal static string ExtensionName(string path, string fullName)
    {
        var folder = Path.GetDirectoryName(path.Replace('\\', '/'))?.Replace('\\', '/');
        if (!string.IsNullOrEmpty(folder)) return folder.Split('/')[^1];
        var slash = fullName.LastIndexOf('/');
        return slash >= 0 ? fullName[(slash + 1)..] : fullName;
    }
}
