using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Import;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// Who uses which shared extension (#1872): the apps each shared extension's newest build
/// offers as a dependency, the solutions whose newest build compiled against one, and the
/// shared extensions a solution's newest build used. Read from the build links a build
/// records (#1869), so it shows what the builds really took rather than what an app.json
/// asks for. See <c>.design/shared-extensions.md</c>.
/// </summary>
public sealed class SharedExtensionService
{
    private readonly AppDbContext _db;
    private readonly ProjectAccess _access;

    public SharedExtensionService(AppDbContext db, ProjectAccess access)
    {
        _db = db;
        _access = access;
    }

    /// <summary>
    /// The apps of every shared extension's newest successful build, for New Workspace to copy
    /// in and New Extension to offer as dependencies, ordered by solution and app name. A
    /// shared extension that has not built yet offers nothing.
    /// </summary>
    public Task<List<SharedExtensionApp>> ListAvailableAsync(CancellationToken ct = default) => ReadAvailableAsync(_db, ct);

    /// <summary>
    /// <see cref="ListAvailableAsync"/> on a given context, for generation, which resolves the
    /// apps a plan picked against the same list the form offered.
    /// </summary>
    public static async Task<List<SharedExtensionApp>> ReadAvailableAsync(AppDbContext db, CancellationToken ct)
    {
        // Private is refused for a shared extension, and the resolver never takes another
        // solution's Private build, so one is never offered either way.
        var shared = await db.OeProjects.AsNoTracking()
            .Where(p => p.DeletedAt == null && p.Kind == ProjectKind.SharedExtension && p.Visibility != ProjectVisibility.Private)
            .Select(p => new { p.Id, p.Name })
            .ToListAsync(ct);
        if (shared.Count == 0) return [];

        var newest = await NewestBuildsAsync(db, shared.Select(p => p.Id).ToList(), ct);
        var buildIds = newest.Values.ToList();
        var artifacts = await db.OeProjectBuildArtifacts.AsNoTracking()
            .Where(a => buildIds.Contains(a.ProjectBuildId))
            .OrderByDescending(a => a.ProjectBuild!.StartedAt).ThenByDescending(a => a.ProjectBuildId).ThenBy(a => a.Id)
            .Select(a => new
            {
                a.Id, a.ProjectBuildId, a.AppId, a.AppName, a.AppVersion, a.ProjectBuild!.ReleaseId,
                SourceFolder = db.OeProjectBuildArtifactSources.Where(s => s.ArtifactId == a.Id).Select(s => s.Folder).FirstOrDefault(),
            })
            .ToListAsync(ct);
        // The publisher, from the build's Object Explorer index where it has one, so the
        // package itself is read only for a build that was never indexed.
        var releaseIds = artifacts.Where(a => a.ReleaseId != null).Select(a => a.ReleaseId!.Value).Distinct().ToList();
        var indexed = await db.OeModules.AsNoTracking()
            .Where(m => releaseIds.Contains(m.ReleaseId))
            .Select(m => new { m.ReleaseId, m.AppId, m.Publisher })
            .ToListAsync(ct);

        var names = shared.ToDictionary(p => p.Id, p => p.Name);
        var byBuild = newest.ToDictionary(kv => kv.Value, kv => kv.Key);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SharedExtensionApp>();
        // Newest build first, so an app two shared extensions both build is offered once,
        // from the newer one.
        foreach (var artifact in artifacts)
        {
            AppManifest? manifest = null;
            if (!Guid.TryParse(artifact.AppId, out var appGuid))
            {
                manifest = await ReadManifestAsync(db, artifact.Id, ct);
                if (manifest is null) continue;
                appGuid = manifest.AppId;
            }
            var publisher = indexed.FirstOrDefault(m => m.ReleaseId == artifact.ReleaseId && m.AppId == appGuid)?.Publisher;
            if (string.IsNullOrWhiteSpace(publisher)) publisher = (manifest ??= await ReadManifestAsync(db, artifact.Id, ct))?.Publisher;
            // An app.json dependency needs a publisher; an app that gives none can't be offered.
            if (string.IsNullOrWhiteSpace(publisher) || !seen.Add(appGuid.ToString())) continue;
            var projectId = byBuild[artifact.ProjectBuildId];
            result.Add(new SharedExtensionApp(projectId, names[projectId], appGuid.ToString(), artifact.AppName, publisher, artifact.AppVersion,
                artifact.Id, artifact.SourceFolder is null ? null : SharedExtensionSource.FolderName(artifact.SourceFolder, artifact.AppName)));
        }
        return result
            .OrderBy(a => a.SolutionName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.AppName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The source <paramref name="artifactId"/>'s build kept for New Workspace to copy (#1921),
    /// or null when that build kept none. Read through the organisation's query filter.
    /// </summary>
    public static Task<OeProjectBuildArtifactSource?> ReadSourceAsync(AppDbContext db, int artifactId, CancellationToken ct) =>
        db.OeProjectBuildArtifactSources.AsNoTracking().FirstOrDefaultAsync(s => s.ArtifactId == artifactId, ct);

    private static async Task<AppManifest?> ReadManifestAsync(AppDbContext db, int artifactId, CancellationToken ct)
    {
        var content = await db.OeProjectBuildArtifacts.AsNoTracking()
            .Where(a => a.Id == artifactId)
            .Select(a => a.Content)
            .FirstAsync(ct);
        return await AppPackageReader.TryReadManifestAsync(content, ct);
    }

    /// <summary>
    /// The solutions the caller can see whose newest successful build compiled against
    /// <paramref name="sharedProjectId"/>'s apps, with the version each took.
    /// </summary>
    /// <exception cref="ProjectAccessDeniedException">The caller may not see that solution, or it does not exist.</exception>
    public async Task<List<SharedExtensionUse>> ListUsedByAsync(int sharedProjectId, CancellationToken ct = default)
    {
        await EnsureVisibleAsync(sharedProjectId, ct);
        var snapshot = await _access.GetSnapshotAsync(ct);
        var visible = await _db.OeProjects.AsNoTracking()
            .Where(p => p.DeletedAt == null && p.Id != sharedProjectId)
            .Where(ProjectAccess.VisibleProjectPredicate(snapshot))
            .Select(p => new { p.Id, p.Name, p.Slug })
            .ToListAsync(ct);
        var newest = await NewestBuildsAsync(_db, visible.Select(p => p.Id).ToList(), ct);
        var buildIds = newest.Values.ToList();
        var links = await _db.OeProjectBuildDependencies.AsNoTracking()
            .Where(d => buildIds.Contains(d.ProjectBuildId) && d.SourceProjectId == sharedProjectId)
            .Select(d => new { d.ProjectBuildId, d.AppName, d.AppVersion })
            .ToListAsync(ct);

        var byBuild = newest.ToDictionary(kv => kv.Value, kv => kv.Key);
        var names = visible.ToDictionary(p => p.Id);
        return links
            .Select(l => (Project: names[byBuild[l.ProjectBuildId]], Link: l))
            .Select(x => new SharedExtensionUse(x.Project.Id, x.Project.Name, x.Project.Slug, x.Link.AppName, x.Link.AppVersion, x.Link.ProjectBuildId))
            .OrderBy(u => u.SolutionName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(u => u.AppName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The apps from other solutions that <paramref name="projectId"/>'s newest successful
    /// build compiled against, with the solution each came from. Empty when it has not
    /// built, or used nothing from another solution.
    /// </summary>
    /// <exception cref="ProjectAccessDeniedException">The caller may not see the solution, or it does not exist.</exception>
    public async Task<List<SharedExtensionUse>> ListUsesAsync(int projectId, CancellationToken ct = default)
    {
        await EnsureVisibleAsync(projectId, ct);
        if (!(await NewestBuildsAsync(_db, [projectId], ct)).TryGetValue(projectId, out var buildId)) return [];
        var rows = await _db.OeProjectBuildDependencies.AsNoTracking()
            // Shared extensions only: a build can also take an app from another customer's
            // solution, which is not what this list is about. A Private or deleted one is
            // left out rather than named.
            .Where(d => d.ProjectBuildId == buildId && d.SourceProjectId != null && d.SourceProjectId != projectId
                && d.SourceProject!.Kind == ProjectKind.SharedExtension
                && d.SourceProject.DeletedAt == null
                && d.SourceProject.Visibility != ProjectVisibility.Private)
            .Select(d => new
            {
                SourceId = d.SourceProjectId!.Value,
                SourceName = d.SourceProject!.Name,
                SourceSlug = d.SourceProject.Slug,
                d.AppName,
                d.AppVersion,
                d.SourceBuildId,
                d.SourceArtifactId,
            })
            .ToListAsync(ct);
        return rows
            .Select(r => new SharedExtensionUse(r.SourceId, r.SourceName, r.SourceSlug, r.AppName, r.AppVersion, buildId)
            {
                SourceBuildId = r.SourceBuildId,
                SourceArtifactId = r.SourceArtifactId,
            })
            .OrderBy(u => u.AppName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The shared extension packages <paramref name="projectId"/>'s newest build compiled
    /// against, for "Download symbols" (#1873): what a developer unpacks into
    /// <c>.alpackages</c> so the customer's code compiles locally. Gated like the solution
    /// itself; a package whose build has since been deleted is left out.
    /// </summary>
    /// <exception cref="ProjectAccessDeniedException">The caller may not see the solution, or it does not exist.</exception>
    public async Task<List<SharedExtensionUse>> ListSymbolPackagesAsync(int projectId, CancellationToken ct = default)
    {
        return (await ListUsesAsync(projectId, ct)).Where(u => u.SourceArtifactId is not null).ToList();
    }

    /// <summary>
    /// One package from <see cref="ListSymbolPackagesAsync"/>: its file name and bytes, or
    /// null when it is not one of them (so a guessed id reads nothing).
    /// </summary>
    /// <remarks>
    /// Pass <paramref name="packages"/> from an earlier <see cref="ListSymbolPackagesAsync"/>
    /// of the same request to check against it rather than read the list again.
    /// </remarks>
    public async Task<(string FileName, byte[] Content)?> GetSymbolPackageAsync(int projectId, int artifactId, CancellationToken ct = default,
        IReadOnlyList<SharedExtensionUse>? packages = null)
    {
        packages ??= await ListSymbolPackagesAsync(projectId, ct);
        if (packages.All(p => p.SourceArtifactId != artifactId)) return null;
        var file = await _db.OeProjectBuildArtifacts.AsNoTracking()
            .Where(a => a.Id == artifactId)
            .Select(a => new { a.FileName, a.Content })
            .FirstOrDefaultAsync(ct);
        return file is null ? null : (file.FileName, file.Content);
    }

    /// <summary>
    /// Refuses a solution the caller may not see, and one that does not exist or has been
    /// deleted, the same way, so the MCP tools' "not found" cannot tell a Private solution's
    /// id apart from an unused one (#1894). <see cref="ProjectAccess.CanViewAsync"/> alone
    /// lets a missing id through.
    /// </summary>
    private async Task EnsureVisibleAsync(int projectId, CancellationToken ct)
    {
        await _access.EnsureCanViewAsync(projectId, ct);
        if (!await _db.OeProjects.AsNoTracking().AnyAsync(p => p.Id == projectId && p.DeletedAt == null, ct))
        {
            throw new ProjectAccessDeniedException("This solution was not found.");
        }
    }

    /// <summary>
    /// Each solution's newest successful pipeline build for the current Business Central,
    /// the build a customer's deployment and the resolver would take.
    /// </summary>
    private static async Task<Dictionary<int, int>> NewestBuildsAsync(AppDbContext db, List<int> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return new();
        return (await db.OeProjectBuilds.AsNoTracking()
                .Where(b => projectIds.Contains(b.ProjectId) && b.PipelineId != null
                    && b.Status == ProjectBuildStatus.Ready && b.BcTarget == ProjectBuildTarget.Current
                    && b.Trigger != ProjectBuildTrigger.PullRequest)
                .GroupBy(b => b.ProjectId)
                .Select(g => new { ProjectId = g.Key, Id = g.OrderByDescending(b => b.StartedAt).ThenByDescending(b => b.Id).Select(b => b.Id).First() })
                .ToListAsync(ct))
            .ToDictionary(r => r.ProjectId, r => r.Id);
    }
}

/// <summary>
/// One app a shared extension offers: its newest successful build's version. New Workspace
/// copies it in when <see cref="CanCopy"/>, which is false for a build made before builds
/// kept the source (#1921); New Extension adds it as a dependency.
/// </summary>
/// <param name="ArtifactId">The newest build's <c>.app</c> row, which the copy is taken from.</param>
/// <param name="CopyFolder">The folder a copy lands in, or null when that build kept no source to copy.</param>
public sealed record SharedExtensionApp(int ProjectId, string SolutionName, string AppId, string AppName, string Publisher, string Version,
    int ArtifactId, string? CopyFolder)
{
    /// <summary>Whether New Workspace can copy this app in.</summary>
    public bool CanCopy => CopyFolder is not null;

    /// <summary>The dependency pickers' group for shared extensions.</summary>
    public const string Category = "Shared extensions";

    /// <summary>
    /// The pickers' catalogue rows with the shared extensions added as their own group, never
    /// copied into the workspace: picking one writes an app.json dependency. An app the
    /// catalogue already lists keeps its catalogue row.
    /// </summary>
    public static List<Domain.Entities.WellKnownDependency> WithCatalogue(
        IReadOnlyList<Domain.Entities.WellKnownDependency> catalogue, IReadOnlyList<SharedExtensionApp> shared)
    {
        var known = catalogue.Select(c => c.DepId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. catalogue,
            .. shared.Where(a => known.Add(a.AppId)).Select((a, i) => new Domain.Entities.WellKnownDependency
            {
                DepId = a.AppId, DepName = a.AppName, DepPublisher = a.Publisher, DepVersionDefault = a.Version,
                Category = Category, Ordering = i,
            }),
        ];
    }
}

/// <summary>
/// One app a solution's newest build took from another solution. On a shared extension's
/// "Used by" list the solution is the customer; on a customer's list it is the shared extension.
/// </summary>
public sealed record SharedExtensionUse(int SolutionId, string SolutionName, string? Slug, string AppName, string AppVersion, int BuildId)
{
    /// <summary>On a customer's list: the shared extension's build the package came from.</summary>
    public int? SourceBuildId { get; init; }

    /// <summary>On a customer's list: the package itself; null once its build has been deleted.</summary>
    public int? SourceArtifactId { get; init; }
}
