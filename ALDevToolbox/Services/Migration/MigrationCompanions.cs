using System.Text.RegularExpressions;
using ALDevToolbox.Services.GitHub;

namespace ALDevToolbox.Services.Migration;

/// <summary>
/// A chosen repository with no extension in it, such as a C# service kept next
/// to a customer's extensions, as a preview reports it (#1827). It does not go
/// into the templated repository; the run can give it a plain repository of its own.
/// </summary>
/// <param name="RepositoryId">Azure DevOps's id for the repository, which the page names it by.</param>
/// <param name="FileCount">How many files its own repository would hold, <c>ARCHIVE.md</c> included.</param>
/// <param name="LeftBehind">Its Azure DevOps pipeline files, which stay behind as they do for extensions.</param>
public sealed record MigrationCompanion(
    string RepositoryId,
    string RepositoryName,
    int FileCount,
    IReadOnlyList<MigrationLeftBehind> LeftBehind);

/// <summary>A companion repository the Admin asked for: which source, and the new repository's name.</summary>
public sealed record MigrationCompanionRequest(string SourceRepositoryId, string RepositoryName);

/// <summary>A companion repository a run created.</summary>
public sealed record MigrationCompanionOutcome(string SourceRepositoryName, string RepositoryFullName, string RepositoryUrl);

