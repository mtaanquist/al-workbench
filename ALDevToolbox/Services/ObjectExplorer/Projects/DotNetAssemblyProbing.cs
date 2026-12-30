using System.Text.RegularExpressions;
using ALDevToolbox.Services.ObjectExplorer.Import;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// What the build needs to compile an extension that declares .NET types (a
/// <c>dotnet { assembly(...) }</c> block, on-premises only): where the compiler should
/// look for the assemblies, and whether the current compiler can find the .NET
/// Framework ones at all. See <c>.design/object-explorer-project-builds.md</c>,
/// ".NET assemblies".
/// </summary>
internal static class DotNetAssemblyProbing
{
    /// <summary>The folder name the AL extension's default probing path names, in a workspace or an extension.</summary>
    private const string NetPackagesFolder = ".netpackages";

    // A dotnet block opens a line: `dotnet` then `{`, perhaps on the next line.
    private static readonly Regex DotNetBlock = new(
        @"^[ \t]*dotnet\s*\{",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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
    /// True when an <c>.al</c> file of the extension at <paramref name="projectDir"/>
    /// declares .NET types; an extension nested inside it is its own business. Never
    /// throws: what it cannot read, the compiler reports.
    /// </summary>
    public static bool DeclaresDotNet(string projectDir)
    {
        try
        {
            var pending = new Stack<string>();
            pending.Push(projectDir);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                foreach (var file in Directory.EnumerateFiles(dir, "*.al", AlFiles))
                {
                    try
                    {
                        if (DotNetBlock.IsMatch(File.ReadAllText(file))) return true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
                    {
                        // Unreadable: it cannot be compiled either, and the compiler will say so.
                    }
                }
                foreach (var sub in Directory.EnumerateDirectories(dir, "*", OneLevel))
                {
                    if (!File.Exists(Path.Combine(sub, "app.json"))) pending.Push(sub);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return false;
    }

    /// <summary>
    /// The <c>.netpackages</c> folders (any letter case) in the extension's own folder and
    /// at the root of its repository, where developers keep the DLLs their VS Code
    /// compiles against.
    /// </summary>
    public static IReadOnlyList<string> NetPackagesFolders(string projectDir, string repoDir)
    {
        var folders = new List<string>();
        foreach (var dir in new[] { projectDir, repoDir }.Distinct(StringComparer.Ordinal))
        {
            if (!Directory.Exists(dir)) continue;
            folders.AddRange(Directory.EnumerateDirectories(dir, "*", OneLevel)
                .Where(d => string.Equals(Path.GetFileName(d), NetPackagesFolder, StringComparison.OrdinalIgnoreCase)));
        }
        return folders;
    }

    /// <summary>
    /// True when <paramref name="compiler"/> would resolve this on-premises extension's
    /// .NET Framework types against the runtime it runs on instead of the probing paths
    /// (a stable AL compiler 18 or later; a beta is left alone, since a preview build
    /// compiles against symbols the older compiler may not read), and
    /// <see cref="AlCompilerProvisioner.FrameworkAssemblyCompilerVersion"/> can compile
    /// the extension's runtime instead.
    /// </summary>
    public static bool NeedsFrameworkAssemblyCompiler(AppJsonManifest manifest, AlCompilerInfo compiler)
    {
        if (!string.Equals(manifest.Target?.Trim(), "OnPrem", StringComparison.OrdinalIgnoreCase)) return false;
        if (compiler.Version.Contains('-') || !Version.TryParse(compiler.Version, out var current) || current.Major < 18) return false;
        if (string.IsNullOrWhiteSpace(manifest.Runtime)) return true;
        var raw = manifest.Runtime.Trim();
        // "16" is as valid in app.json as "16.0".
        var runtime = int.TryParse(raw, out var major) ? new Version(major, 0) : Version.TryParse(raw, out var v) ? v : null;
        return runtime is not null && runtime <= AlCompilerProvisioner.FrameworkAssemblyCompilerMaxRuntime;
    }
}
