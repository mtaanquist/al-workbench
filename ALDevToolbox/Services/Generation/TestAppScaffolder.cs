using System.Text.Json;
using System.Text.Json.Nodes;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Import;

namespace ALDevToolbox.Services.Generation;

/// <summary>One <c>app.json</c> found in a repository, by its path from the root.</summary>
public sealed record RepositoryManifest(string Path, string Text);

/// <summary>
/// What adding test apps would do for one extension in a repository: the test app
/// it gets, or why it gets none.
/// </summary>
/// <param name="ExtensionFolder">The extension's folder, from the repository root.</param>
/// <param name="SkipReason">Why this extension gets no test app, in words for the person. Null when it gets one.</param>
public sealed record TestAppProposal(
    string ExtensionFolder,
    string ExtensionName,
    string? TestFolder,
    string? TestName,
    int IdRangeFrom,
    int IdRangeTo,
    string? SkipReason)
{
    public bool IsSkipped => SkipReason is not null;
}

/// <summary>
/// Lays out test apps for the extensions a repository already has (#1888): which
/// extensions get one, where it goes, which object ids it takes, and its
/// <c>app.json</c>. Pure, so the rules are tested without GitHub; the pull request
/// around it is <c>GitHubExtensionDeliveryService.AddTestAppsAsync</c>. A new
/// workspace lays its test apps out in <c>GenerationService</c> with the same
/// <see cref="TestApps"/> rules. See <c>.design/generation-engine.md</c>, "Test apps".
/// </summary>
public static class TestAppScaffolder
{
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>
    /// Keys of the extension's <c>app.json</c> a test app does not inherit: what
    /// describes the shipped product to a customer or to AppSource, and its telemetry,
    /// which a test run would only add noise to.
    /// </summary>
    private static readonly string[] DroppedKeys =
    [
        "brief", "description", "screenshots", "privacyStatement", "EULA", "help", "url",
        "contextSensitiveHelpUrl", "applicationInsightsKey", "applicationInsightsConnectionString",
        "internalsVisibleTo", "keyVaultUrls", "source", "build",
    ];

    /// <summary>
    /// One proposal per extension in <paramref name="manifests"/>, in folder order.
    /// Test apps are left out of the list, and an extension one of them already
    /// depends on is skipped.
    /// </summary>
    /// <param name="repositoryPaths">Every file path in the repository, to tell whether a test app's folder is free.</param>
    /// <param name="reserved">Object id ranges taken besides the manifests' own, such as the saved settings'.</param>
    public static IReadOnlyList<TestAppProposal> Propose(
        IReadOnlyList<RepositoryManifest> manifests,
        IReadOnlyCollection<string> repositoryPaths,
        NamingStyle folderStyle,
        IEnumerable<(int From, int To)> reserved)
    {
        var read = manifests
            .Select(m => (Manifest: m, Json: ParseObject(m.Text), Parsed: AppJsonManifestParser.Parse(m.Text)))
            .ToList();

        var tests = read
            .Where(r => r.Parsed is { } p && (AppJsonManifestParser.IsTestApp(p) || IsInTestFolder(r.Manifest.Path)))
            .ToList();
        var extensions = read.Except(tests).ToList();

        var taken = new List<(int From, int To)>(reserved);
        foreach (var r in read)
        {
            if (r.Json is not null) taken.AddRange(IdRanges(r.Json));
        }

        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in repositoryPaths)
        {
            for (var i = path.IndexOf('/'); i > 0; i = path.IndexOf('/', i + 1))
            {
                folders.Add(path[..i]);
            }
        }

