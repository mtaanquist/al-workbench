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
        RecurseSubdirectories = true,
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
    /// the build log, with paths relative to <paramref name="projectDir"/>.
    /// </summary>
    public static IReadOnlyList<string> Repair(string projectDir)
    {
        var root = Path.GetFullPath(projectDir);
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var alFile in Directory.EnumerateFiles(root, "*.al", AlFiles))
        {
            string text;
            try
            {
                text = File.ReadAllText(alFile);
            }
            catch (IOException)
            {
                continue;
            }
            foreach (Match m in LayoutProperty.Matches(text))
            {
                var named = m.Groups["path"].Value.Trim();
                if (named.Length == 0 || !seen.Add(named)) continue;
                var target = Resolve(root, named);
                if (target is null || File.Exists(target) || Directory.Exists(target)) continue;
                var actual = FindIgnoringCase(root, target);
                if (actual is null) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(actual, target);
                lines.Add($"The layout path {Relative(root, target)} differs from the file {Relative(root, actual)} only in letter case. "
                    + "Windows ignores the difference but this build does not, so it used that file. Make the two agree to remove this note.");
            }
        }
        return lines;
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

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
}
