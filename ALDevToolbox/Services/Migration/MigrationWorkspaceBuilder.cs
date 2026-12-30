using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Generation;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.Templates;

namespace ALDevToolbox.Services.Migration;

/// <summary>What a migration is moving into: the template, the customer, and the plan generated from them.</summary>
/// <param name="TemplateName">The template's name, as the page shows it.</param>
/// <param name="AddTemplateExtensions">Whether the template's own extensions and modules come along (off by default, #1698).</param>
/// <param name="Plan">The workspace plan the template is generated from, built and validated when the preview was asked for.</param>
/// <param name="ProductionVersion">
/// The Business Central version of the customer's production environment, when a
/// solution of the customer's name already knows one. Each <c>app.json</c>'s
/// application, platform and runtime follow it; without it they stay the source's.
/// </param>
public sealed record MigrationTarget(
    string TemplateKey,
    string TemplateName,
    string CustomerName,
    bool AddTemplateExtensions,
    ProjectPlan Plan,
    string? ProductionVersion = null)
{
    /// <summary>
    /// The template as the preview generated it. Set once a preview has built
    /// its workspace; the run that follows reuses it instead of generating the
    /// template again, so an edit to the template in between is not picked up.
    /// </summary>
    internal MigrationWorkspaceBuilder.MigrationTemplate? Template { get; init; }

    /// <summary>
    /// The folder names the Admin gave moved extensions on the preview, by
    /// <see cref="MigrationExtension.Source"/> (#1830). Validated by
    /// <see cref="RepositoryMigrationService"/>; empty when none were renamed.
    /// </summary>
    public IReadOnlyDictionary<string, string> FolderNames { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Set when one extension moves on its own as a shared extension (#1875): it is
    /// laid out the way New Extension lays one out, at the repository's root, and
    /// its solution is a shared extension rather than a customer's. Null for a
    /// customer's workspace. <see cref="CustomerName"/> then holds the extension's name.
    /// </summary>
    public StandaloneExtensionPlan? ExtensionPlan { get; init; }

    /// <summary>Whether this moves one shared extension rather than a customer's workspace.</summary>
    public bool IsSharedExtension => ExtensionPlan is not null;
}

/// <summary>Why a source file is not in the new workspace.</summary>
public enum MigrationLeftBehindReason
{
    /// <summary>It sits outside every extension folder, at a repository's or workspace's root.</summary>
    NotInExtension,

    /// <summary>As <see cref="NotInExtension"/>, and the template has its own file in that place.</summary>
    ReplacedByTemplate,

    /// <summary>The template's <c>.gitignore</c> ignores it.</summary>
    IgnoredByGitignore,

    /// <summary>An Azure DevOps pipeline file of a repository that moves on its own (#1827).</summary>
    AzureDevOpsPipeline,

    /// <summary>A link in a repository that moves on its own; links are never followed (#1827).</summary>
    Link,
}

/// <summary>A file, or a folder of files, that a migration leaves behind.</summary>
/// <param name="Path">Inside the source repository; a folder ends in a slash.</param>
/// <param name="FileCount">How many files that is; 1 for a file.</param>
public sealed record MigrationLeftBehind(string RepositoryName, string Path, MigrationLeftBehindReason Reason, int FileCount);

/// <summary>The changes a migration makes to one extension's <c>app.json</c>.</summary>
public sealed record MigrationAppJsonReport(string Folder, string RepositoryName, IReadOnlyList<MigrationAppJsonChange> Changes);

/// <summary>The workspace a migration builds, as a preview reports it.</summary>
/// <param name="TemplateFolders">The template's own extension folders that were added, when the Admin asked for them.</param>
/// <param name="RootFiles">The files the template puts at the workspace's root.</param>
/// <param name="FileCount">How many files the new repository would hold.</param>
public sealed record MigrationWorkspace(
    string TemplateName,
    IReadOnlyList<string> TemplateFolders,
    IReadOnlyList<string> RootFiles,
    IReadOnlyList<MigrationAppJsonReport> AppJson,
    IReadOnlyList<MigrationLeftBehind> LeftBehind,
    IReadOnlyList<MigrationFinding> Findings,
    int FileCount)
{
    /// <summary>True when nothing found while building stands in the way.</summary>
    public bool CanMigrate => Findings.All(f => f.Severity != MigrationFindingSeverity.Blocking);
}

/// <summary>
/// Builds the new workspace of a migration on disk (issue #1700): the template
/// generated exactly as New Workspace generates it, each source extension copied
/// into its own folder with its <c>app.json</c> rebuilt on the template's, the
/// <c>.code-workspace</c> file and <c>workspace.aldt.toml</c> pointed at those
/// folders, and everything the template's <c>.gitignore</c> ignores taken out.
/// The preview builds it to report what would change; the migration itself
/// (#1701) builds it again and pushes it.
/// </summary>
public sealed class MigrationWorkspaceBuilder
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    private static readonly EnumerationOptions NoLinks = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    private readonly GenerationService _generation;
    private readonly WorkspaceConfigService _config;
    private readonly IProcessRunner _processes;
    private readonly TimeProvider _clock;
    private readonly ILogger<MigrationWorkspaceBuilder> _logger;

    public MigrationWorkspaceBuilder(
        GenerationService generation,
        WorkspaceConfigService config,
        IProcessRunner processes,
        TimeProvider clock,
        ILogger<MigrationWorkspaceBuilder> logger)
    {
        _generation = generation;
        _config = config;
        _processes = processes;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// The file at the new repository's root that points back at the Azure DevOps
    /// repositories it came from (Mads, #1701): their history is not copied, so
    /// this is where someone looking for it is sent.
    /// </summary>
    public const string ArchiveFile = "ARCHIVE.md";

    internal static string ArchiveText(
        DateTime movedOn, AzureDevOpsProject? project, IReadOnlyList<ClonedSource> sources, IReadOnlyDictionary<string, string> commits)
    {
        var text = new StringBuilder();
        text.AppendLine("# Archive").AppendLine();
        text.Append("This repository was moved from Azure DevOps on ")
            .Append(movedOn.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
            .AppendLine(" with AL Workbench.");
        text.AppendLine("Only the newest commit on the default branch of each repository below was copied, without its history.");
        text.AppendLine("The full history is still in Azure DevOps.").AppendLine();
        if (project is not null)
        {
            text.Append("Azure DevOps project: [").Append(project.DisplayName).Append("](").Append(project.WebUrl).AppendLine(")").AppendLine();
        }
        text.AppendLine("| Repository | Commit copied |");
        text.AppendLine("| --- | --- |");
        foreach (var source in sources)
        {
            var name = Escape(source.RepositoryName);
            var commit = commits.GetValueOrDefault(source.RepositoryName);
            var repository = source.WebUrl is { } url ? $"[{name}]({url})" : name;
            var copied = commit is null ? "-"
                : source.WebUrl is { } web ? $"[{commit[..Math.Min(7, commit.Length)]}]({web}/commit/{commit})"
                : commit;
            text.Append("| ").Append(repository).Append(" | ").Append(copied).AppendLine(" |");
        }
        return text.ToString();

        static string Escape(string value) => value.Replace("|", "\\|").Replace("[", "\\[").Replace("]", "\\]");
    }

    /// <summary>
    /// Writes the workspace for <paramref name="target"/> into the empty folder
    /// <paramref name="destination"/>, from the extensions <paramref name="analysis"/>
    /// found in <paramref name="sources"/>. <paramref name="commits"/> maps each
    /// repository's name to the commit that was read, recorded in
    /// <c>workspace.aldt.toml</c> and in <see cref="ArchiveFile"/>, which links
    /// each source repository in <paramref name="project"/>.
    /// </summary>
    /// <exception cref="PlanValidationException">The template can no longer be generated (it was deleted, say).</exception>
    public async Task<MigrationWorkspace> BuildAsync(
        MigrationTarget target,
        IReadOnlyList<ClonedSource> sources,
        MigrationSourceAnalysis analysis,
        IReadOnlyDictionary<string, string> commits,
        string destination,
        AzureDevOpsProject? project,
        CancellationToken ct)
    {
        Directory.CreateDirectory(destination);
        var template = target.Template ?? await GenerateTemplateAsync(target, ct);
        if (target.IsSharedExtension)
        {
            return await BuildSharedExtensionAsync(target, template, sources, analysis, commits, destination, project, ct);
        }
        var findings = new List<MigrationFinding>();
        var templateFolders = template.Extensions.Select(e => e.Folder).ToList();
        var keptTemplateFolders = new List<string>();
        // A template extension a moved one stands in for, by its generated id: the
        // kept template extensions that depend on it are pointed at the moved one.
        var standIns = new Dictionary<Guid, MigrationExtension>();
        foreach (var extension in target.AddTemplateExtensions ? template.Extensions : [])
        {
            if (StandIn(extension, analysis.Extensions) is not { } moved)
            {
                keptTemplateFolders.Add(extension.Folder);
                continue;
            }
            standIns[extension.Id] = moved;
            findings.Add(new MigrationFinding(MigrationFindingSeverity.Warning, moved.RepositoryName,
                $"The template's extension \"{extension.Name}\" is left out: the moved extension \"{moved.Name}\" in \"{moved.Folder}\" takes its place."));
        }

        // A moved extension's folder (renamed on the preview, #1830, or a repository's
        // own name) can't take a name the template uses for something other than an
        // extension at the workspace's root: README.md, the .code-workspace file, a folder.
        var templateRoots = template.Files.Keys.Concat(template.Directories)
            .Select(p => p.Split('/')[0])
            .Append(ArchiveFile)
            .Where(p => !templateFolders.Contains(p, StringComparer.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A kept template extension's folder too: only a folder the source itself
        // uses stands in for one, so a typed name landing on it is a clash.
        templateRoots.UnionWith(keptTemplateFolders);
        var taken = analysis.Extensions.Where(e => templateRoots.Contains(e.Folder)).ToList();
        if (taken.Count > 0)
        {
            foreach (var extension in taken)
            {
                findings.Add(new MigrationFinding(MigrationFindingSeverity.Blocking, extension.RepositoryName,
                    $"{extension.Name} would go into \"{extension.Folder}\", which the template already uses at the root of the repository. Click its folder name to rename it."));
            }
            return new MigrationWorkspace(target.TemplateName, keptTemplateFolders, [], [], [], findings, 0);
        }

        // The template's files, less the parts rebuilt below and its own extensions unless asked for.
        var dropped = templateFolders.Except(keptTemplateFolders, StringComparer.OrdinalIgnoreCase).ToList();
        var rootFiles = new List<string>();
        foreach (var dir in template.Directories)
        {
            if (!InFolders(dir, dropped)) Directory.CreateDirectory(Under(destination, dir));
        }
        foreach (var (path, content) in template.Files)
        {
            if (InFolders(path, dropped)) continue;
            if (path == template.CodeWorkspaceFile || path == WorkspaceConfigService.FileName)
            {
                rootFiles.Add(path); // rewritten below
                continue;
            }
            Write(Under(destination, path), standIns.Count > 0 && IsAppJson(path) ? RepointDependencies(content, standIns) : content);
            if (!path.Contains('/')) rootFiles.Add(path);
        }

        var appJson = new List<MigrationAppJsonReport>();
        var leftBehind = new List<MigrationLeftBehind>();
        var identities = template.Extensions
            .Where(e => keptTemplateFolders.Contains(e.Folder, StringComparer.OrdinalIgnoreCase))
            .ToList();
        var bySource = analysis.Extensions.ToLookup(e => e.RepositoryName, StringComparer.Ordinal);

        foreach (var source in sources)
        {
            var extensions = bySource[source.RepositoryName].ToList();
            foreach (var extension in extensions)
            {
                ct.ThrowIfCancellationRequested();
                var from = extension.SourcePath.Length == 0 ? source.Directory : Path.Combine(source.Directory, extension.SourcePath);
                var nested = extensions
                    .Where(e => e != extension && IsBelow(e.SourcePath, extension.SourcePath))
                    .Select(e => e.SourcePath)
                    .ToList();
                // Under() keeps a folder name from a source (a repository's name)
                // inside the workspace whatever it holds.
                var to = Under(destination, extension.Folder);
                CopyExtension(from, to, extension.SourcePath, nested);

                var manifestPath = Path.Combine(to, AppJsonManifestParser.FileName);
                var sourceJson = MigrationAppJson.Parse(await File.ReadAllTextAsync(manifestPath, ct)) ?? new JsonObject();
                var (normalized, changes) = MigrationAppJson.Normalize(
                    TemplateAppJsonFor(template, destination, to), sourceJson, BusinessCentralWaves.MajorOf(target.ProductionVersion),
                    relative => FileInWorkspace(destination, to, relative));
                await File.WriteAllTextAsync(manifestPath, WorkspaceZipBuilder.WriteJson(normalized) + "\n", ct);
                appJson.Add(new MigrationAppJsonReport(extension.Folder, extension.RepositoryName, changes));
                identities.Add(Identity(extension, normalized, commits.GetValueOrDefault(extension.RepositoryName)));
            }

            leftBehind.AddRange(OutsideExtensions(source, extensions.Select(e => e.SourcePath).ToList(), template));
        }

        await File.WriteAllTextAsync(Path.Combine(destination, ArchiveFile), ArchiveText(_clock.GetUtcNow().UtcDateTime, project, sources, commits), ct);
        if (!rootFiles.Contains(ArchiveFile, StringComparer.OrdinalIgnoreCase)) rootFiles.Add(ArchiveFile);

        await WriteWorkspaceFilesAsync(destination, template, target, dropped, analysis.Extensions.Select(e => e.Folder).ToList(), identities, ct);
        leftBehind.AddRange(await RemoveIgnoredAsync(destination, analysis.Extensions, findings, ct));

        var fileCount = Directory.EnumerateFiles(destination, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Count(f => !Path.GetRelativePath(destination, f).Replace('\\', '/').StartsWith(".git/", StringComparison.Ordinal));
        _logger.LogInformation(
            "Built a migration workspace from template {Template} with {ExtensionCount} moved extensions: {FileCount} files, {LeftBehind} left behind.",
            target.TemplateKey, analysis.Extensions.Count, fileCount, leftBehind.Count);

        return new MigrationWorkspace(
            target.TemplateName,
            keptTemplateFolders,
            rootFiles.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            appJson.OrderBy(a => a.Folder, StringComparer.OrdinalIgnoreCase).ToList(),
            leftBehind
                .OrderBy(l => l.RepositoryName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(l => l.Path, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            findings,
            fileCount);
    }

    /// <summary>
    /// <see cref="BuildAsync"/> for one shared extension (#1875): laid out the way New
    /// Extension lays one out, with the extension at the repository's root beside the
    /// template's root files, and no workspace file. Exactly one extension can move
    /// this way; anything else is a blocking finding.
    ///
    /// <para>The moved extension's files win inside folders, so its own <c>src</c>,
    /// <c>.vscode</c> and the like are kept and the template's scaffold is not used.
    /// At the root the template's files win, as they do for a workspace (#1698).</para>
    /// </summary>
    private async Task<MigrationWorkspace> BuildSharedExtensionAsync(
        MigrationTarget target,
        MigrationTemplate template,
        IReadOnlyList<ClonedSource> sources,
        MigrationSourceAnalysis analysis,
        IReadOnlyDictionary<string, string> commits,
        string destination,
        AzureDevOpsProject? project,
        CancellationToken ct)
    {
        var findings = new List<MigrationFinding>();
        if (analysis.Extensions.Count != 1)
        {
            var repository = analysis.Extensions.FirstOrDefault()?.RepositoryName ?? sources.FirstOrDefault()?.RepositoryName ?? string.Empty;
            var oneRepository = analysis.Extensions.Select(e => e.RepositoryName).Distinct(StringComparer.Ordinal).Count() == 1;
            findings.Add(new MigrationFinding(MigrationFindingSeverity.Blocking, repository,
                analysis.Extensions.Count == 0
                    ? "There is no extension to move. Choose the repository that holds the shared extension."
                    : oneRepository
                        ? $"{repository} holds {analysis.Extensions.Count} extensions ({string.Join(", ", analysis.Extensions.Select(e => e.Name))}), "
                          + "and a shared extension moves on its own. Move it as a customer's repositories instead."
                        : $"A shared extension is moved on its own, but these repositories hold {analysis.Extensions.Count} extensions. "
                          + "Choose only the repository that holds it, or move them as a customer's repositories instead."));
            return new MigrationWorkspace(target.TemplateName, [], [], [], [], findings, 0);
        }

        var extension = analysis.Extensions[0];
        var source = sources.First(s => s.RepositoryName == extension.RepositoryName);
        var from = extension.SourcePath.Length == 0 ? source.Directory : Path.Combine(source.Directory, extension.SourcePath);
        // The extension's folder becomes the repository, so its repository-level files
        // (pipelines, workspace file, .gitignore) stay behind even when it sat in a subfolder.
        CopyExtension(from, destination, extension.SourcePath, [], asRepositoryRoot: true);

        var leftBehind = new List<MigrationLeftBehind>();
        if (extension.SourcePath.Length > 0)
        {
            foreach (var file in Directory.EnumerateFiles(from, "*", NoLinks).Where(f => IsRepositoryLevel(Path.GetFileName(f), isFolder: false)))
            {
                leftBehind.Add(new MigrationLeftBehind(source.RepositoryName, Join(extension.SourcePath, Path.GetFileName(file)), MigrationLeftBehindReason.NotInExtension, 1));
            }
            foreach (var dir in Directory.EnumerateDirectories(from, "*", NoLinks).Where(d => IsRepositoryLevel(Path.GetFileName(d), isFolder: true)))
            {
                var count = Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }).Count();
                if (count > 0) leftBehind.Add(new MigrationLeftBehind(source.RepositoryName, Join(extension.SourcePath, Path.GetFileName(dir)) + "/", MigrationLeftBehindReason.NotInExtension, count));
            }
        }
        var rootFiles = new List<string>();
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in template.Directories.Where(IsSharedRootPath))
        {
            Directory.CreateDirectory(Under(destination, dir));
        }
        foreach (var (path, content) in template.Files)
        {
            if (!IsSharedRootPath(path) || path == AppJsonManifestParser.FileName || path == WorkspaceConfigService.FileName) continue;
            var to = Under(destination, path);
            if (!path.Contains('/'))
            {
                rootFiles.Add(path);
                // The extension's own README, say: the template's takes its place.
                var existing = Directory.EnumerateFiles(destination, "*", NoLinks)
                    .FirstOrDefault(f => Path.GetFileName(f).Equals(path, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    leftBehind.Add(new MigrationLeftBehind(source.RepositoryName, Join(extension.SourcePath, Path.GetFileName(existing)),
                        MigrationLeftBehindReason.ReplacedByTemplate, 1));
                    File.Delete(existing);
                }
            }
            else if (Directory.Exists(Path.GetDirectoryName(to))
                && Directory.EnumerateFiles(Path.GetDirectoryName(to)!, "*", NoLinks)
                    .Any(f => Path.GetFileName(f).Equals(Path.GetFileName(to), StringComparison.OrdinalIgnoreCase)))
            {
                continue; // the extension's own copy, inside a folder, wins (whatever its case)
            }
            Write(to, content);
            written.Add(path);
        }

        var manifestPath = Path.Combine(destination, AppJsonManifestParser.FileName);
        var sourceJson = MigrationAppJson.Parse(await File.ReadAllTextAsync(manifestPath, ct)) ?? new JsonObject();
        var (normalized, changes) = MigrationAppJson.Normalize(
            TemplateAppJsonFor(template, destination, destination), sourceJson, null,
            relative => FileInWorkspace(destination, destination, relative));
        await File.WriteAllTextAsync(manifestPath, WorkspaceZipBuilder.WriteJson(normalized) + "\n", ct);
        var appJson = new MigrationAppJsonReport(string.Empty, extension.RepositoryName, changes);

        leftBehind.AddRange(OutsideExtensions(source, [extension.SourcePath], template));
        foreach (var other in sources.Where(s => s.RepositoryName != source.RepositoryName))
        {
            leftBehind.AddRange(OutsideExtensions(other, [], template));
        }

        await File.WriteAllTextAsync(Path.Combine(destination, ArchiveFile), ArchiveText(_clock.GetUtcNow().UtcDateTime, project, sources, commits), ct);
        if (!rootFiles.Contains(ArchiveFile, StringComparer.OrdinalIgnoreCase)) rootFiles.Add(ArchiveFile);
        await File.WriteAllTextAsync(
            Path.Combine(destination, WorkspaceConfigService.FileName),
            _config.BuildExtension(ExtensionPlanFrom(target.ExtensionPlan!, normalized)),
            ct);
        rootFiles.Add(WorkspaceConfigService.FileName);
        rootFiles.Add(AppJsonManifestParser.FileName);
        written.UnionWith(rootFiles);
        leftBehind.AddRange(await RemoveIgnoredAtRootAsync(destination, extension, written, ct));

        var fileCount = Directory.EnumerateFiles(destination, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Count(f => !Path.GetRelativePath(destination, f).Replace('\\', '/').StartsWith(".git/", StringComparison.Ordinal));
        _logger.LogInformation(
            "Built a shared extension migration from template {Template} for {Extension}: {FileCount} files, {LeftBehind} left behind.",
            target.TemplateKey, extension.Name, fileCount, leftBehind.Count);

        return new MigrationWorkspace(
            target.TemplateName,
            [],
            rootFiles.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            [appJson],
            leftBehind
                .OrderBy(l => l.RepositoryName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(l => l.Path, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            findings,
            fileCount);
    }

    /// <summary>
    /// Whether a path of a generated standalone extension belongs to the repository
    /// rather than to the template's scaffold: a file at the root, or anything in a
    /// folder whose name starts with a dot (<c>.assets</c>, <c>.github</c>,
    /// <c>.vscode</c>). An AL source folder never does, so the scaffold's
    /// <c>src</c> and its placeholders stay out of a moved extension.
    /// </summary>
    private static bool IsSharedRootPath(string path) => !path.Contains('/') || path.StartsWith('.');

    /// <summary>
    /// The settings New Extension would have saved for the moved extension, read from
    /// its rebuilt <c>app.json</c>, so the extension can be reopened there later.
    /// </summary>
    private static StandaloneExtensionPlan ExtensionPlanFrom(StandaloneExtensionPlan template, JsonObject appJson)
    {
        var (from, to) = FirstRange(appJson);
        var dependencies = appJson["dependencies"] is JsonArray array
            ? array.OfType<JsonObject>()
                .Select(d => new Domain.ValueObjects.DependencyEntry(Text(d, "id"), Text(d, "name"), Text(d, "publisher"), Text(d, "version")))
                .ToList()
            : [];
        return template with
        {
            // Kept only when New Extension would accept it back; otherwise the scaffold's name stands.
            ExtensionName = Text(appJson, "name") is { Length: > 0 } name
                && name.Length <= CustomerNaming.MaxExtensionNameLength
                && System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z][A-Za-z0-9 ]*$")
                    ? name
                    : template.ExtensionName,
            Brief = Text(appJson, "brief"),
            Description = Text(appJson, "description"),
            Publisher = Text(appJson, "publisher") is { Length: > 0 } publisher ? publisher : template.Publisher,
            ApplicationVersion = Text(appJson, "application") is { Length: > 0 } application ? application : template.ApplicationVersion,
            RuntimeVersion = Text(appJson, "runtime") is { Length: > 0 } runtime ? runtime : template.RuntimeVersion,
            IdRangeFrom = from > 0 ? from : template.IdRangeFrom,
            IdRangeTo = to > 0 ? to : template.IdRangeTo,
            Dependencies = dependencies,
        };

        static string Text(JsonObject o, string name) =>
            o[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : string.Empty;
    }

    /// <summary>
    /// The moved extension that already stands in for the template's extension
    /// <paramref name="extension"/>, if any (#1826): it goes into the same folder,
    /// has the same app id, or has the same name and publisher. The template's
    /// copy is then left out rather than blocking the migration, since the moved
    /// one is the customer's real version of it.
    ///
    /// <para>A folder match counts only for a folder the source itself uses: one the
    /// Admin typed on the preview (#1830) is a choice of name, not a sign that it is
    /// the same app, so it still clashes and says so. A template extension with no
    /// id is never stood in for, since nothing could point its dependants elsewhere.</para>
    /// </summary>
    private static MigrationExtension? StandIn(WorkspaceExtensionIdentity extension, IReadOnlyList<MigrationExtension> moved) =>
        extension.Id == Guid.Empty ? null
        : moved.FirstOrDefault(m => m.Folder.Equals(extension.Folder, StringComparison.OrdinalIgnoreCase) && !m.IsRenamed)
        ?? moved.FirstOrDefault(m =>
            (extension.Id != Guid.Empty && Guid.TryParse(m.Id, out var id) && id == extension.Id)
            || (m.Name.Trim().Equals(extension.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                && m.Publisher.Trim().Equals(extension.Publisher.Trim(), StringComparison.OrdinalIgnoreCase)));

    private static bool IsAppJson(string path) =>
        path.EndsWith("/" + AppJsonManifestParser.FileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Points a kept template extension's dependencies on a left-out template
    /// extension at the moved extension that took its place, so the workspace
    /// still compiles. Left as it was when it does not parse.
    /// </summary>
    private static byte[] RepointDependencies(byte[] content, IReadOnlyDictionary<Guid, MigrationExtension> standIns)
    {
        if (MigrationAppJson.Parse(Encoding.UTF8.GetString(content)) is not { } json
            || json["dependencies"] is not JsonArray dependencies)
        {
            return content;
        }
        var changed = false;
        foreach (var dependency in dependencies.OfType<JsonObject>())
        {
            if (dependency["id"] is not JsonValue value || !value.TryGetValue<string>(out var raw)
                || !Guid.TryParse(raw, out var id) || !standIns.TryGetValue(id, out var moved))
            {
                continue;
            }
            dependency["id"] = moved.Id;
            dependency["name"] = moved.Name;
            dependency["publisher"] = moved.Publisher;
            // The version stays the template's minimum: the moved app may carry
            // none, and any version of it satisfies the lowest one.
            changed = true;
        }
        return changed ? Encoding.UTF8.GetBytes(WorkspaceZipBuilder.WriteJson(json) + "\n") : content;
    }

    // ===== The template =====

    /// <summary>
    /// The template as generated for one plan: its files by path below the
    /// workspace folder, and what was read back from them. A preview keeps it on
    /// <see cref="MigrationTarget.Template"/> so the run lays out exactly what was
    /// previewed (#1706). Read-only once made: a migration only reads it.
    /// </summary>
    internal sealed record MigrationTemplate(
        IReadOnlyDictionary<string, byte[]> Files,
        IReadOnlyList<string> Directories,
        IReadOnlyList<WorkspaceExtensionIdentity> Extensions,
        ProjectPlan Plan,
        string? CodeWorkspaceFile,
        JsonObject AppJson,
        string? AppJsonFolder);

    /// <summary>
    /// Generates the template for <paramref name="plan"/> and reads the result
    /// back: its files by path below the workspace folder, the extensions it
    /// recorded, and the first extension's <c>app.json</c> as the one every
    /// moved extension's is rebuilt on.
    /// </summary>
    /// <exception cref="PlanValidationException">The template can no longer be generated (it was deleted, say).</exception>
    internal async Task<MigrationTemplate> GenerateTemplateAsync(MigrationTarget target, CancellationToken ct)
    {
        if (target.ExtensionPlan is not { } extensionPlan) return await GenerateTemplateAsync(target.Plan, ct);

        // A shared extension is laid out the way New Extension lays one out (#1875):
        // one folder that is the repository's root, with no workspace file.
        var (files, directories) = await ReadArchiveAsync(await _generation.GenerateExtensionAsync(extensionPlan, ct: ct), ct);
        var appJson = files.TryGetValue(AppJsonManifestParser.FileName, out var bytes)
            ? MigrationAppJson.Parse(Encoding.UTF8.GetString(bytes)) ?? new JsonObject()
            : new JsonObject();
        return new MigrationTemplate(files, directories, [], target.Plan, null, appJson, string.Empty);
    }

    /// <inheritdoc cref="GenerateTemplateAsync(MigrationTarget, CancellationToken)"/>
    internal async Task<MigrationTemplate> GenerateTemplateAsync(ProjectPlan plan, CancellationToken ct)
    {
        var (files, directories) = await ReadArchiveAsync(await _generation.GenerateWorkspaceAsync(plan, ct), ct);
        if (!files.TryGetValue(WorkspaceConfigService.FileName, out var toml))
        {
            throw new InvalidOperationException("The generated workspace has no workspace.aldt.toml.");
        }
        var config = await _config.ParseAsync(Encoding.UTF8.GetString(toml), ct);
        var first = config.Extensions.FirstOrDefault();
        var appJson = first is not null && files.TryGetValue($"{first.Folder}/{AppJsonManifestParser.FileName}", out var bytes)
            ? MigrationAppJson.Parse(Encoding.UTF8.GetString(bytes)) ?? new JsonObject()
            : new JsonObject();
        return new MigrationTemplate(files, directories, config.Extensions, config.Workspace ?? plan, config.CodeWorkspaceFileName, appJson, first?.Folder);
    }

    /// <summary>
    /// A generated archive's files and folders by path below the one folder every
    /// entry sits under (named after the customer, or the extension).
    /// </summary>
    private static async Task<(Dictionary<string, byte[]> Files, List<string> Directories)> ReadArchiveAsync(
        GeneratedArchive archive, CancellationToken ct)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var directories = new List<string>();
        await using (archive.Stream)
        {
            archive.Stream.Position = 0;
            using var zip = new ZipArchive(archive.Stream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in zip.Entries)
            {
                var slash = entry.FullName.IndexOf('/');
                if (slash < 0) continue;
                var path = entry.FullName[(slash + 1)..];
                if (path.Length == 0) continue;
                if (path.EndsWith('/'))
                {
                    directories.Add(path.TrimEnd('/'));
                    continue;
                }
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                files[path] = buffer.ToArray();
            }
        }
        return (files, directories);
    }

    private async Task WriteWorkspaceFilesAsync(
        string destination,
        MigrationTemplate template,
        MigrationTarget target,
        IReadOnlyCollection<string> dropped,
        IReadOnlyList<string> migratedFolders,
        IReadOnlyList<WorkspaceExtensionIdentity> identities,
        CancellationToken ct)
    {
        if (template.CodeWorkspaceFile is { } codeWorkspace && template.Files.TryGetValue(codeWorkspace, out var bytes))
        {
            var json = Encoding.UTF8.GetString(bytes);
            var rewritten = WorkspaceZipBuilder.ReplaceExtensionFolders(json, dropped, migratedFolders.Order(StringComparer.OrdinalIgnoreCase).ToList());
            await File.WriteAllTextAsync(Path.Combine(destination, codeWorkspace), rewritten ?? json, ct);
        }

        // A module whose extension a moved one stood in for is not in the workspace.
        var droppedModules = template.Extensions
            .Where(e => e.Kind == WorkspaceExtensionIdentity.ModuleKind && e.Key is not null && dropped.Contains(e.Folder, StringComparer.OrdinalIgnoreCase))
            .Select(e => e.Key!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = target.AddTemplateExtensions
            ? template.Plan with { SelectedModuleKeys = template.Plan.SelectedModuleKeys.Where(k => !droppedModules.Contains(k)).ToList() }
            : template.Plan with { SelectedExtensionPaths = [], SelectedModuleKeys = [] };
        await File.WriteAllTextAsync(
            Path.Combine(destination, WorkspaceConfigService.FileName),
            _config.BuildWorkspace(plan, identities, template.CodeWorkspaceFile),
            ct);
    }

    private static WorkspaceExtensionIdentity Identity(MigrationExtension extension, JsonObject appJson, string? commit)
    {
        var (from, to) = FirstRange(appJson);
        return new WorkspaceExtensionIdentity(
            Kind: WorkspaceExtensionIdentity.MigratedKind,
            Key: null,
            Id: Guid.TryParse(extension.Id, out var id) ? id : Guid.Empty,
            Name: extension.Name,
            Folder: extension.Folder,
            Publisher: extension.Publisher,
            IdRangeFrom: from,
            IdRangeTo: to,
            SourceRepository: extension.SourcePath.Length == 0 ? extension.RepositoryName : $"{extension.RepositoryName}/{extension.SourcePath}",
            SourceCommit: commit);
    }

    private static (int From, int To) FirstRange(JsonObject appJson)
    {
        JsonNode? range = null;
        foreach (var (key, value) in appJson)
        {
            if (key.Equals("idRanges", StringComparison.OrdinalIgnoreCase) && value is JsonArray ranges && ranges.Count > 0) range = ranges[0];
            else if (key.Equals("idRange", StringComparison.OrdinalIgnoreCase) && value is JsonObject) range ??= value;
        }
        return range is JsonObject r ? (Int(r, "from"), Int(r, "to")) : (0, 0);

        static int Int(JsonObject o, string name) =>
            o[name] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
    }

    // ===== The sources =====

    /// <summary>
    /// Copies an extension's folder, skipping links, <c>.git</c> and any
    /// <c>.alpackages</c>, and the folders of extensions nested inside it, which
    /// get folders of their own.
    /// </summary>
    /// <param name="asRepositoryRoot">The copy becomes the repository itself, so its top level is filtered like a repository's even when it sat in a subfolder.</param>
    private static void CopyExtension(string from, string to, string sourcePath, IReadOnlyList<string> nested, bool asRepositoryRoot = false)
    {
        var stack = new Stack<(string From, string To, string Relative)>();
        stack.Push((from, to, sourcePath));
        while (stack.Count > 0)
        {
            var (dir, target, relative) = stack.Pop();
            Directory.CreateDirectory(target);
            var top = asRepositoryRoot ? dir == from : relative.Length == 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", NoLinks))
            {
                if (top && IsRepositoryLevel(Path.GetFileName(file), isFolder: false)) continue;
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", NoLinks))
            {
                var name = Path.GetFileName(sub);
                if (IsTooling(name)) continue;
                if (top && IsRepositoryLevel(name, isFolder: true)) continue;
                var subRelative = Join(relative, name);
                if (nested.Contains(subRelative, StringComparer.Ordinal)) continue;
                stack.Push((sub, Path.Combine(target, name), subRelative));
            }
        }
    }

    /// <summary>
    /// What in <paramref name="source"/> is outside every extension folder,
    /// as whole folders where nothing inside them moves.
    /// </summary>
    private static IEnumerable<MigrationLeftBehind> OutsideExtensions(ClonedSource source, IReadOnlyList<string> extensionPaths, MigrationTemplate template)
    {
        if (extensionPaths.Contains(string.Empty))
        {
            // The repository is the extension; only its repository-level files stay behind.
            foreach (var file in Directory.EnumerateFiles(source.Directory, "*", NoLinks))
            {
                var name = Path.GetFileName(file);
                if (IsRepositoryLevel(name, isFolder: false)) yield return new MigrationLeftBehind(source.RepositoryName, name, ReasonFor(name, template), 1);
            }
            foreach (var sub in Directory.EnumerateDirectories(source.Directory, "*", NoLinks))
            {
                var name = Path.GetFileName(sub);
                if (!IsRepositoryLevel(name, isFolder: true)) continue;
                var count = Directory.EnumerateFiles(sub, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }).Count();
                if (count > 0) yield return new MigrationLeftBehind(source.RepositoryName, name + "/", ReasonFor(name + "/", template), count);
            }
            yield break;
        }

        var stack = new Stack<(string Dir, string Relative)>();
        stack.Push((source.Directory, string.Empty));
        while (stack.Count > 0)
        {
            var (dir, relative) = stack.Pop();
            foreach (var file in Directory.EnumerateFiles(dir, "*", NoLinks))
            {
                var path = Join(relative, Path.GetFileName(file));
                yield return new MigrationLeftBehind(source.RepositoryName, path, ReasonFor(path, template), 1);
            }
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", NoLinks))
            {
                var name = Path.GetFileName(sub);
                if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals(".alpackages", StringComparison.OrdinalIgnoreCase)) continue;
                var subRelative = Join(relative, name);
                if (extensionPaths.Contains(subRelative, StringComparer.Ordinal)) continue;
                if (extensionPaths.Any(p => IsBelow(p, subRelative)))
                {
                    stack.Push((sub, subRelative));
                    continue;
                }
                var count = Directory.EnumerateFiles(sub, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }).Count();
                if (count == 0) continue;
                yield return new MigrationLeftBehind(source.RepositoryName, subRelative + "/", ReasonFor(subRelative + "/", template), count);
            }
        }
    }

    private static MigrationLeftBehindReason ReasonFor(string path, MigrationTemplate template)
    {
        var replaced = path.EndsWith('/')
            ? template.Files.Keys.Any(f => f.StartsWith(path, StringComparison.OrdinalIgnoreCase))
            : template.Files.ContainsKey(path)
              || template.Files.Keys.Any(f => f.Equals(path, StringComparison.OrdinalIgnoreCase))
              || (path.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase) && template.CodeWorkspaceFile is not null);
        return replaced ? MigrationLeftBehindReason.ReplacedByTemplate : MigrationLeftBehindReason.NotInExtension;
    }

    /// <summary>
    /// Removes what the template's <c>.gitignore</c> ignores inside the moved
    /// extensions, as git itself decides it, so the preview and the push agree.
    /// </summary>
    private async Task<IReadOnlyList<MigrationLeftBehind>> RemoveIgnoredAsync(
        string destination, IReadOnlyList<MigrationExtension> extensions, List<MigrationFinding> findings, CancellationToken ct)
    {
        var git = RepositoryMigrationPreviewer.GitPath();
        var gitDir = Path.Combine(destination, ".git");
        try
        {
            var init = await _processes.RunAsync(new ProcessRunRequest(git, ["init", "--quiet", destination], destination, null, GitTimeout), ct);
            if (!init.Succeeded) throw new InvalidOperationException($"git init failed with exit code {init.ExitCode}.");
            var listed = await _processes.RunAsync(new ProcessRunRequest(git,
                ["-C", destination, "ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"], destination, null, GitTimeout), ct);
            if (!listed.Succeeded) throw new InvalidOperationException($"git ls-files failed with exit code {listed.ExitCode}.");

            var byFolder = extensions.ToDictionary(e => e.Folder, StringComparer.OrdinalIgnoreCase);
            var result = new List<MigrationLeftBehind>();
            foreach (var path in listed.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var slash = path.IndexOf('/');
                if (slash <= 0 || !byFolder.TryGetValue(path[..slash], out var extension)) continue;
                if (path[(slash + 1)..].Length == 0)
                {
                    // The .gitignore ignores the extension's own folder name (a
                    // folder called CRONUS.app, say): deleting it would drop the
                    // whole extension while everything else says it moves.
                    findings.Add(new MigrationFinding(MigrationFindingSeverity.Blocking, extension.RepositoryName,
                        $"The template's .gitignore ignores the folder name \"{extension.Folder}\", so the extension would not reach GitHub. Click its folder name to rename it."));
                    continue;
                }
                var full = Under(destination, path.TrimEnd('/'));
                var count = 1;
                if (Directory.Exists(full))
                {
                    count = Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Count();
                    Directory.Delete(full, recursive: true);
                }
                else if (File.Exists(full))
                {
                    File.Delete(full);
                }
                else
                {
                    continue;
                }
                var inSource = Join(extension.SourcePath, path[(slash + 1)..]);
                result.Add(new MigrationLeftBehind(extension.RepositoryName, inSource, MigrationLeftBehindReason.IgnoredByGitignore, count));
            }
            return result;
        }
        finally
        {
            if (Directory.Exists(gitDir)) DeleteTree(gitDir);
        }
    }

    /// <summary>
    /// <see cref="RemoveIgnoredAsync"/> for a shared extension at the repository's
    /// root (#1875): everything the template's <c>.gitignore</c> ignores goes. The files
    /// the template itself wrote are kept at the root and, in a dot-folder, removed
    /// without being reported, since they never came from the source.
    /// </summary>
    private async Task<IReadOnlyList<MigrationLeftBehind>> RemoveIgnoredAtRootAsync(
        string destination, MigrationExtension extension, IReadOnlyCollection<string> templateRootFiles, CancellationToken ct)
    {
        var git = RepositoryMigrationPreviewer.GitPath();
        var gitDir = Path.Combine(destination, ".git");
        try
        {
            var init = await _processes.RunAsync(new ProcessRunRequest(git, ["init", "--quiet", destination], destination, null, GitTimeout), ct);
            if (!init.Succeeded) throw new InvalidOperationException($"git init failed with exit code {init.ExitCode}.");
            var listed = await _processes.RunAsync(new ProcessRunRequest(git,
                ["-C", destination, "ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"], destination, null, GitTimeout), ct);
            if (!listed.Succeeded) throw new InvalidOperationException($"git ls-files failed with exit code {listed.ExitCode}.");

            var result = new List<MigrationLeftBehind>();
            foreach (var path in listed.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = path.TrimEnd('/');
                if (trimmed.Length == 0) continue;
                var fromTemplate = templateRootFiles.Contains(trimmed, StringComparer.OrdinalIgnoreCase);
                if (fromTemplate && !trimmed.Contains('/')) continue;
                var full = Under(destination, trimmed);
                var count = 1;
                if (Directory.Exists(full))
                {
                    count = Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Count();
                    Directory.Delete(full, recursive: true);
                }
                else if (File.Exists(full))
                {
                    File.Delete(full);
                }
                else
                {
                    continue;
                }
                if (!fromTemplate)
                {
                    result.Add(new MigrationLeftBehind(extension.RepositoryName, Join(extension.SourcePath, path), MigrationLeftBehindReason.IgnoredByGitignore, count));
                }
            }
            return result;
        }
        finally
        {
            if (Directory.Exists(gitDir)) DeleteTree(gitDir);
        }
    }

    // ===== Helpers =====

    /// <summary>
    /// Files that belong to a repository rather than to the extension at its
    /// root: its build pipelines, its workspace file and its ignore list. The
    /// template brings its own, so a root extension leaves these behind.
    /// </summary>
    private static bool IsRepositoryLevel(string name, bool isFolder) => isFolder
        ? name.Equals(".azuredevops", StringComparison.OrdinalIgnoreCase)
          || name.Equals(".pipelines", StringComparison.OrdinalIgnoreCase)
          || name.Equals(".github", StringComparison.OrdinalIgnoreCase)
        : name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)
          || name.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)
          || (name.StartsWith("azure-pipelines", StringComparison.OrdinalIgnoreCase)
              && (name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)));

    private static bool IsTooling(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals(".alpackages", StringComparison.OrdinalIgnoreCase);

    private static bool IsBelow(string path, string folder) =>
        folder.Length == 0 ? path.Length > 0 : path.StartsWith(folder + "/", StringComparison.Ordinal);

    private static bool InFolders(string path, IReadOnlyCollection<string> folders) =>
        folders.Any(f => path.Equals(f, StringComparison.OrdinalIgnoreCase) || path.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase));

    private static string Join(string relative, string name) => relative.Length == 0 ? name : $"{relative}/{name}";

    /// <summary>A path below <paramref name="root"/>, refusing one that would land outside it.</summary>
    /// <summary>
    /// The template's <c>app.json</c> as it would read from <paramref name="extensionDir"/>:
    /// its logo points at the workspace's asset from the template's own extension
    /// folder, so it is re-aimed from wherever this extension sits.
    /// </summary>
    private static JsonObject TemplateAppJsonFor(MigrationTemplate template, string destination, string extensionDir)
    {
        if (template.AppJsonFolder is null
            || template.AppJson["logo"] is not JsonValue logo
            || !logo.TryGetValue<string>(out var path)
            || string.IsNullOrWhiteSpace(path))
        {
            return template.AppJson;
        }
        var target = Path.GetFullPath(Path.Combine(destination, template.AppJsonFolder, path));
        var copy = (JsonObject)template.AppJson.DeepClone();
        copy["logo"] = Path.GetRelativePath(extensionDir, target).Replace(Path.DirectorySeparatorChar, '/');
        return copy;
    }

    /// <summary>
    /// Whether <paramref name="relative"/>, read from <paramref name="extensionDir"/>,
    /// names a file that made it into the new workspace. A source's logo often sits
    /// beside its extensions in the old repository, which is left behind.
    /// </summary>
    private static bool FileInWorkspace(string destination, string extensionDir, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(extensionDir, relative.Replace('\\', '/')));
        var prefix = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.Ordinal) && File.Exists(full);
    }

    private static string Under(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The path {relative} is outside the workspace.");
        }
        return full;
    }

    private static void Write(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    /// <summary>Deletes a folder git wrote, whose object files are read-only on some systems.</summary>
    private static void DeleteTree(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(dir, recursive: true);
    }
}
