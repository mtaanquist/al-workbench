using System.Data;
using System.Diagnostics;
using System.Text.RegularExpressions;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Generation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ALDevToolbox.Services.Organizations;
using ALDevToolbox.Services.Templates;

namespace ALDevToolbox.Services.Generation;

/// <summary>
/// Builds an in-memory ZIP archive for a workspace or standalone extension
/// under the unified-extensions model (Issue #54). The caller streams the
/// resulting bytes to the HTTP response — algorithm in
/// <c>.design/generation-engine.md</c> and the per-extension contract in
/// <c>.design/unified-extensions.md</c>.
/// </summary>
/// <remarks>
/// Orchestrator only since #86: validation + DB loads + extension list build
/// happen here, and the actual ZIP writes are delegated to
/// <see cref="WorkspaceZipBuilder"/>. Mustache substitution is delegated to
/// <see cref="MustacheRenderer"/>.
/// </remarks>
public class GenerationService
{
    // Spaces are allowed: the display name (app.json "name") keeps them, while the
    // folder name is derived from it by CustomerNaming. See issue #520.
    private static readonly Regex ExtensionNameRegex = new(@"^[A-Za-z][A-Za-z0-9 ]*$", RegexOptions.Compiled);

    private readonly AppDbContext _db;
    private readonly OrganizationConfigService _orgConfig;
    private readonly FolderTreeHydrator _folderTree;
    private readonly IOrganizationContext _orgContext;
    private readonly MustacheRenderer _mustache;
    private readonly WorkspaceZipBuilder _zipBuilder;
    private readonly ILogger<GenerationService> _logger;

    public GenerationService(
        AppDbContext db,
        OrganizationConfigService orgConfig,
        FolderTreeHydrator folderTree,
        IOrganizationContext orgContext,
        MustacheRenderer mustache,
        WorkspaceZipBuilder zipBuilder,
        ILogger<GenerationService> logger)
    {
        _db = db;
        _orgConfig = orgConfig;
        _folderTree = folderTree;
        _orgContext = orgContext;
        _mustache = mustache;
        _zipBuilder = zipBuilder;
        _logger = logger;
    }

    /// <summary>
    /// A read-only snapshot for one generation. The template or module, its
    /// folders and its files are separate reads, and an Editor's save or a
    /// repository refresh in between would otherwise leave extension folders
    /// empty in a download that reports success (#1600). Null when the caller
    /// already runs in a transaction, whose isolation then applies.
    /// </summary>
    private async Task<IDbContextTransaction?> BeginSnapshotAsync(CancellationToken ct) =>
        _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            : null;

    private Task<OrganizationConfig> GetOrgConfigAsync(CancellationToken ct) =>
        _orgConfig.GetForAsync(
            _orgContext.CurrentOrganizationId
                ?? throw new InvalidOperationException("Generation invoked without an organisation in scope."),
            ct);

    private static string ResolvePrefix(OrganizationConfig orgConfig, ProjectPlan plan) =>
        ExtensionPrefixPolicy.Resolve(
            orgConfig.Settings, plan.ExtensionPrefix, plan.ShortName, plan.WorkspaceName);

    /// <summary>
    /// The prefix <paramref name="plan"/> will actually be generated with, per
    /// the organisation's <see cref="ExtensionPrefixMode"/>. Public so the MCP
    /// tool can report it back to the agent that asked - the generator resolves
    /// it again internally, off the same cached settings row.
    /// </summary>
    public async Task<string> ResolveExtensionPrefixAsync(ProjectPlan plan, CancellationToken ct = default) =>
        ResolvePrefix(await GetOrgConfigAsync(ct), plan);

    /// <summary>
    /// The organisation's folder naming style - how a customer's name becomes
    /// the workspace folder and the <c>.code-workspace</c> file name. Exposed
    /// for the callers that show or rewrite those names without generating
    /// anything themselves.
    /// </summary>
    public async Task<NamingStyle> GetFolderStyleAsync(CancellationToken ct = default) =>
        (await GetOrgConfigAsync(ct)).Settings.NamingFolderStyle;

    // ===== Workspace flow =====

    /// <summary>
    /// Generates a workspace ZIP for the given plan. The walk concatenates the
    /// template's required extensions, any optional extensions the user
    /// ticked, and one cloned extension per selected catalogue module — all
    /// in their display order.
    /// </summary>
    public async Task<GeneratedArchive> GenerateWorkspaceAsync(ProjectPlan plan, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        await using var snapshot = await BeginSnapshotAsync(ct);
        var (resolvedPlan, template, extensions, orgConfig) = await PrepareWorkspaceAsync(plan, pathsOnly: false, ct);

        var (stream, fileCount) = await _zipBuilder.BuildWorkspaceAsync(resolvedPlan, template, extensions, orgConfig, ct);
        var folderName = CustomerNaming.Apply(resolvedPlan.WorkspaceName, orgConfig.Settings.NamingFolderStyle);
        stopwatch.Stop();

        _logger.LogInformation(
            "Generated workspace '{Workspace}' from template '{Template}' with [{Extensions}]: {Files} files, {Bytes} bytes, {Ms} ms.",
            plan.WorkspaceName,
            plan.TemplateKey,
            string.Join(",", extensions.Select(e => e.Path)),
            fileCount,
            stream.Length,
            stopwatch.ElapsedMilliseconds);

        return new GeneratedArchive(stream, $"{folderName}.zip");
    }

    // ===== Standalone extension flow =====

