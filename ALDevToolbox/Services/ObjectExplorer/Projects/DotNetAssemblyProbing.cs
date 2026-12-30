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
        RecurseSubdirectories = true,
        MatchCasing = MatchCasing.CaseInsensitive,
    };

    private static readonly EnumerationOptions OneLevel = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
    };

    /// <summary>True when an <c>.al</c> file under <paramref name="projectDir"/> declares .NET types.</summary>
    public static bool DeclaresDotNet(string projectDir)
    {
        foreach (var file in Directory.EnumerateFiles(projectDir, "*.al", AlFiles))
        {
            try
            {
                if (DotNetBlock.IsMatch(File.ReadAllText(file))) return true;
            }
            catch (IOException)
            {
                // Unreadable: it cannot be compiled either, and the compiler will say so.
            }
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
    /// (AL compiler 18 and later), and
    /// <see cref="AlCompilerProvisioner.FrameworkAssemblyCompilerVersion"/> can compile
    /// the extension's runtime instead.
    /// </summary>
    public static bool NeedsFrameworkAssemblyCompiler(AppJsonManifest manifest, AlCompilerInfo compiler)
    {
        if (!string.Equals(manifest.Target?.Trim(), "OnPrem", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Version.TryParse(compiler.Version.Split('-', 2)[0], out var current) || current.Major < 18) return false;
        if (string.IsNullOrWhiteSpace(manifest.Runtime)) return true;
        return Version.TryParse(manifest.Runtime.Trim(), out var runtime)
            && runtime <= AlCompilerProvisioner.FrameworkAssemblyCompilerMaxRuntime;
    }
}
