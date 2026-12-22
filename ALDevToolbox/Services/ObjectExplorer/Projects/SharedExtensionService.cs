using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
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
    /// The apps of every shared extension's newest successful build, for New Workspace and
    /// New Extension to offer as dependencies, ordered by solution and app name. A shared
    /// extension that has not built yet offers nothing.
    /// </summary>
    public Task<List<SharedExtensionApp>> ListAvailableAsync(CancellationToken ct = default) => ReadAvailableAsync(_db, ct);

    /// <summary>
    /// <see cref="ListAvailableAsync"/> on a given context, for generation, which resolves the
    /// apps a plan picked against the same list the form offered.
    /// </summary>
    public static async Task<List<SharedExtensionApp>> ReadAvailableAsync(AppDbContext db, CancellationToken ct)
    {
        var shared = await db.OeProjects.AsNoTracking()
            .Where(p => p.DeletedAt == null && p.Kind == ProjectKind.SharedExtension)
            .Select(p => new { p.Id, p.Name })
            .ToListAsync(ct);
        if (shared.Count == 0) return [];

        var ids = shared.Select(p => p.Id).ToList();
        var newest = await NewestBuildsAsync(db, ids, ct);
        var buildIds = newest.Values.ToList();
        var artifacts = await db.OeProjectBuildArtifacts.AsNoTracking()
            .Where(a => buildIds.Contains(a.ProjectBuildId))
            .OrderBy(a => a.Id)
            .Select(a => new { a.Id, a.ProjectBuildId, a.AppId, a.AppName, a.AppVersion })
            .ToListAsync(ct);

        var result = new List<SharedExtensionApp>();
        foreach (var project in shared)
        {
            if (!newest.TryGetValue(project.Id, out var buildId)) continue;
            foreach (var artifact in artifacts.Where(a => a.ProjectBuildId == buildId))
            {
                // The publisher is only in the package. One small read per app, and only
                // for the handful of shared extensions an organisation has.
                var content = await db.OeProjectBuildArtifacts.AsNoTracking()
                    .Where(a => a.Id == artifact.Id)
                    .Select(a => a.Content)
                    .FirstAsync(ct);
                var manifest = await AppPackageReader.TryReadManifestAsync(content, ct);
                var appId = manifest?.AppId.ToString() ?? artifact.AppId;
                if (string.IsNullOrWhiteSpace(appId)) continue;
                result.Add(new SharedExtensionApp(project.Id, project.Name, appId, artifact.AppName,
                    manifest?.Publisher ?? string.Empty, artifact.AppVersion));
            }
        }
        return result
            .OrderBy(a => a.SolutionName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.AppName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The solutions the caller can see whose newest successful build compiled against
    /// <paramref name="sharedProjectId"/>'s apps, with the version each took.
    /// </summary>
    public async Task<List<SharedExtensionUse>> ListUsedByAsync(int sharedProjectId, CancellationToken ct = default)
    {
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
    public async Task<List<SharedExtensionUse>> ListUsesAsync(int projectId, CancellationToken ct = default)
    {
        if (!(await NewestBuildsAsync(_db, [projectId], ct)).TryGetValue(projectId, out var buildId)) return [];
        var rows = await _db.OeProjectBuildDependencies.AsNoTracking()
            .Where(d => d.ProjectBuildId == buildId && d.SourceProjectId != null && d.SourceProjectId != projectId)
            .Select(d => new
            {
                SourceId = d.SourceProjectId!.Value,
                SourceName = d.SourceProject!.Name,
                SourceSlug = d.SourceProject.Slug,
                d.AppName,
                d.AppVersion,
            })
            .ToListAsync(ct);
        return rows
            .Select(r => new SharedExtensionUse(r.SourceId, r.SourceName, r.SourceSlug, r.AppName, r.AppVersion, buildId))
            .OrderBy(u => u.AppName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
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

/// <summary>One app a shared extension offers as a dependency: its newest successful build's version.</summary>
public sealed record SharedExtensionApp(int ProjectId, string SolutionName, string AppId, string AppName, string Publisher, string Version)
{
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
public sealed record SharedExtensionUse(int SolutionId, string SolutionName, string? Slug, string AppName, string AppVersion, int BuildId);
