using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core.PowerShell;

namespace ALWorkbench.Gateway.Core.TestRuns;

/// <summary>
/// Where the AL tool that runs the tests comes from: Microsoft's development tools package
/// on nuget.org, at the version and hash AL Workbench names, kept between runs.
/// </summary>
public interface IAlToolSource
{
    /// <summary>The path of <c>altool.dll</c> for <paramref name="version"/>, downloaded and checked first if it is not here yet.</summary>
    Task<string> EnsureAsync(string version, string sha512, Action<string> progress, CancellationToken ct);
}

/// <summary>The AL tool package could not be had, with a sentence saying why.</summary>
public sealed class AlToolException(string message) : Exception(message);

/// <summary>
/// <see cref="IAlToolSource"/> over nuget.org. The package is refused unless its SHA-512
/// matches the one AL Workbench sent (which it read from nuget.org's own registration), and
/// only its <c>tools/&lt;framework&gt;/any</c> folder is unpacked, into a folder of its own
/// per version under the gateway's state folder.
/// </summary>
public sealed class NuGetAlToolSource : IAlToolSource
{
    public const string PackageId = "microsoft.dynamics.businesscentral.development.tools";

    /// <summary>The largest package taken; the real one is a few hundred MB unpacked, far less packed.</summary>
    public const long MaxPackageBytes = 1024L * 1024 * 1024;

    private const string Marker = "installed.json";

    private readonly HttpClient _http;
    private readonly string _folder;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="folder">Where versions are kept, e.g. the state folder's <c>altool</c>.</param>
    public NuGetAlToolSource(HttpClient http, string folder)
    {
        _http = http;
        _folder = folder;
    }

    public async Task<string> EnsureAsync(string version, string sha512, Action<string> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!GatewayRunTestsLimits.IsSafeVersion(version)) throw new AlToolException("The AL tool version is not one the gateway can use.");
        var target = Path.Combine(_folder, version);
        var entry = Installed(target);
        if (entry is not null) return entry;