        var size = SliceSize(extensions.Count);
        var proposals = new List<TestAppProposal>();
        foreach (var (manifest, json, parsed) in extensions.OrderBy(e => e.Manifest.Path, StringComparer.OrdinalIgnoreCase))
        {
            var folder = FolderOf(manifest.Path);
            var name = parsed?.Name ?? folder;
            TestAppProposal Skip(string reason) => new(folder, name, null, null, 0, 0, reason);

            if (json is null || parsed is null)
            {
                proposals.Add(Skip("Its app.json can't be read."));
                continue;
            }
            if (folder.Length == 0)
            {
                proposals.Add(Skip("It sits at the root of the repository, so there is no folder to put a test app beside. Move it into a folder of its own first."));
                continue;
            }
            var existing = tests.FirstOrDefault(t => t.Parsed!.Dependencies.Any(d => SameId(d.Id, parsed.Id)));
            if (existing.Parsed is not null)
            {
                proposals.Add(Skip($"It already has a test app: {existing.Parsed.Name}."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(parsed.Application))
            {
                proposals.Add(Skip("Its app.json doesn't say which Business Central version it is for, so the test libraries' version is unknown."));
                continue;
            }
            if (IdRanges(json).Any(r => Overlaps(r, (TestApps.IdRangeFrom, TestApps.IdRangeTo))))
            {
                proposals.Add(Skip($"It uses object IDs between {TestApps.IdRangeFrom} and {TestApps.IdRangeTo}, which are kept for test apps."));
                continue;
            }

            var slash = folder.LastIndexOf('/');
            var testFolder = (slash < 0 ? string.Empty : folder[..(slash + 1)])
                + TestApps.FolderFor(folder[(slash + 1)..], folderStyle);
            if (folders.Contains(testFolder))
            {
                proposals.Add(Skip($"There is already a folder called {testFolder}."));
                continue;
            }
            if (NextFree(taken, size) is not { } range)
            {
                proposals.Add(Skip($"There are no free object IDs left between {TestApps.IdRangeFrom} and {TestApps.IdRangeTo}."));
                continue;
            }

            taken.Add(range);
            folders.Add(testFolder);
            proposals.Add(new TestAppProposal(folder, name, testFolder, TestApps.NameFor(name), range.From, range.To, null));
        }
        return proposals;
    }

    /// <summary>
    /// The test app's <c>app.json</c>: the extension's own, so it targets the same
    /// Business Central and runtime with the same settings, under a new id, name and
    /// id range, depending on the extension, on what the extension depends on, and
    /// on Microsoft's test libraries at the extension's application version.
    /// </summary>
    public static string BuildAppJson(string extensionAppJson, TestAppProposal proposal, Guid id)
    {
        var source = ParseObject(extensionAppJson)
            ?? throw new ArgumentException("The extension's app.json is not a JSON object.", nameof(extensionAppJson));
        var app = (JsonObject)source.DeepClone();

        foreach (var key in DroppedKeys) app.Remove(key);
        // A logo inside the extension's folder is not reachable from the test app's;
        // one outside it (a shared asset folder, "../.assets/logo.png") still is.
        if (Str(app["logo"]) is { } logo && !logo.StartsWith("../", StringComparison.Ordinal))
        {
            app.Remove("logo");
        }

        var application = Str(source["application"]) ?? string.Empty;
        var dependencies = new JsonArray
        {
            new JsonObject
            {
                ["id"] = Str(source["id"]),
                ["name"] = Str(source["name"]),
                ["publisher"] = Str(source["publisher"]),
                ["version"] = Str(source["version"]),
            },
        };
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Str(source["id"]) ?? string.Empty };
        if (source["dependencies"] is JsonArray own)
        {
            foreach (var dependency in own.OfType<JsonObject>())
            {
                var depId = Str(dependency["id"]) ?? Str(dependency["appId"]);
                if (depId is null || listed.Add(depId)) dependencies.Add(dependency.DeepClone());
            }
        }
        foreach (var (libraryId, libraryName) in TestApps.Libraries)
        {
            if (!listed.Add(libraryId)) continue;
            dependencies.Add(new JsonObject
            {
                ["id"] = libraryId,
                ["name"] = libraryName,
                ["publisher"] = TestApps.LibraryPublisher,
                ["version"] = application,
            });
        }

        app["id"] = id.ToString();
        app["name"] = proposal.TestName;
        app["dependencies"] = dependencies;
        app["idRanges"] = new JsonArray(new JsonObject { ["from"] = proposal.IdRangeFrom, ["to"] = proposal.IdRangeTo });
        app.Remove("idRange");
        return app.ToJsonString(WriteOptions) + "\n";
    }

    /// <summary>
    /// How many ids each test app gets: a thousand while ten or fewer fit, and an
    /// even share of the range, in hundreds, when there are more.
    /// </summary>
    private static int SliceSize(int count)
    {
        var range = TestApps.IdRangeTo - TestApps.IdRangeFrom + 1;
        if (count <= range / 1000) return 1000;
        return Math.Max(100, range / Math.Max(1, count) / 100 * 100);
    }

    private static (int From, int To)? NextFree(List<(int From, int To)> taken, int size)
    {
        for (var from = TestApps.IdRangeFrom; from + size - 1 <= TestApps.IdRangeTo; from += size)
        {
            var candidate = (from, from + size - 1);
            if (!taken.Any(t => Overlaps(t, candidate))) return candidate;
        }
        return null;
    }

    private static bool SameId(string a, string b) =>
        a.Length > 0 && string.Equals(a.Trim('{', '}', ' '), b.Trim('{', '}', ' '), StringComparison.OrdinalIgnoreCase);

    private static bool Overlaps((int From, int To) a, (int From, int To) b) => a.From <= b.To && b.From <= a.To;

    private static IEnumerable<(int From, int To)> IdRanges(JsonObject json)
    {
        var ranges = json["idRanges"] as JsonArray ?? [];
        if (json["idRange"] is JsonObject single) ranges = [single.DeepClone()];
        foreach (var range in ranges.OfType<JsonObject>())
        {
            if (range["from"] is JsonValue f && f.TryGetValue<int>(out var from)
                && range["to"] is JsonValue t && t.TryGetValue<int>(out var to))
            {
                yield return (from, to);
            }
        }
    }

    private static bool IsInTestFolder(string path) =>
        path.Split('/')[..^1].Any(AppJsonManifestParser.IsTestSegment);

    private static string FolderOf(string manifestPath)
    {
        var slash = manifestPath.LastIndexOf('/');
        return slash < 0 ? string.Empty : manifestPath[..slash];
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject? ParseObject(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
