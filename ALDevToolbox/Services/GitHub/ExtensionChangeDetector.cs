using ALDevToolbox.Services.ObjectExplorer.Projects;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// Tells whether a pull request or a push changed anything a build compiles (#1953), so one
/// that changed only workspace files, workflows or documentation is not built.
///
/// <para>A path counts when it is inside an extension (a folder holding an
/// <c>app.json</c> at the commit being built, the same folders the build finds), is an
/// <c>app.json</c> anywhere, is under a <c>.alpackages</c> or <c>.netpackages</c> folder
/// anywhere (the build reads symbols and assemblies from those), or is a
/// <c>.gitattributes</c>, <c>.lfsconfig</c> or <c>.gitmodules</c>, which change what a
/// clone checks out. Documentation (<see cref="DocumentationPaths"/>) never counts,
/// which keeps the gap building on push already accepted: Markdown an extension
/// packages through <c>resourceFolders</c>.</para>
///
/// <para>Everything it cannot be sure of counts as a change and is built: a file list
/// GitHub cut short or could not give, a tree it truncated or could not read, a
/// repository with no <c>app.json</c> at all, or any failure talking to GitHub. See
/// <c>.design/github-integration-phase2.md</c>, "Builds that change no extension".</para>
/// </summary>
public sealed class ExtensionChangeDetector
{
    private static readonly string[] PackageFolders = [".alpackages", ".netpackages"];