    /// <summary>
    /// Generates a single-extension ZIP for the New Extension flow. The
    /// emitted layout reuses the workspace template's first extension as the
    /// scaffold (typically Core); dependencies come from the form rather than
    /// the template's declarations.
    /// </summary>
    /// <param name="plan">The extension to build.</param>
    /// <param name="sibling">
    /// The workspace this extension is being added to, when there is one. Its
    /// presence switches on the regenerated <c>.code-workspace</c> file and
    /// switches off the workspace-root files (that workspace already has them).
    /// </param>
    /// <param name="includeWorkspaceRootFiles">
    /// Whether the workspace-root files the template opts into (a .gitignore, a
    /// README stub, the shared ruleset) ride along. True for a download, whose
    /// extension folder <em>is</em> the root of what the user unzips. False when
    /// the extension is being added into somewhere that already has a root of
    /// its own - see <see cref="GitHub.GitHubExtensionDeliveryService"/>.
    /// Ignored in sibling mode, which never carries them.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<GeneratedArchive> GenerateExtensionAsync(
        StandaloneExtensionPlan plan,
        SiblingWorkspaceContext? sibling = null,
        bool includeWorkspaceRootFiles = true,
        CancellationToken ct = default)
    {
        plan = await ApplyOrganizationPublisherAsync(plan, ct);
        ValidateExtensionPlan(plan);
        plan = await ResolveLatestVersionAsync(plan, ct);

        var stopwatch = Stopwatch.StartNew();
        await using var snapshot = await BeginSnapshotAsync(ct);
        var template = await LoadTemplateAsync(plan.TemplateKey, ct);

        // OrgConfig is needed both for the sibling-rewrite path (which
        // needs the org's workspace JSON template) and for the per-extension
        // org files the standalone extension might opt into via
        // RuntimeTemplateIncludedFile. Always load it now.
        var orgConfig = await GetOrgConfigAsync(ct);

        if (sibling is not null)
        {
            sibling = ResolveSibling(sibling, orgConfig);
            ValidateAgainstSibling(plan, sibling);
            plan = ApplySibling(plan, sibling);
        }

        // Use the first (required) template extension as the scaffold for a
        // standalone build. Falls back to no template folders when the
        // template doesn't declare any extensions — the static fallback
        // folders below carry the structure.
        var scaffold = template.WorkspaceExtensions
            .OrderBy(e => e.Ordering)
            .FirstOrDefault(e => e.Required);
        var folderRoots = scaffold is null
            ? new List<FolderNode>()
            : BuildFolderTree(scaffold.Folders);

        var (stream, fileCount, folderName) = await _zipBuilder.BuildStandaloneAsync(
            plan, template, folderRoots, sibling, orgConfig, includeWorkspaceRootFiles, ct);
        stopwatch.Stop();

        _logger.LogInformation(
            "Generated {Mode} extension '{Extension}' from template '{Template}' with {Deps} deps: {Files} files, {Bytes} bytes, {Ms} ms.",
            sibling is null ? "standalone" : "sibling",
            plan.ExtensionName,
            plan.TemplateKey,
            plan.Dependencies.Count,
            fileCount,
            stream.Length,
            stopwatch.ElapsedMilliseconds);

        return new GeneratedArchive(stream, $"{folderName}.zip");
    }

    /// <summary>
    /// Everything <see cref="GenerateWorkspaceAsync"/> does before it starts
    /// writing bytes: validate the plan's shape, load the template and the
    /// selected modules, resolve the publisher, build the extension list, and
    /// check no two id ranges overlap.
    /// </summary>
    /// <remarks>
    /// Shared with <see cref="ValidateWorkspaceAsync"/> on purpose. The New
    /// Workspace page validates inline before letting its native POST through,
    /// and if the two paths ran different rules the page would wave through a
    /// plan the endpoint then rejects — landing the user on the error page this
    /// was built to avoid. One code path is the only way to keep that honest.
    /// </remarks>
    /// <param name="plan">The plan to check and resolve.</param>
    /// <param name="pathsOnly">
    /// True when nothing will be written: the folder trees are loaded without
    /// their file bodies, which no rule reads. Never true on the generate path.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<(ProjectPlan Plan, RuntimeTemplate Template, List<EmittableExtension> Extensions, OrganizationConfig OrgConfig)>
        PrepareWorkspaceAsync(ProjectPlan plan, bool pathsOnly, CancellationToken ct)
    {
        ValidateWorkspacePlan(plan);
        var (application, runtime) = await ResolveLatestVersionAsync(plan.ApplicationVersion, plan.RuntimeVersion, ct);
        plan = plan with { ApplicationVersion = application, RuntimeVersion = runtime };

        var template = await LoadTemplateAsync(plan.TemplateKey, ct, pathsOnly);
        ValidateCoreRangeAgainstTemplate(plan, template);
        ValidateSelectedExtensionPaths(plan, template);
        var modules = await LoadSelectedModulesAsync(plan.SelectedModuleKeys, ct, pathsOnly);
        var orgConfig = await GetOrgConfigAsync(ct);

        // The prefix is the organisation's policy, not the caller's, so it is
        // decided here rather than trusted from the form or the MCP input -
        // under Hidden and Fixed whatever arrived is ignored. See
        // .design/customer-naming.md.
        var typedPrefix = plan.ExtensionPrefix?.Trim();
        // What the prefix would be with nothing typed: the page posts it when the
        // field is left alone, and it can be as long as the customer's name.
        var untypedPrefix = ExtensionPrefixPolicy.Resolve(orgConfig.Settings, null, plan.ShortName, plan.WorkspaceName);
        plan = plan with { ExtensionPrefix = ResolvePrefix(orgConfig, plan) };
        // A prefix the user typed is checked on its own, so a long one is named
        // under its own field rather than blamed on the short name (#1615).
        if (orgConfig.Settings.ExtensionPrefixMode == ExtensionPrefixMode.PerWorkspace
            && !string.IsNullOrEmpty(typedPrefix) && typedPrefix != untypedPrefix
            && (typedPrefix.Length > CustomerNaming.MaxShortNameLength || typedPrefix.Any(char.IsControl)))
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                [nameof(plan.ExtensionPrefix)] = "At most 50 characters.",
            });
        }

        // {{publisher}} resolves to the org's configuration default, falling
        // back to the template default for a fresh org. Resolved once here and
        // threaded into every extension so the per-extension app.json and the
        // workspace-root files agree. See GenerationNaming.ResolvePublisher.
        var publisher = GenerationNaming.ResolvePublisher(
            orgConfig.Settings.DefaultPublisher, template.Defaults.Publisher);

        var extensions = BuildExtensionList(template, plan, modules, publisher, orgConfig.Settings.NamingFolderStyle);
        extensions = await AddSharedExtensionsAsync(extensions, plan.SharedExtensionAppIds, ct);
        ValidateExtensionFolders(extensions);
        ValidateExtensionReferences(extensions);
        ValidateIdRanges(extensions);
        ValidateExtensionNames(extensions);

        return (plan, template, extensions, orgConfig);
    }

    /// <summary>
    /// Adds the shared extensions a workspace plan picked (#1872) to the workspace's base
    /// extension - the first one the template declares - as app.json dependencies at the
    /// version their newest build offers. Each id is looked up again rather than trusted
    /// from the form, so a shared extension that has gone since the page loaded is named
    /// rather than written with a stale version. See <c>.design/shared-extensions.md</c>.
    /// </summary>
    private async Task<List<EmittableExtension>> AddSharedExtensionsAsync(
        List<EmittableExtension> extensions, IReadOnlyList<string>? appIds, CancellationToken ct)
    {
        if (appIds is not { Count: > 0 }) return extensions;
        var offered = await Services.ObjectExplorer.Projects.SharedExtensionService.ReadAvailableAsync(_db, ct);
        var picked = new List<EmittableDependency>();
        foreach (var id in appIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var app = offered.FirstOrDefault(a => string.Equals(a.AppId, id, StringComparison.OrdinalIgnoreCase))
                ?? throw new PlanValidationException(new Dictionary<string, string>
                {
                    [nameof(ProjectPlan.SharedExtensionAppIds)] =
                        "One of the shared extensions you picked has no successful build any more. Reload the page and pick again.",
                });
            picked.Add(new EmittableDependency(null, null, app.AppId, app.AppName, app.Publisher, app.Version));
        }
        var baseIndex = extensions.FindIndex(e => !e.IsModuleClone);
        if (baseIndex < 0)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                [nameof(ProjectPlan.SharedExtensionAppIds)] = "This template generates no extension of its own to add the shared extensions to.",
            });
        }
        var target = extensions[baseIndex];
        var existing = target.Dependencies.Select(d => d.LitId).Where(i => i is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copy = extensions.ToList();
        copy[baseIndex] = target with { Dependencies = [.. target.Dependencies, .. picked.Where(p => !existing.Contains(p.LitId!))] };
        return copy;
    }

    /// <summary>
    /// Runs every rule <see cref="GenerateWorkspaceAsync"/> would and returns
    /// the field-keyed errors rather than throwing. Empty means the plan is
    /// good. Lets the New Workspace page show a problem next to the field that
    /// caused it instead of posting the form away to an error page (#546).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ValidateWorkspaceAsync(
        ProjectPlan plan, CancellationToken ct = default)
    {
        try
        {
            await PrepareWorkspaceAsync(plan, pathsOnly: true, ct);
            return NoErrors;
        }
        catch (PlanValidationException ex)
        {
            return ex.Errors;
        }
    }

    /// <summary>
    /// The <see cref="GenerateExtensionAsync"/> counterpart of
    /// <see cref="ValidateWorkspaceAsync"/>. The standalone flow has no
    /// cross-extension id check, so its rules are the plan's own shape plus
    /// "the template still exists".
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ValidateExtensionAsync(
        StandaloneExtensionPlan plan, SiblingWorkspaceContext? sibling = null, CancellationToken ct = default)
    {
        try
        {
            plan = await ApplyOrganizationPublisherAsync(plan, ct);
            ValidateExtensionPlan(plan);
            await ResolveLatestVersionAsync(plan, ct);
            // Only whether the template is still there matters here, so ask
            // that rather than loading its folder tree and every file body.
            if (!await _db.RuntimeTemplates.AsNoTracking()
                    .AnyAsync(t => t.DeletedAt == null && t.Key == plan.TemplateKey, ct))
            {
                throw TemplateNotFound(plan.TemplateKey);
            }
            if (sibling is not null)
            {
                ValidateAgainstSibling(plan, ResolveSibling(sibling, await GetOrgConfigAsync(ct)));
            }
            return NoErrors;
        }
        catch (PlanValidationException ex)
        {
            return ex.Errors;
        }
    }

    /// <summary>
    /// <paramref name="plan"/> with the organisation's publisher, when it has one.
    /// There is one publisher per organisation, set on the Defaults page: the New
    /// Extension page has no publisher field, and an assistant calling
    /// <c>generate_extension</c> cannot override it either (#1615). The plan's own
    /// value is only used by an organisation that has not set one.
    /// </summary>
    private async Task<StandaloneExtensionPlan> ApplyOrganizationPublisherAsync(
        StandaloneExtensionPlan plan, CancellationToken ct)
    {
        var publisher = (await GetOrgConfigAsync(ct)).Settings.DefaultPublisher;
        return string.IsNullOrWhiteSpace(publisher) ? plan : plan with { Publisher = publisher };
    }

    private static readonly IReadOnlyDictionary<string, string> NoErrors =
        new Dictionary<string, string>();

    /// <summary>
    /// <paramref name="sibling"/> with its prefix settled: the one the
    /// workspace saved, or the organisation's policy for a workspace saved
    /// before the prefix was recorded. Callers that name the new extension's
    /// folder before generating (the GitHub delivery's "already there" check)
    /// resolve through here so they name the same folder the generator writes.
    /// </summary>
    public async Task<SiblingWorkspaceContext> ResolveSiblingAsync(
        SiblingWorkspaceContext sibling, CancellationToken ct = default) =>
        ResolveSibling(sibling, await GetOrgConfigAsync(ct));

    private static SiblingWorkspaceContext ResolveSibling(SiblingWorkspaceContext sibling, OrganizationConfig orgConfig) =>
        sibling with
        {
            ExtensionPrefix = ExtensionPrefixPolicy.ForExistingWorkspace(
                orgConfig.Settings, sibling.ExtensionPrefix, sibling.ShortName, sibling.WorkspaceName),
        };

    /// <summary>
    /// What changes about an extension that joins an existing workspace: it is
    /// named with the workspace's prefix, takes the publisher its Core was
    /// saved with, and it leaves the example files out.
    /// The workspace already has the template's examples, and a second copy
    /// would repeat their object names under the same prefix - which AL refuses
    /// as soon as one extension depends on the other.
    /// </summary>
    private static StandaloneExtensionPlan ApplySibling(StandaloneExtensionPlan plan, SiblingWorkspaceContext sibling) =>
        plan with
        {
            ExtensionName = sibling.ExtensionNameFor(plan.ExtensionName),
            IncludeExamples = false,
            Publisher = sibling.SavedPublisher ?? plan.Publisher,
        };

    /// <summary>
    /// The two ways a new extension can collide with the workspace it joins:
    /// a folder the workspace already has, and object IDs one of its
    /// extensions already uses. The ID check needs the saved extension list, so
    /// a workspace saved without one is only checked for the folder.
    /// </summary>
    private static void ValidateAgainstSibling(StandaloneExtensionPlan plan, SiblingWorkspaceContext sibling)
    {
        var errors = new Dictionary<string, string>();
        var folder = sibling.FolderNameFor(plan.ExtensionName);
        if (folder.Length > 0 && sibling.ExistingFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            errors[nameof(plan.ExtensionName)] =
                $"This solution already has an extension in a folder called {folder}. Give this one a different name.";
        }

        // The prefix makes the name longer than what was typed, and Business
        // Central refuses an extension name past its ceiling (AS0047).
        var fullName = sibling.ExtensionNameFor(plan.ExtensionName);
        if (fullName.Length > CustomerNaming.MaxExtensionNameLength)
        {
            errors[nameof(plan.ExtensionName)] =
                $"With the solution's prefix this name would be {fullName.Length} characters, and Business Central "
                + $"accepts at most {CustomerNaming.MaxExtensionNameLength}. Shorten it.";
        }

        var clash = (sibling.SavedExtensions ?? [])
            .FirstOrDefault(e => e.IdRangeFrom <= plan.IdRangeTo && plan.IdRangeFrom <= e.IdRangeTo);
        if (clash is not null)
        {
            var nextFree = sibling.SavedExtensions!.Max(e => e.IdRangeTo) + 1;
            errors[nameof(plan.IdRangeFrom)] =
                $"Overlaps the IDs {clash.Name} already uses ({clash.IdRangeFrom}-{clash.IdRangeTo}). "
                + $"The first ID no extension in this solution uses is {nextFree}.";
        }

        if (errors.Count > 0) throw new PlanValidationException(errors);
    }

    private async Task<StandaloneExtensionPlan> ResolveLatestVersionAsync(
        StandaloneExtensionPlan plan, CancellationToken ct)
    {
        var (application, runtime) = await ResolveLatestVersionAsync(plan.ApplicationVersion, plan.RuntimeVersion, ct);
        return plan with { ApplicationVersion = application, RuntimeVersion = runtime };
    }

    /// <summary>
    /// Swaps the "Latest" choice for the newest application version in the
    /// catalogue. The web forms do this before they build a plan, but an MCP
    /// caller can pass the sentinel straight through, and without this it
    /// landed in app.json as <c>"application": "latest"</c>. Both values swap
    /// together, as the forms do, so app.json stays consistent.
    /// </summary>
    private async Task<(string Application, string Runtime)> ResolveLatestVersionAsync(
        string application, string runtime, CancellationToken ct)
    {
        if (!IsLatest(application) && !IsLatest(runtime)) return (application, runtime);

        var latest = await ApplicationVersionService.FindLatestAsync(_db, ct)
            ?? throw new PlanValidationException(new Dictionary<string, string>
            {
                ["ApplicationVersion"] = "\"Latest\" needs at least one application version to pick from, "
                    + "and none have been added yet. Choose a specific version, or ask an admin to add one.",
            });
        return (latest.Application, latest.Runtime);

        static bool IsLatest(string value) =>
            string.Equals(value?.Trim(), ApplicationVersionService.LatestSentinel, StringComparison.OrdinalIgnoreCase);
    }

    // ===== Loading =====

    private static PlanValidationException TemplateNotFound(string key) =>
        new(new Dictionary<string, string>
        {
            ["TemplateKey"] = $"Template '{key}' was not found.",
        });

    private async Task<RuntimeTemplate> LoadTemplateAsync(string key, CancellationToken ct, bool pathsOnly = false)
    {
        // EF doesn't support a recursive Include on the folder tree, so the
        // top-level Folders + Files come through here and any nested levels
        // are loaded as a flat list below and reassembled.
        var template = await _db.RuntimeTemplates
            .AsNoTracking()
            .Where(t => t.DeletedAt == null && t.Key == key)
            .Include(t => t.WorkspaceExtensions.OrderBy(e => e.Ordering))
                .ThenInclude(e => e.Dependencies.OrderBy(d => d.Ordering))
            .Include(t => t.IncludedFiles.OrderBy(j => j.Ordering))
            .Include(t => t.RootFolders.OrderBy(f => f.Ordering))
            .FirstOrDefaultAsync(ct)
            ?? throw TemplateNotFound(key);

        // Folder tree hydration is delegated to FolderTreeHydrator so workspace
        // generation, template authoring loads, and cross-org imports share
        // one implementation (#77).
        await _folderTree.HydrateExtensionFolderTreeAsync(new[] { template }, ct, pathsOnly: pathsOnly);
        return template;
    }

    private async Task<List<Module>> LoadSelectedModulesAsync(IReadOnlyList<string> moduleKeys, CancellationToken ct, bool pathsOnly = false)
    {
        if (moduleKeys.Count == 0) return new();

        var modules = await _db.Modules
            .AsNoTracking()
            .Where(m => m.DeletedAt == null && moduleKeys.Contains(m.Key))
            .Include(m => m.Dependencies.OrderBy(d => d.Ordering))
            .ToListAsync(ct);

        await _folderTree.HydrateModuleExtensionFolderTreeAsync(modules, ct, pathsOnly: pathsOnly);

        // Preserve user-selected ordering — EF returns them in whatever
        // order the IN-clause matched.
        var byKey = modules.ToDictionary(m => m.Key);
        var ordered = new List<Module>(moduleKeys.Count);
        var missing = new List<string>();
        foreach (var key in moduleKeys)
        {
            if (byKey.TryGetValue(key, out var module)) ordered.Add(module);
            else missing.Add(key);
        }

        // A key that names no live module used to be skipped, yet the saved
        // settings still listed it, so the file described a module the
        // workspace does not contain (#1242). Refuse the plan instead. Reading
        // saved settings back accepts such keys, since a module can be
        // deleted after the workspace was generated (#1328).
        if (missing.Count > 0)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["SelectedModuleKeys"] =
                    $"No module with the key {string.Join(", ", missing.Select(k => $"'{k}'"))} exists. "
                    + "It may have been deleted since the list was loaded. Pick again from the modules available now.",
            });
        }
        return ordered;
    }

    // ===== Extension list building =====

    /// <summary>
    /// Walks the template's declared extensions in display order — required
    /// first, then the optional ones the user ticked — and appends one cloned
    /// extension per selected catalogue module. Each
    /// <see cref="EmittableExtension"/> carries a fresh GUID, its resolved
    /// id-range, the substituted display name, and the source folder tree.
    /// </summary>
    private List<EmittableExtension> BuildExtensionList(RuntimeTemplate template, ProjectPlan plan, IReadOnlyList<Module> modules, string publisher, NamingStyle folderStyle)
    {
        var selectedOptional = new HashSet<string>(plan.SelectedExtensionPaths, StringComparer.Ordinal);
        var list = new List<EmittableExtension>();

        // The ranges themselves come from IdRangeAllocator, which the New
        // Workspace preview also calls so the ID it shows is the ID it will
        // emit (#546). Allocation walks the same two lists in the same order as
        // the loops below, so index alignment is the contract between them -
        // asserted in IdRangeAllocatorTests rather than assumed here.
        var ranges = IdRangeAllocator.Allocate(
            template, plan.SelectedExtensionPaths, modules, plan.CoreIdRangeFrom, plan.CoreIdRangeTo);
        var next = 0;

        foreach (var ext in template.WorkspaceExtensions.OrderBy(e => e.Ordering))
        {
            if (!ext.Required && !selectedOptional.Contains(ext.Path)) continue;
            var range = ranges[next++];
            list.Add(BuildFromTemplate(ext, template, plan, range.From, range.To, publisher, folderStyle));
        }

        foreach (var module in modules)
        {
            var range = ranges[next++];
            list.Add(BuildFromModule(module, template, plan, range.From, range.To, publisher, folderStyle));
        }

        if (plan.CreateTestApps)
        {
            var testRanges = IdRangeAllocator.AllocateTestApps(template, ranges, path => TestApps.FolderFor(path, folderStyle));
            ValidateTestAppRanges(list, testRanges);
            var extensions = list.ToList();
            list.AddRange(extensions.Select((ext, i) => BuildTestApp(ext, extensions, testRanges[i])));
        }

        return list;
    }

    /// <summary>
    /// The test app beside <paramref name="ext"/> (#1889). It depends on the extension,
    /// on everything the extension depends on, and on Microsoft's test libraries: a
    /// test of a flow that starts in Warehouse and reads MasterData's tables lives in
    /// Warehouse's test app, and AL only lets an app use objects from the apps it lists
    /// itself. It carries no folders of its own - its files are the organisation's
    /// "every test app" files.
    /// </summary>
    private static EmittableExtension BuildTestApp(EmittableExtension ext, IReadOnlyList<EmittableExtension> extensions, AllocatedIdRange range) => new(
        Path: range.Path,
        Name: TestApps.NameFor(ext.Name),
        Id: Guid.NewGuid(),
        IdRangeFrom: range.From,
        IdRangeTo: range.To,
        Application: ext.Application,
        Runtime: ext.Runtime,
        Publisher: ext.Publisher,
        IsModuleClone: false,
        ModuleKey: null,
        ModuleName: TestApps.NameFor(ext.Name),
        FolderRoots: [],
        Dependencies:
        [
            new EmittableDependency(ext.Path, null, null, null, null, null),
            // A module clone's implicit dependencies on the required extensions,
            // which WorkspaceZipBuilder adds to the clone itself at emit time.
            .. ext.IsModuleClone
                ? extensions.Where(e => e.Required && !e.IsModuleClone).Select(e => new EmittableDependency(e.Path, null, null, null, null, null))
                : [],
            .. ext.Dependencies,
            .. TestApps.Libraries.Select(l => new EmittableDependency(null, null, l.Id, l.Name, TestApps.LibraryPublisher, ext.Application)),
        ],
        Required: false,
        IsTest: true,
        TestedPath: ext.Path);

    private EmittableExtension BuildFromTemplate(WorkspaceExtension ext, RuntimeTemplate template, ProjectPlan plan, int from, int to, string publisher, NamingStyle folderStyle)
    {
        var name = SubstituteScalar(ext.NameTemplate, plan, template, folderStyle);
        return new EmittableExtension(
            Path: ext.Path,
            Name: name,
            Id: Guid.NewGuid(),
            IdRangeFrom: from,
            IdRangeTo: to,
            Application: !string.IsNullOrEmpty(ext.Application) ? ext.Application : plan.ApplicationVersion,
            Runtime: !string.IsNullOrEmpty(ext.Runtime) ? ext.Runtime : plan.RuntimeVersion,
            Publisher: publisher,
            IsModuleClone: false,
            ModuleKey: null,
            ModuleName: name,
            FolderRoots: BuildFolderTree(ext.Folders),
            Dependencies: ext.Dependencies
                .OrderBy(d => d.Ordering)
                .Select(d => new EmittableDependency(d.RefExtensionPath, d.RefModuleKey, d.LitId, d.LitName, d.LitPublisher, d.LitVersion))
                .ToList(),
            Required: ext.Required);
    }

    private EmittableExtension BuildFromModule(Module module, RuntimeTemplate template, ProjectPlan plan, int from, int to, string publisher, NamingStyle folderStyle)
    {
        // The cloned extension's folder name and rendered AL name both come
        // from Module.ExtensionName (a PascalCase admin-controlled value).
        // Module.Key stays as the URL/admin slug and the dep ref target —
        // not the folder.
        var nameTemplate = $"{{{{extension_prefix}}}} {module.ExtensionName}";
        var name = SubstituteScalar(nameTemplate, plan, template, folderStyle);

        // Module dependencies (from module_dependencies) become literal deps.
        // Implicit dependencies on every required template-declared extension
        // get added in WorkspaceZipBuilder.ResolveDependencies at emit time
        // so they pick up the freshly-generated GUIDs from the rest of the
        // list (used when rendering {{dependencies_array}} in app.json).
        var deps = module.Dependencies
            .OrderBy(d => d.Ordering)
            .Select(d => new EmittableDependency(null, null, d.DepId, d.DepName, d.DepPublisher, d.DepVersion))
            .ToList();

        // A module copied from a repository also carries what that repository's
        // own app.json depended on (#1415), after the typed ones; a typed entry
        // for the same app wins, so an Editor can pin a different version.
        foreach (var dep in ModuleSourceColumns.ReadDependencies(module.SourceDependenciesJson))
        {
            if (deps.Any(d => string.Equals(d.LitId, dep.DepId, StringComparison.OrdinalIgnoreCase))) continue;
            deps.Add(new EmittableDependency(null, null, dep.DepId, dep.DepName, dep.DepPublisher, dep.DepVersion));
        }

        return new EmittableExtension(
            Path: module.ExtensionName,
            Name: name,
            Id: Guid.NewGuid(),
            IdRangeFrom: from,
            IdRangeTo: to,
            Application: plan.ApplicationVersion,
            Runtime: plan.RuntimeVersion,
            Publisher: publisher,
            IsModuleClone: true,
            ModuleKey: module.Key,
            ModuleName: module.ExtensionName,
            FolderRoots: BuildModuleFolderTree(module.ExtensionFolders),
            Dependencies: deps,
            Required: false,
            SourceRepository: module.SourceRepository,
            SourceCommit: module.SourceRepository is null ? null : module.SourceCommitSha);
    }

    private static List<FolderNode> BuildFolderTree(IEnumerable<WorkspaceExtensionFolder> roots) =>
        roots.OrderBy(f => f.Ordering)
            .Select(f => new FolderNode(
                f.Path,
                f.Files.OrderBy(x => x.Ordering).Select(x => new FileLeaf(x.Path, x.Content, x.IsExample)).ToList(),
                BuildFolderTree(f.Folders)))
            .ToList();

    private static List<FolderNode> BuildModuleFolderTree(IEnumerable<ModuleExtensionFolder> roots) =>
        roots.OrderBy(f => f.Ordering)
            .Select(f => new FolderNode(
                f.Path,
                f.Files.OrderBy(x => x.Ordering).Select(x => new FileLeaf(x.Path, x.Content, x.IsExample)).ToList(),
                BuildModuleFolderTree(f.Folders)))
            .ToList();

    // ===== Validation =====

    private static void ValidateWorkspacePlan(ProjectPlan plan)
    {
        var errors = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(plan.TemplateKey)) errors[nameof(plan.TemplateKey)] = "Required.";
        // The customer name is typed as it should appear, in any script: the
        // folder and file names are transliterated out of it by CustomerNaming
        // rather than restricting what may be typed. All it has to carry is
        // something to name with, and nothing a file name cannot hold.
        // See .design/customer-naming.md.
        if (string.IsNullOrWhiteSpace(plan.WorkspaceName)
            || plan.WorkspaceName.Length > CustomerNaming.MaxLength
            || plan.WorkspaceName.Any(char.IsControl)
            || !CustomerNaming.HasNameCharacters(plan.WorkspaceName))
            errors[nameof(plan.WorkspaceName)] = "Required. Give the customer's name, for example CRONUS A/S.";
        // The short name is only ever displayed, so the same "nothing a file
        // name cannot hold" rule applies - it just has a tighter ceiling,
        // because shortening long names is the whole point of it.
        if (plan.ShortName is { } shortName
            && (shortName.Length > CustomerNaming.MaxShortNameLength || shortName.Any(char.IsControl)))
            errors[nameof(plan.ShortName)] = "At most 50 characters.";
        if (plan.CoreIdRangeFrom <= 0) errors[nameof(plan.CoreIdRangeFrom)] = "Must be greater than zero.";
        if (plan.CoreIdRangeTo <= plan.CoreIdRangeFrom) errors[nameof(plan.CoreIdRangeTo)] = "Must be greater than 'from'.";
        if (string.IsNullOrWhiteSpace(plan.ApplicationVersion)) errors[nameof(plan.ApplicationVersion)] = "Required.";
        if (string.IsNullOrWhiteSpace(plan.RuntimeVersion)) errors[nameof(plan.RuntimeVersion)] = "Required.";
        // The same 8-4-4-4-12 form the field's pattern asks for: the value goes
        // into the launch configurations, where anything else fails only when
        // the user publishes (#1545).
        if (!string.IsNullOrWhiteSpace(plan.TenantId) && !Guid.TryParseExact(plan.TenantId.Trim(), "D", out _))
            errors[nameof(plan.TenantId)] =
                "Give the tenant ID as a GUID, for example 8a4f1c3e-1b2d-4e6f-9c1a-3d5b7e9f2a4c, or leave it blank.";
        if (errors.Count > 0) throw new PlanValidationException(errors);
    }

    private static void ValidateExtensionPlan(StandaloneExtensionPlan plan)
    {
        var errors = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(plan.TemplateKey)) errors[nameof(plan.TemplateKey)] = "Required.";
        if (string.IsNullOrWhiteSpace(plan.ExtensionName) || !ExtensionNameRegex.IsMatch(plan.ExtensionName))
            errors[nameof(plan.ExtensionName)] = "Required. Letters, digits and spaces only; must start with a letter.";
        else if (plan.ExtensionName.Length > CustomerNaming.MaxExtensionNameLength)
            errors[nameof(plan.ExtensionName)] =
                $"At most {CustomerNaming.MaxExtensionNameLength} characters, which is the most Business Central accepts.";
        // Not a form field: the publisher always comes from the org's defaults.
        // "Required." would send the user hunting for an input that isn't there.
        if (string.IsNullOrWhiteSpace(plan.Publisher))
            errors[nameof(plan.Publisher)] =
                "Your organisation has no publisher name set yet, and every extension needs one. "
                + "An admin can set it under Administration, on the Defaults page.";
        if (plan.IdRangeFrom <= 0) errors[nameof(plan.IdRangeFrom)] = "Must be greater than zero.";
        if (plan.IdRangeTo <= plan.IdRangeFrom) errors[nameof(plan.IdRangeTo)] = "Must be greater than 'from'.";
        if (string.IsNullOrWhiteSpace(plan.ApplicationVersion)) errors[nameof(plan.ApplicationVersion)] = "Required.";
        if (string.IsNullOrWhiteSpace(plan.RuntimeVersion)) errors[nameof(plan.RuntimeVersion)] = "Required.";

        // Each dependency goes into app.json as it is, so it needs all four
        // fields and a real app id: the AL compiler refuses anything less, and
        // only the page's manual-entry box checked this before (#1615).
        var seenIds = new HashSet<Guid>();
        for (var i = 0; i < plan.Dependencies.Count; i++)
        {
            var dep = plan.Dependencies[i];
            var which = string.IsNullOrWhiteSpace(dep.DepName) ? $"Dependency {i + 1}" : $"The dependency {dep.DepName.Trim()}";
            if (!Guid.TryParse(dep.DepId?.Trim(), out var depId))
            {
                errors[$"Dependencies[{i}].DepId"] =
                    $"{which} needs its app id as a GUID, for example 63ca2fa4-4f03-4f2b-a480-172fef340d3f.";
            }
            else if (!seenIds.Add(depId))
            {
                errors[$"Dependencies[{i}].DepId"] = $"Duplicate dependency id '{dep.DepId}'.";
            }
            if (string.IsNullOrWhiteSpace(dep.DepName))
                errors[$"Dependencies[{i}].DepName"] = $"{which} needs a name.";
            if (string.IsNullOrWhiteSpace(dep.DepPublisher))
                errors[$"Dependencies[{i}].DepPublisher"] = $"{which} needs a publisher.";
            if (string.IsNullOrWhiteSpace(dep.DepVersion))
                errors[$"Dependencies[{i}].DepVersion"] = $"{which} needs a version, for example 1.0.0.0.";
        }
        if (errors.Count > 0) throw new PlanValidationException(errors);
    }

    /// <summary>
    /// The one Core-range rule that needs the template: everything the
    /// workspace allocates after Core is shifted by however far the workspace
    /// moved the end of the Core range (#730), so a large enough downward move
    /// would put the first slot after Core at or below object id 0.
    ///
    /// <para>Keyed on <c>CoreIdRangeTo</c> because that is the field the shift
    /// keys on, and because the New Workspace page renders that key inline next
    /// to the range editor rather than in its page-level error list.</para>
    /// </summary>
    private static void ValidateCoreRangeAgainstTemplate(ProjectPlan plan, RuntimeTemplate template)
    {
        if (IdRangeAllocator.ModuleRangeStart(template, plan.CoreIdRangeTo) >= 1) return;

        throw new PlanValidationException(new Dictionary<string, string>
        {
            [nameof(plan.CoreIdRangeTo)] =
                "Raise the Core range: the extensions after it would start below ID 1.",
        });
    }

    /// <summary>
    /// Rejects the plan when a rendered extension name is longer than Business
    /// Central will accept. The names only exist once the templates have been
    /// substituted, which is why this runs here rather than in
    /// <see cref="ValidateWorkspacePlan"/> - running it inside
    /// <c>PrepareWorkspaceAsync</c> still means the page catches it before the
    /// form posts, not on the way out of the generator.
    ///
    /// <para>Keyed on <c>ShortName</c> because that is the field the user can
    /// do something about: the customer name is the customer's, the prefix is
    /// the organisation's.</para>
    /// </summary>
    private static void ValidateExtensionNames(IReadOnlyList<EmittableExtension> extensions)
    {
        if (extensions.All(e => e.Name.Length <= CustomerNaming.MaxExtensionNameLength)) return;

        throw new PlanValidationException(new Dictionary<string, string>
        {
            ["ShortName"] =
                "The extension name would be longer than 200 characters, which Business Central "
                + "refuses. Use a shorter short name.",
        });
    }

    /// <summary>
    /// Every extension is written to the folder named by its path, and a
    /// module clone's path is the module's extension name - which nothing
    /// keeps apart from another module's or from a template extension's
    /// ("Core"). Two extensions in one folder would put two <c>app.json</c>
    /// entries in the ZIP, only one of which survives extraction, so the plan
    /// is refused instead (#1240). Case-insensitive because Windows, where
    /// most of these workspaces are unzipped, folds the two together.
    /// </summary>
    private static void ValidateExtensionFolders(IReadOnlyList<EmittableExtension> extensions)
    {
        var clashes = extensions
            .GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => $"{string.Join(" and ", group.Select(Describe))} would share the folder {group.Key}")
            .ToList();
        if (clashes.Count == 0) return;

        throw new PlanValidationException(new Dictionary<string, string>
        {
            ["SelectedModuleKeys"] =
                $"{string.Join("; ", clashes)}. Pick only one of them, or ask an editor to give one a different extension name.",
        });

        static string Describe(EmittableExtension e) =>
            e.IsModuleClone ? $"the {e.ModuleName} module ({e.ModuleKey})" : $"the template's {e.Path} extension";
    }

    /// <summary>
    /// Refuses a selected extension the template does not have. It used to be
    /// skipped while the saved workspace settings still listed it, so a typo
    /// ("Tests" for "Test") produced a workspace without that extension and
    /// reported success. Same rule as unknown module keys (#1242, #1342).
    /// Matched ordinally, as <see cref="BuildExtensionList"/> matches them.
    /// </summary>
    private static void ValidateSelectedExtensionPaths(ProjectPlan plan, RuntimeTemplate template)
    {
        var known = new HashSet<string>(template.WorkspaceExtensions.Select(e => e.Path), StringComparer.Ordinal);
        var unknown = plan.SelectedExtensionPaths
            .Where(p => !known.Contains(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (unknown.Count == 0) return;

        var optional = template.WorkspaceExtensions
            .Where(e => !e.Required)
            .OrderBy(e => e.Ordering)
            .Select(e => e.Path)
            .ToList();
        var choices = optional.Count == 0
            ? "This template has no optional extensions."
            : $"Pick from {string.Join(", ", optional.Select(p => $"'{p}'"))}.";
        throw new PlanValidationException(new Dictionary<string, string>
        {
            ["SelectedExtensionPaths"] =
                $"The template has no extension called {string.Join(", ", unknown.Select(p => $"'{p}'"))}. {choices}",
        });
    }

    /// <summary>
    /// Rejects a plan where an extension depends on a template extension that
    /// is not part of this workspace - typically an optional one left unticked.
    /// The emit step refuses the same thing, but only once the form has posted,
    /// which lands the user on the error page instead of next to the checkbox
    /// (#546).
    /// </summary>
    private static void ValidateExtensionReferences(IReadOnlyList<EmittableExtension> extensions)
    {
        var present = new HashSet<string>(extensions.Select(e => e.Path), StringComparer.Ordinal);
        var missing = extensions
            .SelectMany(e => e.Dependencies
                .Where(d => d.RefExtensionPath is not null && !present.Contains(d.RefExtensionPath))
                .Select(d => $"{e.Path} needs {d.RefExtensionPath}"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (missing.Count == 0) return;

        throw new PlanValidationException(new Dictionary<string, string>
        {
            ["SelectedExtensionPaths"] =
                $"{string.Join("; ", missing)}. Tick the extension it needs as well, or untick the one that needs it.",
        });
    }

    /// <summary>
    /// Walks the final extension list and rejects the plan when any two
    /// resolved id ranges overlap. Per <c>unified-extensions.md</c> a
    /// workspace's allocated ranges have to be disjoint or AL refuses to
    /// compile a multi-extension app.
    /// </summary>
    /// <summary>
    /// Test apps take ids from their own range (<see cref="TestApps.IdRangeFrom"/>):
    /// refused, against the test app switch, when they don't fit in it or a shipped
    /// extension already uses part of it.
    /// </summary>
    private static void ValidateTestAppRanges(IReadOnlyList<EmittableExtension> extensions, IReadOnlyList<AllocatedIdRange> testRanges)
    {
        var span = $"{TestApps.IdRangeFrom}-{TestApps.IdRangeTo}";
        if (testRanges.Count > 0 && testRanges[^1].To > TestApps.IdRangeTo)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                [nameof(ProjectPlan.CreateTestApps)] =
                    $"Test apps use object ids {span}, which has no room for {testRanges.Count} of them. Choose fewer extensions or modules, or leave out test apps.",
            });
        }
        if (extensions.FirstOrDefault(e => e.IdRangeFrom <= TestApps.IdRangeTo && TestApps.IdRangeFrom <= e.IdRangeTo) is { } clash)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                [nameof(ProjectPlan.CreateTestApps)] =
                    $"Test apps use object ids {span}, and {clash.Name} already uses {clash.IdRangeFrom}-{clash.IdRangeTo}. Move its range, or leave out test apps.",
            });
        }
    }

    private static void ValidateIdRanges(IReadOnlyList<EmittableExtension> extensions)
    {
        var errors = new Dictionary<string, string>();
        for (var i = 0; i < extensions.Count; i++)
        {
            var a = extensions[i];
            for (var j = i + 1; j < extensions.Count; j++)
            {
                var b = extensions[j];
                if (a.IdRangeFrom <= b.IdRangeTo && b.IdRangeFrom <= a.IdRangeTo)
                {
                    errors[$"Extensions[{j}].IdRange"] =
                        $"Extension '{b.Path}' id range {b.IdRangeFrom}..{b.IdRangeTo} overlaps '{a.Path}' {a.IdRangeFrom}..{a.IdRangeTo}.";
                }
            }
        }
        if (errors.Count > 0) throw new PlanValidationException(errors);
    }

    // ===== Test apps for an existing repository =====

    /// <summary>
    /// The organisation's "every test app" files (the example test, and whatever an
    /// admin added), rendered for one test app being added to a repository that
    /// already exists (#1888). The values come from the test app's own
    /// <paramref name="testAppJson"/>, as <see cref="TestAppScaffolder.BuildAppJson"/>
    /// made it. <paramref name="templateKey"/> is the template the repository's saved
    /// settings name, when there are any, and only lends its affix.
    /// </summary>
    public async Task<IReadOnlyList<(string Path, string Content)>> RenderTestAppFilesAsync(
        string testAppJson, string? templateKey, CancellationToken ct = default)
    {
        var orgConfig = await GetOrgConfigAsync(ct);
        var template = templateKey is null
            ? null
            : await _db.RuntimeTemplates.AsNoTracking()
                .Where(t => t.Key == templateKey && t.DeletedAt == null)
                .FirstOrDefaultAsync(ct);

        var app = System.Text.Json.Nodes.JsonNode.Parse(testAppJson)!.AsObject();
        string Value(string key) => app[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var text) ? text : string.Empty;
        var range = app["idRanges"]![0]!;
        var name = Value("name");
        var ctx = new MustacheContext(
            Name: name,
            WorkspaceName: string.Empty,
            ShortName: string.Empty,
            ModuleName: name,
            Publisher: Value("publisher"),
            ExtensionPrefix: string.Empty,
            Affix: template is null || template.Defaults.AffixType == AffixType.None ? string.Empty : template.Defaults.Affix,
            FolderPath: string.Empty,
            ExtensionId: Value("id"),
            ExtensionName: name,
            PlatformVersion: Value("platform"),
            ApplicationVersion: Value("application"),
            Runtime: Value("runtime"),
            DependenciesArrayJson: app["dependencies"]!.ToJsonString(),
            IdRangesArrayJson: app["idRanges"]!.ToJsonString(),
            IdRangeFrom: range["from"]!.ToJsonString(),
            FolderStyle: orgConfig.Settings.NamingFolderStyle);

        return orgConfig.Files
            // The test app's app.json is the scaffolder's; an admin's file of that name would write it twice.
            .Where(f => f.Scope == OrganizationFileScope.EveryTestApp
                && !string.Equals(f.Path, PlatformOrganizationFiles.AppJsonPath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Ordering)
            .Select(f => (f.Path, f.MustacheEnabled
                ? _mustache.Render(f.Content, ctx with { FolderPath = f.Path }, jsonStrings: f.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                : f.Content))
            .ToList();
    }

    // ===== Mustache substitution =====

    /// <summary>
    /// Scalar substitution used for the extension name (no folder-context
    /// awareness — names are built before folder traversal). Builds an
    /// empty-FolderPath context and delegates to <see cref="MustacheRenderer.Render"/>.
    /// </summary>
    /// <remarks>
    /// The result is trimmed: the stock name templates read
    /// <c>"{{extension_prefix}} Core"</c>, and an organisation that sets no
    /// prefix would otherwise get an extension called " Core".
    /// </remarks>
    private string SubstituteScalar(string source, ProjectPlan plan, RuntimeTemplate template, NamingStyle folderStyle)
    {
        var ctx = new MustacheContext(
            Name: source,
            WorkspaceName: plan.WorkspaceName,
            ShortName: plan.EffectiveShortName,
            ModuleName: source,
            Publisher: template.Defaults.Publisher,
            ExtensionPrefix: plan.ExtensionPrefix,
            Affix: template.Defaults.AffixType == AffixType.None ? string.Empty : template.Defaults.Affix,
            FolderPath: string.Empty,
            TenantId: plan.TenantId,
            FolderStyle: folderStyle);
        return _mustache.Render(source, ctx).Trim();
    }
}

/// <summary>Container for a finished archive. The stream is rewound and ready to copy to the HTTP response body.</summary>
public record GeneratedArchive(MemoryStream Stream, string FileName);

/// <summary>
/// Sibling-extension context for the New Extension flow: the existing
/// workspace a new extension is joining, read back from the settings it saved.
/// See "Adding to an existing workspace" in <c>.design/generation-engine.md</c>.
/// </summary>
public record SiblingWorkspaceContext(
    string WorkspaceName,
    IReadOnlyList<string> ModuleKeys,
    IReadOnlyList<string> ExistingFolders,
    /// <summary>
    /// The workspace's short name, read back from the settings it saved. Null
    /// for a workspace generated before short names existed, which falls back
    /// to the customer name.
    /// </summary>
    string? ShortName = null,
    /// <summary>
    /// The prefix the workspace's own extensions were named with ("CRO" in
    /// "CRO Core"). Blank for a workspace saved before the prefix was
    /// recorded; <see cref="GenerationService.ResolveSiblingAsync"/> fills it
    /// in from the organisation's policy, so read it after resolving.
    /// </summary>
    string? ExtensionPrefix = null,
    /// <summary>
    /// The workspace's saved settings, when the caller has them parsed - a
    /// GitHub repository's own <c>workspace.aldt.toml</c>. With them the
    /// generator writes that file back with the new extension listed, so the
    /// next extension added after it knows its ID range and folder. Null when
    /// only the fields above were posted (the ZIP download).
    /// </summary>
    ProjectPlan? SavedPlan = null,
    /// <summary>The extensions <see cref="SavedPlan"/> lists, Core first. Empty when it lists none.</summary>
    IReadOnlyList<WorkspaceExtensionIdentity>? SavedExtensions = null,
    /// <summary>
    /// The tenant the workspace was generated for. The rewritten
    /// <c>.code-workspace</c> file renders <c>{{tenant_id}}</c> from it, so the
    /// launch configurations keep the tenant they already had. Null falls back
    /// to <see cref="SavedPlan"/>'s.
    /// </summary>
    string? TenantId = null,
    /// <summary>
    /// The workspace's <c>.code-workspace</c> file as it stands, when the
    /// caller has it - a GitHub repository's own. With it the new folder is
    /// added to that file rather than the file being rebuilt from the
    /// organisation's template, so whatever was changed in it by hand since it
    /// was generated survives. Null rebuilds it (the ZIP download).
    /// </summary>
    string? CodeWorkspaceJson = null,
    /// <summary>
    /// The name of the <c>.code-workspace</c> file the workspace already has,
    /// when the caller knows it - a GitHub repository's own, or the name its
    /// saved settings recorded. The file is
    /// rewritten under that name rather than one derived again from the
    /// organisation's folder style, which may have changed since the workspace
    /// was generated (#1615). Null derives it.
    /// </summary>
    string? CodeWorkspaceFileName = null)
{
    /// <summary>
    /// The context for a workspace read back from its saved settings, carrying
    /// <see cref="SavedPlan"/> and <see cref="SavedExtensions"/> so the
    /// generator checks the new extension's IDs against the saved ones, takes
    /// the saved publisher, and writes the settings back with the new extension
    /// listed. Shared by the GitHub delivery and the ZIP download so both build
    /// the same context from the same file (#1239). The <c>.code-workspace</c>
    /// file name the settings recorded is carried too, so the file is rewritten
    /// under the name it already has (#1615).
    /// </summary>
    public static SiblingWorkspaceContext FromSavedWorkspace(WorkspaceConfigImport import)
    {
        var workspace = import.Workspace
            ?? throw new ArgumentException("Not a workspace's saved settings.", nameof(import));
        return new(
            workspace.WorkspaceName,
            workspace.SelectedModuleKeys,
            import.Extensions.Select(e => e.Folder).ToList(),
            workspace.ShortName,
            workspace.ExtensionPrefix,
            SavedPlan: workspace,
            SavedExtensions: import.Extensions,
            CodeWorkspaceFileName: import.CodeWorkspaceFileName);
    }

    /// <summary>
    /// The <c>.code-workspace</c> file this workspace is rewritten under: the one
    /// it already has, else the name the organisation's folder style gives it.
    /// </summary>
    public string CodeWorkspaceFileNameFor(NamingStyle folderStyle) =>
        CodeWorkspaceFileName ?? $"{CustomerNaming.Apply(WorkspaceName, folderStyle)}.code-workspace";

    /// <summary>The tenant with its fallback applied: this context's own, else the saved plan's, else blank.</summary>
    public string EffectiveTenantId => TenantId ?? SavedPlan?.TenantId ?? string.Empty;

    /// <summary>
    /// The publisher the workspace's Core extension was saved with, or null
    /// when the saved settings do not say. A new extension takes it, so it
    /// matches the rest of the solution even if the organisation's default
    /// publisher has changed since.
    /// </summary>
    public string? SavedPublisher => (SavedExtensions ?? [])
        .FirstOrDefault(e => e.Kind == WorkspaceExtensionIdentity.CoreKind && !string.IsNullOrWhiteSpace(e.Publisher))
        ?.Publisher;

    /// <summary>The short name with its fallback applied - see <see cref="ProjectPlan.EffectiveShortName"/>.</summary>
    public string EffectiveShortName => CustomerNaming.ShortNameOrFallback(ShortName, WorkspaceName);

    /// <summary>
    /// The name a new extension gets in this workspace: the workspace's prefix,
    /// then what was typed - "Banking" becomes "CRO Banking", the way a module
    /// becomes "CRO DocumentCapture". A name typed with the prefix already in
    /// front is kept as it is rather than prefixed twice.
    /// </summary>
    public string ExtensionNameFor(string typed)
    {
        var name = (typed ?? string.Empty).Trim();
        var prefix = ExtensionPrefix?.Trim();
        if (string.IsNullOrEmpty(prefix) || name.Length == 0 || StripPrefix(name, prefix) is not null) return name;
        return $"{prefix} {name}";
    }

    /// <summary>
    /// The folder a new extension gets in this workspace: the name without the
    /// prefix, as the workspace's own folders are ("Core", not "CROCore").
    /// </summary>
    public string FolderNameFor(string typed)
    {
        var name = (typed ?? string.Empty).Trim();
        var prefix = ExtensionPrefix?.Trim();
        var bare = string.IsNullOrEmpty(prefix) ? name : StripPrefix(name, prefix) ?? name;
        return CustomerNaming.Apply(bare, NamingStyle.PascalCase);
    }

    /// <summary>What follows "<paramref name="prefix"/> " at the start of <paramref name="name"/>, or null when it does not start that way.</summary>
    private static string? StripPrefix(string name, string prefix)
    {
        if (name.Length <= prefix.Length + 1
            || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || name[prefix.Length] != ' ')
        {
            return null;
        }
        var rest = name[(prefix.Length + 1)..].Trim();
        return rest.Length == 0 ? null : rest;
    }
}