/// <summary>
/// Lays out the repositories a migration moves on their own rather than into the
/// templated repository (#1827): everything on the default branch as it is, less the
/// Azure DevOps pipeline files, plus an <c>ARCHIVE.md</c> pointing back at the
/// source. No template, <c>.gitignore</c> or <c>app.json</c> rules apply: it is
/// not AL code. Pure over the file system, like <see cref="MigrationSourceAnalyzer"/>.
/// </summary>
public static class MigrationCompanions
{
    private static readonly EnumerationOptions NoLinks = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    private static readonly Regex WordBreak = new("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.Compiled);

    /// <summary>
    /// The name suggested for a companion of the repository called
    /// <paramref name="repositoryName"/>: the source's name in kebab case after
    /// the new repository's, so the customer's repositories sort together
    /// (<c>abj-core</c>, <c>abj-core-ridder-sync-service</c>). A source already
    /// named with that prefix keeps its own name, and one with no usable
    /// characters becomes <c>{main}-companion</c>.
    /// </summary>
    public static string SuggestName(string? repositoryName, string? sourceName)
    {
        var main = (repositoryName ?? string.Empty).Trim();
        // "RidderSyncService" is three words, not one.
        var source = GitHubWorkspaceRepositoryService.SuggestName(WordBreak.Replace(sourceName ?? string.Empty, " "));
        if (main.Length == 0) return source;
        // Never the main repository's own name: that one is about to be taken.
        if (source.Length == 0) source = "companion";
        var name = source.StartsWith(main + "-", StringComparison.OrdinalIgnoreCase) ? source : $"{main}-{source}";
        return name.Length <= GitHubWorkspaceRepositoryService.MaxNameLength
            ? name
            : name[..GitHubWorkspaceRepositoryService.MaxNameLength].TrimEnd('-');
    }

    /// <summary>What a companion repository for <paramref name="source"/> would hold and leave behind.</summary>
    public static MigrationCompanion Read(string repositoryId, ClonedSource source)
    {
        var moved = 0;
        var leftBehind = new List<MigrationLeftBehind>();
        foreach (var (relative, isFolder, count) in Walk(source.Directory))
        {
            if (isFolder) leftBehind.Add(new MigrationLeftBehind(source.RepositoryName, relative + "/", MigrationLeftBehindReason.AzureDevOpsPipeline, count));
            else if (count == 0) leftBehind.Add(new MigrationLeftBehind(source.RepositoryName, relative, MigrationLeftBehindReason.AzureDevOpsPipeline, 1));
            else if (count < 0) leftBehind.Add(new MigrationLeftBehind(source.RepositoryName, relative, MigrationLeftBehindReason.Link, 1));
            else if (!relative.Equals(MigrationWorkspaceBuilder.ArchiveFile, StringComparison.OrdinalIgnoreCase)) moved++;
        }
        return new MigrationCompanion(repositoryId, source.RepositoryName, moved + 1, leftBehind);
    }

    /// <summary>
    /// What a plain copy of <paramref name="source"/> would quietly lose: a
    /// submodule moves as an empty folder, and a Git LFS file as its small pointer
    /// rather than its content, since the copy carries no Git metadata.
    /// </summary>
    public static IReadOnlyList<MigrationFinding> Warnings(ClonedSource source)
    {
        var findings = new List<MigrationFinding>();
        if (File.Exists(Path.Combine(source.Directory, ".gitmodules")))
        {
            findings.Add(new MigrationFinding(MigrationFindingSeverity.Warning, source.RepositoryName,
                $"{source.RepositoryName} uses Git submodules. They are not copied; add them to the new repository yourself."));
        }
        var attributes = Path.Combine(source.Directory, ".gitattributes");
        if (File.Exists(attributes) && File.ReadLines(attributes).Any(l => l.Contains("filter=lfs", StringComparison.Ordinal)))
        {
            findings.Add(new MigrationFinding(MigrationFindingSeverity.Warning, source.RepositoryName,
                $"{source.RepositoryName} stores some files in Git LFS. Those files are copied as LFS pointers, not their content; push them to the new repository yourself."));
        }
        return findings;
    }

    /// <summary>
    /// Copies <paramref name="source"/> into the empty folder <paramref name="destination"/>
    /// as its own repository will hold it, and writes its <c>ARCHIVE.md</c>.
    /// </summary>
    public static void Copy(
        ClonedSource source, string destination, DateTime movedOn, AzureDevOpsProject? project, IReadOnlyDictionary<string, string> commits)
    {
        Directory.CreateDirectory(destination);
        foreach (var (relative, isFolder, count) in Walk(source.Directory))
        {
            if (isFolder || count <= 0) continue;
            var to = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(Path.Combine(source.Directory, relative), to);
        }
        // The source's own ARCHIVE.md, in any spelling, gives way: this one says
        // where the history went.
        foreach (var own in Directory.EnumerateFiles(destination, "*", NoLinks)
                     .Where(f => Path.GetFileName(f).Equals(MigrationWorkspaceBuilder.ArchiveFile, StringComparison.OrdinalIgnoreCase)))
        {
            File.Delete(own);
        }
        File.WriteAllText(
            Path.Combine(destination, MigrationWorkspaceBuilder.ArchiveFile),
            MigrationWorkspaceBuilder.ArchiveText(movedOn, project, [source], commits));
    }

    /// <summary>
    /// Every file below <paramref name="root"/> outside <c>.git</c>, without
    /// following links: a file that moves has a count of 1, a root pipeline file
    /// that stays behind 0, a link (never followed, so nothing outside the clone
    /// is copied) -1, and a pipeline folder that stays behind is one entry
    /// with its file count.
    /// </summary>
    private static IEnumerable<(string Relative, bool IsFolder, int Count)> Walk(string root)
    {
        var stack = new Stack<(string Dir, string Relative)>();
        stack.Push((root, string.Empty));
        while (stack.Count > 0)
        {
            var (dir, relative) = stack.Pop();
            foreach (var link in Directory.EnumerateFileSystemEntries(dir).Where(IsLink).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(link);
                yield return (relative.Length == 0 ? name : $"{relative}/{name}", false, -1);
            }
            foreach (var file in Directory.EnumerateFiles(dir, "*", NoLinks).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                var path = relative.Length == 0 ? name : $"{relative}/{name}";
                var stays = relative.Length == 0 && IsPipelineFile(name);
                yield return (path, false, stays ? 0 : 1);
            }
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", NoLinks).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(sub);
                if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                var path = relative.Length == 0 ? name : $"{relative}/{name}";
                if (relative.Length == 0 && IsPipelineFolder(name))
                {
                    var count = Directory.EnumerateFiles(sub, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true,
                    }).Count();
                    if (count > 0) yield return (path, true, count);
                    continue;
                }
                stack.Push((sub, path));
            }
        }
    }

    private static bool IsLink(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Azure DevOps pipelines stay behind (decided on #1698); a companion keeps
    // everything else, its own .gitignore and any .github folder included.
    private static bool IsPipelineFolder(string name) =>
        name.Equals(".azuredevops", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".pipelines", StringComparison.OrdinalIgnoreCase);

    private static bool IsPipelineFile(string name) =>
        name.StartsWith("azure-pipelines", StringComparison.OrdinalIgnoreCase)
        && (name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase));
}