    private static readonly HashSet<string> CheckoutFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitattributes", ".lfsconfig", ".gitmodules",
    };

    private const string Manifest = "app.json";

    private readonly GitHubAppClient _github;
    private readonly ILogger<ExtensionChangeDetector> _logger;

    public ExtensionChangeDetector(GitHubAppClient github, ILogger<ExtensionChangeDetector> logger)
    {
        _github = github;
        _logger = logger;
    }

    /// <summary>
    /// Whether pull request <paramref name="number"/> at <paramref name="headSha"/> changes
    /// anything a build compiles, asked on the installation's token. True whenever that
    /// cannot be established.
    /// </summary>
    public async Task<bool> PullRequestChangesExtensionsAsync(
        long installationId, string repositoryFullName, int number, string headSha, CancellationToken ct = default)
    {
        if (!TrySplit(repositoryFullName, out var owner, out var repo)) return true;
        try
        {
            var token = await _github.GetInstallationTokenAsync(installationId, ct);
            var paths = await _github.ListPullRequestFilesAsync(token, owner, repo, number, ct);
            if (paths is null) return true;
            return await ChangesExtensionsAsync(token, owner, repo, headSha, paths, ct);
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex,
                "Could not tell whether pull request #{PullRequestNumber} on {Repository} changes an extension; it is built.",
                number, repositoryFullName);
            return true;
        }
    }

    /// <summary>
    /// Whether a push that changed <paramref name="paths"/> and left the branch at
    /// <paramref name="headSha"/> changes anything a build compiles. Null
    /// <paramref name="paths"/> means the push's payload could not list them all, which
    /// counts as a change. Only documentation is answered without asking GitHub.
    /// </summary>
    public async Task<bool> PushChangesExtensionsAsync(
        long installationId, string repositoryFullName, string headSha, IReadOnlyCollection<string>? paths,
        CancellationToken ct = default)
    {
        if (paths is not { Count: > 0 }) return true;
        if (DocumentationPaths.AreAllDocumentation(paths)) return false;
        if (!TrySplit(repositoryFullName, out var owner, out var repo)) return true;
        try
        {
            var token = await _github.GetInstallationTokenAsync(installationId, ct);
            return await ChangesExtensionsAsync(token, owner, repo, headSha, paths, ct);
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex,
                "Could not tell whether the push to {Repository} at {HeadSha} changes an extension; it is built.",
                repositoryFullName, headSha);
            return true;
        }
    }

    /// <summary>
    /// Whether <paramref name="headSha"/> changes anything a build compiles since
    /// <paramref name="baseSha"/>, an earlier commit of the same branch. For a push whose
    /// own starting commit was never built (it was skipped, or several merges landed one
    /// after another) but an earlier one was: the whole stretch since that build is what
    /// decides. True whenever that cannot be established, including when
    /// <paramref name="headSha"/> does not simply follow <paramref name="baseSha"/>.
    /// </summary>
    public async Task<bool> ChangesExtensionsSinceAsync(
        long installationId, string repositoryFullName, string baseSha, string headSha, CancellationToken ct = default)
    {
        if (!TrySplit(repositoryFullName, out var owner, out var repo)) return true;
        try
        {
            var token = await _github.GetInstallationTokenAsync(installationId, ct);
            var compared = await _github.CompareChangedPathsAsync(token, owner, repo, baseSha, headSha, ct);
            if (compared is null) return true;
            if (compared.Status == "identical") return false;
            // Behind or diverged: the branch no longer holds what was built, so the build
            // says nothing about this commit.
            if (compared.Status != "ahead" || compared.Paths is not { } paths) return true;
            // An empty list for a branch that moved ahead is as likely GitHub leaving it out as
            // commits that change nothing; ChangesExtensionsAsync builds on it.
            return await ChangesExtensionsAsync(token, owner, repo, headSha, paths, ct);
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex,
                "Could not tell whether {Repository} at {HeadSha} changes an extension since {BaseSha}; it is built.",
                repositoryFullName, headSha, baseSha);
            return true;
        }
    }

    private async Task<bool> ChangesExtensionsAsync(
        string token, string owner, string repo, string headSha, IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return true;
        var candidates = paths.Where(p => !DocumentationPaths.IsDocumentation(p)).ToList();
        if (candidates.Count == 0) return false;
        // Answered from the paths alone, without reading the tree.
        if (candidates.Any(AlwaysCounts)) return true;

        var tree = await _github.ListTreeAsync(token, owner, repo, headSha, ct);
        if (tree.Truncated) return true;
        var extensionFolders = tree.Entries
            .Where(e => e.Type == "blob" && string.Equals(FileName(e.Path), Manifest, StringComparison.OrdinalIgnoreCase))
            .Select(e => Folder(e.Path))
            .ToList();
        // No app.json at all: a missing tree, or a repository the build would refuse
        // anyway. Either way the build is the one to say so.
        if (extensionFolders.Count == 0) return true;
        return ChangesExtensions(candidates, extensionFolders);
    }

    /// <summary>
    /// Whether any of <paramref name="changedPaths"/> (repository-relative, forward
    /// slashes) counts as a change to what the build compiles, given the folder of every
    /// <c>app.json</c> at the commit (empty for one at the repository root).
    /// </summary>
    public static bool ChangesExtensions(IEnumerable<string> changedPaths, IReadOnlyCollection<string> extensionFolders) =>
        changedPaths.Any(path => !DocumentationPaths.IsDocumentation(path)
                                 && (AlwaysCounts(path) || extensionFolders.Any(folder => IsInside(path, folder))));

    /// <summary>A path that counts wherever it is: a manifest, a package folder, or a file that changes the checkout.</summary>
    private static bool AlwaysCounts(string path)
    {
        var name = FileName(path);
        if (string.Equals(name, Manifest, StringComparison.OrdinalIgnoreCase) || CheckoutFiles.Contains(name)) return true;
        return path.Split('/').SkipLast(1).Any(segment => PackageFolders.Contains(segment, StringComparer.OrdinalIgnoreCase));
    }

    // Case-insensitive on purpose: it only ever makes more paths count.
    private static bool IsInside(string path, string folder) =>
        folder.Length == 0 || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string Folder(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static bool TrySplit(string fullName, out string owner, out string repo)
    {
        var parts = fullName.Split('/', StringSplitOptions.RemoveEmptyEntries);
        (owner, repo) = parts.Length == 2 ? (parts[0], parts[1]) : (string.Empty, string.Empty);
        return parts.Length == 2;
    }
}