        // Two runs starting together wait for one download.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            entry = Installed(target);
            if (entry is not null) return entry;
            Directory.CreateDirectory(_folder);
            var lower = version.ToLowerInvariant();
            var url = $"https://api.nuget.org/v3-flatcontainer/{PackageId}/{lower}/{PackageId}.{lower}.nupkg";
            progress($"Downloading the AL tool {version} from nuget.org.");
            var package = Path.Combine(_folder, $"{version}.{Guid.NewGuid():N}.nupkg");
            try
            {
                using (var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new AlToolException($"nuget.org answered {(int)response.StatusCode} for the AL tool {version}.");
                    }
                    if (response.Content.Headers.ContentLength > MaxPackageBytes) throw new AlToolException("The AL tool package is larger than the gateway takes.");
                    await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var file = new FileStream(package, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await body.CopyToAsync(file, ct).ConfigureAwait(false);
                    if (file.Length > MaxPackageBytes) throw new AlToolException("The AL tool package is larger than the gateway takes.");
                }
                string actual;
                await using (var read = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    actual = Convert.ToBase64String(await SHA512.HashDataAsync(read, ct).ConfigureAwait(false));
                }
                if (!string.Equals(actual, sha512.Trim(), StringComparison.Ordinal))
                {
                    throw new AlToolException($"The AL tool {version} downloaded from nuget.org does not match the hash AL Workbench expects, so it was not used.");
                }
                Unpack(package, target, version);
            }
            catch (HttpRequestException ex)
            {
                throw new AlToolException($"The AL tool {version} could not be downloaded from nuget.org: {ex.Message}");
            }
            finally
            {
                TryDelete(package);
            }
            progress($"AL tool {version} is ready.");
            return Installed(target) ?? throw new AlToolException($"The AL tool {version} package has no altool in it.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The entry of an unpacked version, or null when there is none or it was left half done.</summary>
    private static string? Installed(string target)
    {
        var marker = Path.Combine(target, Marker);
        if (!File.Exists(marker)) return null;
        var entry = Path.Combine(target, "altool.dll");
        return File.Exists(entry) ? entry : null;
    }

    /// <summary>
    /// Unpacks the newest <c>tools/netX/any</c> folder of the package into
    /// <paramref name="target"/>, entry by entry, refusing any path that would land outside.
    /// </summary>
    internal static void Unpack(string package, string target, string version)
    {
        var staging = target + ".unpacking";
        TryDeleteFolder(staging);
        TryDeleteFolder(target);
        using (var archive = ZipFile.OpenRead(package))
        {
            var prefix = archive.Entries
                .Select(e => e.FullName.Replace('\\', '/').Split('/'))
                .Where(p => p.Length >= 4 && p[0] == "tools" && p[2] == "any" && p[1].StartsWith("net", StringComparison.Ordinal))
                .Select(p => p[1])
                .Distinct()
                .OrderByDescending(Framework)
                .FirstOrDefault()
                ?? throw new AlToolException($"The AL tool {version} package has no tools folder.");
            var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            foreach (var item in archive.Entries)
            {
                var name = item.FullName.Replace('\\', '/');
                var start = $"tools/{prefix}/any/";
                if (!name.StartsWith(start, StringComparison.Ordinal) || name.EndsWith('/')) continue;
                var destination = Path.GetFullPath(Path.Combine(staging, name[start.Length..]));
                if (!destination.StartsWith(root, StringComparison.Ordinal)) throw new AlToolException("The AL tool package holds a file outside its own folder.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                item.ExtractToFile(destination, overwrite: true);
            }
        }
        File.WriteAllText(Path.Combine(staging, Marker), JsonSerializer.Serialize(new { version }));
        Directory.Move(staging, target);
    }

    private static Version Framework(string tfm) =>
        Version.TryParse(tfm["net".Length..], out var v) ? v : new Version(0, 0);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFolder(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}

/// <summary>Where <c>al runtests</c> connects: a Business Central container's development endpoint.</summary>
public sealed record AlTestServer(string Address, string Instance, int Port, string UserName, string Password, string Tenant);

/// <summary>
/// Runs <c>al runtests</c> and reads what it printed. Behind a seam so the run is tested
/// without the tool.
/// </summary>
public interface IAlTestRunner
{
    /// <param name="altool">The path of <c>altool.dll</c>.</param>
    /// <param name="testGroups">The file listing the codeunits to run.</param>
    Task<ProcessOutcome> RunAsync(string altool, AlTestServer server, string testGroups, TimeSpan timeout, Action<string> progress, CancellationToken ct);
}

/// <summary>
/// <see cref="IAlTestRunner"/> as a child process: <c>dotnet altool.dll runtests</c>, with
/// the user name and password in its environment rather than on its command line.
/// </summary>
public sealed class DotnetAlTestRunner : IAlTestRunner
{
    private readonly IProcessRunner _processes;

    public DotnetAlTestRunner(IProcessRunner processes)
    {
        _processes = processes;
    }

    public Task<ProcessOutcome> RunAsync(string altool, AlTestServer server, string testGroups, TimeSpan timeout, Action<string> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        var spec = new ProcessSpec(
            "dotnet",
            [
                altool, "runtests",
                "--testgroups", testGroups,
                "--server", $"http://{server.Address}",
                "--serverinstance", server.Instance,
                "--port", server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--environmenttype", "OnPrem",
                "--authentication", "UserPassword",
                "--tenant", server.Tenant,
            ],
            null,
            timeout)
        {
            Environment = new Dictionary<string, string>
            {
                ["BC_SERVER_USERNAME"] = server.UserName,
                ["BC_SERVER_PASSWORD"] = server.Password,
                // The tool's own usage reporting has nothing to tell anyone about a test machine.
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            },
            WorkingDirectory = Path.GetDirectoryName(testGroups),
        };
        return _processes.RunAsync(spec, ct);
    }
}
