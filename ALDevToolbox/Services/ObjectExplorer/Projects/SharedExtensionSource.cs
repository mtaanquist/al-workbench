using System.IO.Compression;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// Packs a shared extension's folder into the zip a build keeps beside its <c>.app</c>, and
/// unpacks it again for New Workspace to copy into a customer's repository (#1921). What is
/// left out is what a build or an editor produces rather than what someone wrote: symbol
/// packages, compiled apps, caches and other apps' folders nested inside this one. See
/// <c>.design/shared-extensions.md</c>, "Copying them into a new workspace".
/// </summary>
public static class SharedExtensionSource
{
    /// <summary>The most files one copy may hold.</summary>
    public const int MaxFiles = 5000;

    /// <summary>The most bytes the copied files may add up to, before compression.</summary>
    public const long MaxTotalBytes = 50L * 1024 * 1024;

    /// <summary>
    /// Repository furniture left out when the app sits at the repository root: CI set-up and
    /// the workspace file belong to the shared extension's repository, not to a customer's.
    /// </summary>
    private static readonly HashSet<string> RootOnlySkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".github", ".AL-Go", ".azuredevops", ".devcontainer",
    };

    /// <summary>Folder names that say nothing about the app, so a copy is named after the app instead.</summary>
    private static readonly HashSet<string> GenericFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "apps", "src", "source", "extension", "main", "base",
    };

    /// <summary>
    /// Folders never copied, at any depth, matched without regard to case. <c>.vscode</c> is
    /// among them because its launch and settings files name the shared extension's own
    /// environments and tenants, which have no place in a customer's workspace.
    /// </summary>
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".alpackages", ".alcache", ".snapshots", ".output", ".vs", ".vscode", "bin", "obj", "node_modules",
    };

    /// <summary>
    /// The folder a copy is written to in a new workspace: the last part of the folder the
    /// app had in its own repository, or the app's name in PascalCase when it sat at the root
    /// or in a folder whose name says nothing about it (<c>App</c>, <c>src</c>).
    /// </summary>
    public static string FolderName(string folder, string appName)
    {
        var last = folder.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return string.IsNullOrWhiteSpace(last) || GenericFolderNames.Contains(last) ? AppFolderName(appName) : last;
    }

    /// <summary>
    /// The app's name in PascalCase, the folder name a copy falls back to. A name with no
    /// letters or digits gives a fixed name, so the copy never lands in the workspace root.
    /// </summary>
    public static string AppFolderName(string appName)
    {
        var name = Generation.CustomerNaming.Apply(appName, Domain.ValueObjects.NamingStyle.PascalCase);
        return string.IsNullOrEmpty(name) ? "SharedExtension" : name;
    }

    /// <summary>
    /// Zips <paramref name="appDir"/>, paths relative to it with forward slashes. Returns
    /// null and a reason in words when the folder is larger than the limits allow.
    /// </summary>
    /// <param name="appDir">The folder holding the app's <c>app.json</c>.</param>
    /// <param name="otherAppDirs">
    /// The build's other app folders. One nested inside <paramref name="appDir"/> is its own
    /// extension and is left out, and so is any other subfolder holding an <c>app.json</c>
    /// (a test app beside the code, which the build skips).
    /// </param>
    /// <param name="atRepositoryRoot">The app sits at its repository's root, so the repository's own furniture is left out too.</param>
    public static (byte[]? Zip, string? Refusal) Capture(string appDir, IEnumerable<string> otherAppDirs, bool atRepositoryRoot = false)
    {
        var root = Path.GetFullPath(appDir);
        var nested = otherAppDirs
            .Select(Path.GetFullPath)
            .Where(d => !string.Equals(d, root, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        var files = new List<(string Full, string Relative)>();
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal))
            {
                var info = new FileInfo(file);
                // A link may point anywhere on the build machine; only real files are copied.
                if (info.LinkTarget is not null) continue;
                if (info.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) continue;
                if (dir == root && atRepositoryRoot && info.Name.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)) continue;
                files.Add((file, Path.GetRelativePath(root, file).Replace('\\', '/')));
                total += info.Length;
                if (files.Count > MaxFiles)
                    return (null, $"it has more than {MaxFiles} files");
                if (total > MaxTotalBytes)
                    return (null, $"its files add up to more than {MaxTotalBytes / (1024 * 1024)} MB");
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var info = new DirectoryInfo(sub);
                if (info.LinkTarget is not null || SkippedFolders.Contains(info.Name) || nested.Contains(Path.GetFullPath(sub))) continue;
                if (dir == root && atRepositoryRoot && RootOnlySkippedFolders.Contains(info.Name)) continue;
                if (File.Exists(Path.Combine(sub, "app.json"))) continue;
                pending.Push(sub);
            }
        }

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (full, relative) in files.OrderBy(f => f.Relative, StringComparer.Ordinal))
            {
                zip.CreateEntryFromFile(full, relative, CompressionLevel.Optimal);
            }
        }
        return (stream.ToArray(), null);
    }

    /// <summary>
    /// The files in a zip <see cref="Capture"/> made, in path order. Throws
    /// <see cref="InvalidDataException"/> for an entry that would land outside the folder
    /// or for a zip past the limits, which a capture never writes.
    /// </summary>
    public static IReadOnlyList<SharedExtensionFile> Read(byte[] zip)
    {
        var files = new List<SharedExtensionFile>();
        long total = 0;
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var path = entry.FullName.Replace('\\', '/');
            if (path.StartsWith('/') || path.Split('/').Any(s => s is ".." or "") || path.Contains(':'))
                throw new InvalidDataException($"The stored source holds an entry outside its folder: {entry.FullName}.");
            total += entry.Length;
            if (files.Count >= MaxFiles || total > MaxTotalBytes)
                throw new InvalidDataException("The stored source is larger than a copy may be.");
            using var source = entry.Open();
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            files.Add(new SharedExtensionFile(path, buffer.ToArray()));
        }
        return files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
    }
}

/// <summary>One file of a shared extension's stored source, its path relative to the app's folder.</summary>
public sealed record SharedExtensionFile(string Path, byte[] Content);
