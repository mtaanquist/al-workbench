using System.Text.RegularExpressions;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// Lets a report or report extension whose layout path differs from the file on disk
/// only in letter case compile in the build as it does on a developer's Windows
/// machine. <c>alc</c> checks each layout path with the file system it runs on, and
/// the build runs on Linux, where <c>./src/reports/Layouts/X.docx</c> does not find
/// <c>src/reports/layouts/X.docx</c>; the compile then fails with AL0709 although the
/// repository is fine everywhere else.
///
/// <para>The fix is made in the build's own copy of the repository only: the file is
/// copied to the path the code names, so the compiler finds it, and each copy is
/// reported so the team can make the two agree. Nothing is pushed back. A path that
/// matches more than one file ignoring case, or none, or that points outside the
/// extension's folder, is left alone and the compiler reports it as before.</para>
/// </summary>
internal static class LayoutPathCaseRepair
{
    // The layout properties that name a file: a rendering section's LayoutFile and the
    // older RDLCLayout / WordLayout / ExcelLayout. AL property names ignore case.
    private static readonly Regex LayoutProperty = new(
        @"\b(?:LayoutFile|RDLCLayout|WordLayout|ExcelLayout)\s*=\s*'(?<path>[^'\r\n]+)'",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly EnumerationOptions AlFiles = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        MatchCasing = MatchCasing.CaseInsensitive,
    };

    private static readonly EnumerationOptions OneLevel = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
    };

    /// <summary>
    /// Copies each layout file the code under <paramref name="projectDir"/> names with
    /// the wrong letter case to the path it names, and returns one line per copy for
    /// the build log, with paths relative to <paramref name="projectDir"/>. Never
    /// throws: a path it cannot repair is left for the compiler to report.
    /// </summary>
    public static IReadOnlyList<string> Repair(string projectDir)
    {
        var root = Path.GetFullPath(projectDir);
        var lines = new List<string>();
        try
        {
            // Every lookup runs before any copy, so a copy cannot make a later
            // lookup ambiguous (one report naming Layouts/, another LAYOUTS/).
            var repairs = new List<(string Target, string Actual)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var alFile in OwnAlFiles(root))
            {
                string text;
                try
                {
                    text = File.ReadAllText(alFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (Match m in LayoutProperty.Matches(text))
                {
                    var target = Resolve(root, m.Groups["path"].Value.Trim());
                    if (target is null || !seen.Add(target) || File.Exists(target) || Directory.Exists(target)) continue;
                    if (FindIgnoringCase(root, target) is { } actual) repairs.Add((target, actual));
                }
            }
            foreach (var (target, actual) in repairs)
            {
                try
                {
                    if (File.Exists(target)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(actual, target);
                    lines.Add($"The layout path {Relative(root, target)} differs from the file {Relative(root, actual)} only in letter case. "
                        + "Windows ignores the difference but this build does not, so it used that file. Make the two agree to remove this note.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A segment that exists as a file, or a folder the build cannot
                    // write: the compiler reports the path as it always has.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
        {
            // Best-effort by design; whatever was not repaired is the compiler's to report.
        }
        return lines;
    }

    /// <summary>
    /// The <c>.al</c> files of the extension at <paramref name="root"/>, leaving out any
    /// extension nested inside it, whose layout paths are relative to its own folder.
    /// </summary>
    private static IEnumerable<string> OwnAlFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(dir, "*.al", AlFiles)) yield return file;
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", OneLevel))
            {
                if (!File.Exists(Path.Combine(sub, "app.json"))) pending.Push(sub);
            }
        }
    }

    /// <summary>The full path <paramref name="named"/> points at inside <paramref name="root"/>, or null when it leaves it.</summary>
    private static string? Resolve(string root, string named)
    {
        var relative = named.Replace('\\', '/');
        if (Path.IsPathRooted(relative)) return null;
        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(root, relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.Ordinal) ? full : null;
    }

    /// <summary>
    /// Walks from <paramref name="root"/> to <paramref name="target"/> one segment at a
    /// time, taking the exact name where it exists and otherwise the single entry that
    /// matches ignoring case. Null when a segment has no such entry or more than one.
    /// </summary>
    private static string? FindIgnoringCase(string root, string target)
    {
        var segments = Path.GetRelativePath(root, target).Split(Path.DirectorySeparatorChar);
        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var last = i == segments.Length - 1;
            var exact = Path.Combine(current, segments[i]);
            // Never through a link: the clone turns them off, and a link that got
            // through anyway could point the copy outside the extension's folder.
            if (IsLink(exact)) return null;
            if (last ? File.Exists(exact) : Directory.Exists(exact))
            {
                current = exact;
                continue;
            }
            var entries = last
                ? Directory.EnumerateFiles(current, "*", OneLevel)
                : Directory.EnumerateDirectories(current, "*", OneLevel);
            var matches = entries
                .Where(e => string.Equals(Path.GetFileName(e), segments[i], StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToList();
            if (matches.Count != 1) return null;
            current = matches[0];
        }
        return current;
    }

    private static bool IsLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
}
