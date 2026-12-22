using System.IO.Compression;
using System.Text;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Generation;
using ALDevToolbox.Services.ObjectExplorer.Import;

namespace ALDevToolbox.Services.GitHub;

/// <summary>What "Add to repository" produced, for the success state to render.</summary>
/// <param name="Repository">The repository the pull request was opened on.</param>
/// <param name="PullRequest">The pull request itself - its number and the link the user needs next.</param>
/// <param name="FolderName">The extension folder the commit added.</param>
/// <param name="FileCount">How many files the commit carried.</param>
/// <param name="ArchiveFileName">The name the same extension would download under.</param>
/// <param name="Archive">
/// The very bytes that were committed, as the ZIP. Carried out rather than
/// thrown away because the MCP tool hands the caller both the pull request and
/// the files, and generating a second time would produce different extension
/// GUIDs - a download that quietly disagreed with the pull request beside it.
/// The web page ignores it.
/// </param>
public sealed record GitHubExtensionDelivery(
    GitHubRepositorySummary Repository,
    GitHubPullRequest PullRequest,
    string FolderName,
    int FileCount,
    string ArchiveFileName,
    byte[] Archive);

/// <summary>What adding test apps to a repository would do, extension by extension (#1888).</summary>
public sealed record GitHubTestAppPlan(GitHubRepositorySummary Repository, IReadOnlyList<TestAppProposal> Proposals)
{
    /// <summary>The extensions that get a test app.</summary>
    public IReadOnlyList<TestAppProposal> ToAdd => Proposals.Where(p => !p.IsSkipped).ToList();
}

/// <summary>The pull request that adds test apps, and what it holds (#1888).</summary>
public sealed record GitHubTestAppDelivery(
    GitHubRepositorySummary Repository, GitHubPullRequest PullRequest, IReadOnlyList<TestAppProposal> Proposals);

/// <summary>
/// Adds a freshly generated extension to an existing repository as a pull
/// request (issue #623).
///
/// <para><strong>Generation is unchanged.</strong> The files are the ones the
/// ZIP is built from - the same in-memory archive, read back entry by entry -
/// so the download and the pull request can never drift apart. Nothing is
/// queued: this runs on the request thread inside the button's own loading
/// state, like every other GitHub call in this milestone.</para>
///
/// <para><strong>The commit is the user's, and never touches the default
/// branch.</strong> The write goes out on the acting user's linked token, so
/// GitHub enforces their own permissions natively and the pull request is
/// genuinely theirs rather than a bot's; and it lands on a branch of its own
/// even when the default branch is unprotected, because "add something to an
/// existing repository" is a proposal, not a fait accompli. Which repositories
/// may be reached at all is <see cref="GitHubRepositoryService.ResolveAsync"/>'s
/// decision, so every caller - page or MCP tool - inherits one gate.</para>
///
/// <para>See <c>.design/github-integration.md</c>.</para>
/// </summary>
public sealed class GitHubExtensionDeliveryService
{
    /// <summary>Branch names are <c>aldt/add-&lt;folder&gt;</c>, per the design doc.</summary>
    private const string BranchPrefix = "aldt/add-";

    /// <summary>
    /// How many times a taken branch name is stepped before giving up. A second
    /// attempt at the same extension is normal (the first pull request is still
    /// open); ten of them means something else is going on and the user should
    /// hear about it rather than collect branches.
    /// </summary>
    private const int MaxBranchAttempts = 10;

    /// <summary>The file that marks a folder as an existing AL extension.</summary>
    private const string ExtensionMarkerFile = "app.json";

    private readonly GenerationService _generation;
    private readonly WorkspaceConfigService _configs;
    private readonly GitHubRepositoryService _repositories;
    private readonly GitHubAccessService _access;
    private readonly GitHubAppClient _github;
    private readonly IOrganizationContext _orgContext;
    private readonly ILogger<GitHubExtensionDeliveryService> _logger;

    public GitHubExtensionDeliveryService(
        GenerationService generation,
        WorkspaceConfigService configs,
        GitHubRepositoryService repositories,
        GitHubAccessService access,
        GitHubAppClient github,
        IOrganizationContext orgContext,
        ILogger<GitHubExtensionDeliveryService> logger)
    {
        _generation = generation;
        _configs = configs;
        _repositories = repositories;
        _access = access;
        _github = github;
        _orgContext = orgContext;
        _logger = logger;
    }

    private int RequireUserId() => _orgContext.CurrentUserId
        ?? throw new InvalidOperationException("No user in scope; extension delivery called outside an authenticated request.");

    /// <summary>
    /// Generates <paramref name="plan"/> and opens a pull request adding it to
    /// <paramref name="repoFullName"/>.
    ///
    /// <para>A repository holding a solution the workbench generated is joined
    /// as that solution, whoever calls: its saved settings are read here and
    /// win over <paramref name="sibling"/>, so the page and the MCP tools name
    /// the extension with the solution's prefix, leave the example files out
    /// and update the solution's files the same way. <paramref name="sibling"/>
    /// only counts for a repository with no saved settings.</para>
    ///
    /// <para>Every refusal is a field-keyed <see cref="PlanValidationException"/>
    /// on <c>GitHubRepository</c>, so a page renders it beside the picker and an
    /// MCP tool reports it as a validation failure - one message, both callers.
    /// The plan's own rules are checked by the generator before anything is
    /// asked of GitHub, and come back keyed to their own fields as usual.</para>
    /// </summary>
    /// <exception cref="PlanValidationException">The plan is invalid, or the repository cannot be written to.</exception>
    /// <exception cref="GitHubApiException">GitHub refused one of the calls that make up the commit.</exception>
    public async Task<GitHubExtensionDelivery> AddExtensionAsync(
        StandaloneExtensionPlan plan,
        SiblingWorkspaceContext? sibling,
        string repoFullName,
        CancellationToken ct = default)
    {
        var userId = RequireUserId();

        // Whatever is going into a repository is going in beside something
        // that is already there, so the template's example files stay out
        // even when the repository saved no settings to say what it holds.
        plan = plan with { IncludeExamples = false };

        // The plan's own rules first: an extension nobody could generate is not
        // worth a round trip to GitHub, and the errors it raises are keyed to
        // the fields that caused them rather than to the repository.
        var planErrors = await _generation.ValidateExtensionAsync(plan, ct: ct);
        if (planErrors.Count > 0) throw new PlanValidationException(planErrors.ToDictionary(e => e.Key, e => e.Value));

        var (repo, token, baseSha) = await OpenForWriteAsync(repoFullName, ct);

        sibling = await ReadSavedWorkspaceAsync(token, repo, ct) ?? sibling;
        if (sibling is not null)
        {
            // Settled here rather than left to the generator, because the
            // folder checked below has to be the one it writes.
            sibling = await _generation.ResolveSiblingAsync(sibling, ct);
            var siblingErrors = await _generation.ValidateExtensionAsync(plan, sibling, ct);
            if (siblingErrors.Count > 0)
            {
                throw new PlanValidationException(siblingErrors.ToDictionary(e => e.Key, e => e.Value));
            }
        }

        var folderName = sibling?.FolderNameFor(plan.ExtensionName)
            ?? CustomerNaming.Apply(plan.ExtensionName, NamingStyle.PascalCase);
        var extensionName = sibling?.ExtensionNameFor(plan.ExtensionName) ?? plan.ExtensionName;
        var existing = await _github.GetFileAsync(
            token, repo.Owner, repo.Name, $"{folderName}/{ExtensionMarkerFile}", repo.DefaultBranch, ct);
        if (existing is not null)
        {
            throw Refuse(
                $"'{repo.FullName}' already has an extension in a folder called {folderName}. "
                + "Give this one a different name, or add to the existing extension in your editor instead.");
        }

        // The sibling workspace's file goes along so the new folder is added to
        // it rather than the file being rebuilt, which would lose whatever was
        // changed in it by hand. It is looked for under the name the
        // organisation's folder style gives it, and then as the one
        // .code-workspace file at the root: the style may have changed since
        // the workspace was generated, and rewriting under the new name would
        // leave two workspace files side by side (#1615).
        var folderStyle = await _generation.GetFolderStyleAsync(ct);
        if (sibling is not null)
        {
            var fileName = sibling.CodeWorkspaceFileNameFor(folderStyle);
            var codeWorkspace = await _github.GetFileAsync(
                token, repo.Owner, repo.Name, fileName, repo.DefaultBranch, ct);
            if (codeWorkspace is null)
            {
                var rootTree = await _github.ListTreeAsync(
                    token, repo.Owner, repo.Name, repo.DefaultBranch, ct, recursive: false);
                var atRoot = rootTree.Entries
                    .Where(e => e.Type == "blob" && !e.Path.Contains('/')
                        && e.Path.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.Path)
                    .ToList();
                if (atRoot.Count == 1)
                {
                    fileName = atRoot[0];
                    codeWorkspace = await _github.GetFileAsync(
                        token, repo.Owner, repo.Name, fileName, repo.DefaultBranch, ct);
                }
            }
            sibling = sibling with
            {
                CodeWorkspaceJson = codeWorkspace?.Text,
                // With no file found, the name the saved settings recorded still
                // beats one derived from the folder style as it is now.
                CodeWorkspaceFileName = codeWorkspace is null ? sibling.CodeWorkspaceFileName : fileName,
            };
        }

        var (files, archiveName, archiveBytes) = await BuildFilesAsync(plan, sibling, ct);

        var blobs = new List<(string Path, string BlobSha)>(files.Count);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            blobs.Add((file.Path, await _github.CreateBlobAsync(token, repo.Owner, repo.Name, file.Content, ct)));
        }

        var baseTree = await _github.GetCommitTreeShaAsync(token, repo.Owner, repo.Name, baseSha, ct);
        var tree = await _github.CreateTreeAsync(token, repo.Owner, repo.Name, baseTree, blobs, ct);
        var commit = await _github.CreateCommitAsync(
            token, repo.Owner, repo.Name,
            $"Add the {extensionName} extension", tree, baseSha, ct: ct);

        var branch = await CreateBranchAsync(token, repo, folderName, commit, ct);
        var pullRequest = await _github.CreatePullRequestAsync(
            token, repo.Owner, repo.Name,
            title: $"Add the {extensionName} extension",
            head: branch,
            baseBranch: repo.DefaultBranch,
            body: BuildBody(plan, extensionName, sibling, folderName, files.Count, folderStyle),
            ct);

        _logger.LogInformation(
            "User {UserId} added extension '{Extension}' to {RepoFullName} on branch {Branch} as pull request #{PullRequestNumber} ({FileCount} files).",
            userId, extensionName, repo.FullName, branch, pullRequest.Number, files.Count);

        return new GitHubExtensionDelivery(
            repo, pullRequest, folderName, files.Count, archiveName, archiveBytes);
    }

    /// <summary>
    /// What <see cref="AddTestAppsAsync"/> would do to <paramref name="repoFullName"/>:
    /// one entry per extension, with the test app it would get or why it gets none.
    /// Reads only, so a page can show it before anything is written.
    /// </summary>
    /// <exception cref="PlanValidationException">The repository cannot be read or written by this person.</exception>
    public async Task<GitHubTestAppPlan> PlanTestAppsAsync(string repoFullName, CancellationToken ct = default)
    {
        var (repo, token, baseSha) = await OpenForWriteAsync(repoFullName, ct);
        var layout = await ReadTestAppLayoutAsync(repo, token, baseSha, ct);
        return new GitHubTestAppPlan(repo, layout.Proposals);
    }

    /// <summary>
    /// Opens a pull request that puts a test app beside every extension in
    /// <paramref name="repoFullName"/> that has none (#1888): its <c>app.json</c>, made
    /// from the extension's own, and the organisation's "every test app" files. The
    /// workspace file and the saved settings, where the repository has them, list the
    /// new folders too. Like <see cref="AddExtensionAsync"/>, it goes on a branch of its
    /// own in the person's name, so nothing lands without review.
    /// </summary>
    /// <exception cref="PlanValidationException">
    /// On <c>GitHubRepository</c>: the repository cannot be written, or no extension in it can get a test app.
    /// </exception>
    /// <exception cref="GitHubApiException">GitHub refused one of the calls that make up the commit.</exception>
    public async Task<GitHubTestAppDelivery> AddTestAppsAsync(string repoFullName, CancellationToken ct = default)
    {
        var userId = RequireUserId();
        var (repo, token, baseSha) = await OpenForWriteAsync(repoFullName, ct);
        var layout = await ReadTestAppLayoutAsync(repo, token, baseSha, ct);
        var toAdd = layout.Proposals.Where(p => !p.IsSkipped).ToList();
        if (toAdd.Count == 0)
        {
            throw Refuse(layout.Proposals.Count == 0
                ? $"'{repo.FullName}' has no extensions to add test apps to."
                : "No extension in this repository can get a test app: "
                    + string.Join(" ", layout.Proposals.Select(p => $"{p.ExtensionName}: {p.SkipReason}")));
        }

        var files = new List<GitHubCommitFile>();
        var identities = new List<WorkspaceExtensionIdentity>();
        foreach (var proposal in toAdd)
        {
            var id = Guid.NewGuid();
            var appJson = TestAppScaffolder.BuildAppJson(layout.Manifests[proposal.ExtensionFolder], proposal, id);
            files.Add(new GitHubCommitFile($"{proposal.TestFolder}/{AppJsonManifestParser.FileName}", Encoding.UTF8.GetBytes(appJson)));
            foreach (var (path, content) in await _generation.RenderTestAppFilesAsync(appJson, layout.Saved?.Workspace?.TemplateKey, ct))
            {
                files.Add(new GitHubCommitFile($"{proposal.TestFolder}/{path}", Encoding.UTF8.GetBytes(content)));
            }
            var publisher = System.Text.Json.Nodes.JsonNode.Parse(appJson)!["publisher"]?.ToString() ?? string.Empty;
            identities.Add(new WorkspaceExtensionIdentity(
                WorkspaceExtensionIdentity.TestKind, null, id, proposal.TestName!, proposal.TestFolder!, publisher,
                proposal.IdRangeFrom, proposal.IdRangeTo));
        }

        var (codeWorkspace, leftAlone) = await AddToCodeWorkspaceAsync(repo, token, baseSha, layout, toAdd, ct);
        if (codeWorkspace is not null) files.Add(codeWorkspace);
        if (layout.Saved?.Workspace is { } savedPlan)
        {
            var toml = _configs.BuildWorkspace(
                savedPlan, [.. layout.Saved.Extensions, .. identities], layout.Saved.CodeWorkspaceFileName);
            files.Add(new GitHubCommitFile(WorkspaceConfigService.FileName, Encoding.UTF8.GetBytes(toml)));
        }

        var blobs = new List<(string Path, string BlobSha)>(files.Count);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            blobs.Add((file.Path, await _github.CreateBlobAsync(token, repo.Owner, repo.Name, file.Content, ct)));
        }
        var baseTree = await _github.GetCommitTreeShaAsync(token, repo.Owner, repo.Name, baseSha, ct);
        var tree = await _github.CreateTreeAsync(token, repo.Owner, repo.Name, baseTree, blobs, ct);
        var title = toAdd.Count == 1 ? $"Add {toAdd[0].TestName}" : "Add test apps";
        var commit = await _github.CreateCommitAsync(token, repo.Owner, repo.Name, title, tree, baseSha, ct: ct);
        var branch = await CreateBranchAsync(token, repo, "test-apps", commit, ct);
        var pullRequest = await _github.CreatePullRequestAsync(
            token, repo.Owner, repo.Name,
            title: title,
            head: branch,
            baseBranch: repo.DefaultBranch,
            body: BuildTestAppsBody(layout.Proposals, codeWorkspace?.Path, leftAlone, layout.Saved?.Workspace is not null),
            ct);

        _logger.LogInformation(
            "User {UserId} added {TestAppCount} test apps to {RepoFullName} on branch {Branch} as pull request #{PullRequestNumber}.",
            userId, toAdd.Count, repo.FullName, branch, pullRequest.Number);
        return new GitHubTestAppDelivery(repo, pullRequest, layout.Proposals);
    }

    private sealed record TestAppLayout(
        IReadOnlyList<GitHubTreeEntry> Tree,
        IReadOnlyDictionary<string, string> Manifests,
        WorkspaceConfigImport? Saved,
        IReadOnlyList<TestAppProposal> Proposals);

    /// <summary>
    /// Every <c>app.json</c> in the repository, its saved settings if it has them,
    /// and what <see cref="TestAppScaffolder"/> makes of them. The whole tree is read,
    /// not just the top two levels, because a test app already there may sit deeper
    /// than the extension it tests.
    /// </summary>
    /// <remarks>
    /// Everything is read at <paramref name="baseSha"/>, the commit the pull request
    /// branches from, so a push in the meantime cannot make the plan describe one
    /// commit and the change land on another.
    /// </remarks>
    private async Task<TestAppLayout> ReadTestAppLayoutAsync(
        GitHubRepositorySummary repo, string token, string baseSha, CancellationToken ct)
    {
        var tree = await _github.ListTreeAsync(token, repo.Owner, repo.Name, baseSha, ct);
        if (tree.Truncated)
        {
            throw Refuse(
                $"'{repo.FullName}' has more files than GitHub lists in one go, so its extensions can't all be found. "
                + "Add the test apps in your editor instead.");
        }

        var manifests = new List<RepositoryManifest>();
        foreach (var entry in tree.Entries)
        {
            if (entry.Type != "blob") continue;
            var segments = entry.Path.Split('/');
            if (!string.Equals(segments[^1], AppJsonManifestParser.FileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (segments[..^1].Any(AppJsonManifestParser.IsExcludedSegment)) continue;
            var file = await _github.GetFileAsync(token, repo.Owner, repo.Name, entry.Path, baseSha, ct);
            if (file is not null) manifests.Add(new RepositoryManifest(entry.Path, file.Text));
        }

        WorkspaceConfigImport? saved = null;
        if (tree.Entries.Any(e => e.Path == WorkspaceConfigService.FileName))
        {
            var file = await _github.GetFileAsync(
                token, repo.Owner, repo.Name, WorkspaceConfigService.FileName, baseSha, ct);
            try
            {
                saved = file is null ? null : await _configs.ParseAsync(file.Text, ct);
            }
            catch (PlanValidationException ex)
            {
                // The test apps do not need the settings; they only keep the next
                // extension off their ids. Left as they are, and the ids are still
                // reserved by the test apps' own app.json.
                _logger.LogWarning(
                    "The saved config in {RepoFullName} could not be read, so it is left as it is: {Errors}",
                    repo.FullName, string.Join("; ", ex.Errors.Select(e => $"{e.Key}: {e.Value}")));
            }
        }

        var proposals = TestAppScaffolder.Propose(
            manifests,
            tree.Entries.Select(e => e.Path).ToList(),
            await _generation.GetFolderStyleAsync(ct),
            saved?.Extensions.Select(e => (e.IdRangeFrom, e.IdRangeTo)) ?? []);
        // Git paths are case-sensitive, so two folders differing only in case are two extensions.
        var byFolder = manifests.ToDictionary(
            m => m.Path.Contains('/') ? m.Path[..m.Path.LastIndexOf('/')] : string.Empty,
            m => m.Text,
            StringComparer.Ordinal);
        return new TestAppLayout(tree.Entries, byFolder, saved?.Kind == WorkspaceConfigService.WorkspaceKind ? saved : null, proposals);
    }

    /// <summary>
    /// The workspace file with each test app's folder listed after its extension's,
    /// so the pair opens together. No file when the repository has no single workspace
    /// file at its root. One with comments in it, or that can't be read as JSON, is left
    /// alone and named back, so the pull request can say to add the folders by hand.
    /// </summary>
    private async Task<(GitHubCommitFile? File, string? LeftAlone)> AddToCodeWorkspaceAsync(
        GitHubRepositorySummary repo, string token, string baseSha, TestAppLayout layout, IReadOnlyList<TestAppProposal> added,
        CancellationToken ct)
    {
        var atRoot = layout.Tree
            .Where(e => e.Type == "blob" && !e.Path.Contains('/')
                && e.Path.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Path)
            .ToList();
        var name = layout.Saved?.CodeWorkspaceFileName is { } saved && atRoot.Contains(saved) ? saved
            : atRoot.Count == 1 ? atRoot[0]
            : null;
        if (name is null) return (null, null);

        var file = await _github.GetFileAsync(token, repo.Owner, repo.Name, name, baseSha, ct);
        if (file is null) return (null, null);
        System.Text.Json.Nodes.JsonObject? json;
        try
        {
            // Strict: a file with comments in it is left as it is rather than rewritten
            // without them, and the pull request says to add the folders by hand.
            json = System.Text.Json.Nodes.JsonNode.Parse(file.Text, documentOptions: new System.Text.Json.JsonDocumentOptions
            {
                AllowTrailingCommas = true,
            }) as System.Text.Json.Nodes.JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, name);
        }
        if (json?["folders"] is not System.Text.Json.Nodes.JsonArray folders) return (null, name);

        static string Normalise(string? path) => (path ?? string.Empty).Replace('\\', '/').TrimStart('.', '/').TrimEnd('/');
        foreach (var proposal in added)
        {
            var index = -1;
            for (var i = 0; i < folders.Count; i++)
            {
                if (folders[i] is System.Text.Json.Nodes.JsonObject folder
                    && string.Equals(Normalise(folder["path"]?.ToString()), proposal.ExtensionFolder, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                }
            }
            var entry = new System.Text.Json.Nodes.JsonObject { ["path"] = proposal.TestFolder };
            if (index < 0) folders.Add(entry);
            else folders.Insert(index + 1, entry);
        }
        var text = json.ToJsonString(TestAppScaffolder.WriteOptions) + "\n";
        return (new GitHubCommitFile(name, Encoding.UTF8.GetBytes(text)), null);
    }

    /// <summary>The test apps pull request's description: what it adds, what it left out, and the one step after merging.</summary>
    private static string BuildTestAppsBody(
        IReadOnlyList<TestAppProposal> proposals, string? codeWorkspace, string? codeWorkspaceLeftAlone, bool savedSettings)
    {
        var lines = new List<string> { "Adds a test app beside each extension:" };
        lines.Add(string.Join("\n", proposals.Where(p => !p.IsSkipped).Select(p =>
            $"- **{p.TestName}** in `{p.TestFolder}/`, object IDs {p.IdRangeFrom}-{p.IdRangeTo}, testing {p.ExtensionName}")));
        var covering = proposals.Where(p => p.CoversTestRange).Select(p => p.ExtensionName).ToList();
        if (covering.Count > 0)
        {
            lines.Add($"{string.Join(", ", covering)} declare{(covering.Count == 1 ? "s" : "")} object IDs that include "
                + $"{TestApps.IdRangeFrom}-{TestApps.IdRangeTo}, where test apps take theirs. Check none of "
                + $"{(covering.Count == 1 ? "its" : "their")} objects use those IDs; if one does, the test build reports it.");
        }
        if (proposals.Any(p => p.IsSkipped))
        {
            lines.Add("Left out:\n" + string.Join("\n", proposals.Where(p => p.IsSkipped).Select(p =>
                $"- {p.ExtensionName} (`{(p.ExtensionFolder.Length == 0 ? "/" : p.ExtensionFolder + "/")}`): {p.SkipReason}")));
        }
        lines.Add("Each test app depends on its extension, on what that extension depends on, and on "
            + "Microsoft's Library Assert and Any. Add the other extensions a test needs to its app.json.");
        if (codeWorkspace is not null)
        {
            lines.Add($"`{codeWorkspace}` lists the new folders, so they open with the rest of the workspace.");
        }
        if (codeWorkspaceLeftAlone is not null)
        {
            lines.Add($"`{codeWorkspaceLeftAlone}` has comments or a shape AL Workbench doesn't rewrite, so it is left as it is. "
                + "Add the new folders to it yourself.");
        }
        if (savedSettings)
        {
            lines.Add($"`{WorkspaceConfigService.FileName}` lists them too, so the next extension added here keeps off their object IDs.");
        }
        lines.Add("Builds don't compile test apps until **Compile test apps too** is turned on in the solution's build pipeline settings in AL Workbench.");
        lines.Add("Generated by AL Workbench.");
        return string.Join("\n\n", lines);
    }

    /// <summary>
    /// The repository, the person's own token for it and the commit its default
    /// branch is on - everything a pull request from this service starts from - or
    /// a refusal on <c>GitHubRepository</c> that says what to fix.
    /// </summary>
    private async Task<(GitHubRepositorySummary Repo, string Token, string BaseSha)> OpenForWriteAsync(
        string repoFullName, CancellationToken ct)
    {
        var userId = RequireUserId();
        // Why-not first, so the answer names the thing the caller can change.
        // Resolving a repository would refuse all four of these identically,
        // and "that is not a repository we can offer you" is a poor way to say
        // "you have not connected your GitHub account".
        var access = await _repositories.GetAccessAsync(ct);
        if (!access.IsReady) throw Refuse(access.Readiness switch
        {
            GitHubRepositoryReadiness.NotConfigured =>
                "GitHub is not set up on this server yet, so nothing can be added to a repository. "
                + "Ask whoever runs AL Workbench to set it up.",
            GitHubRepositoryReadiness.NotConnected =>
                "Your organisation has not connected a GitHub organisation yet, so there is nowhere to "
                + "add this. An administrator connects one under Administration → Repositories.",
            GitHubRepositoryReadiness.LinkNeedsRepair =>
                "Your GitHub account is no longer connected to the workbench. Connect it again on your "
                + "account page under Repository access, then try this again.",
            _ =>
                "Connect your own GitHub account first, on your account page under Repository access. "
                + "Changes are made in your name, so the workbench needs your GitHub account to make them.",
        });

        var repo = await _repositories.ResolveAsync(repoFullName, ct)
            ?? throw Refuse(
                "That repository is not one the workbench can offer you. Pick one from the list, "
                + "or ask an owner of your GitHub organisation to give you access to it.");

        var token = await _access.ResolveUserTokenAsync(userId, ct)
            ?? throw Refuse(
                "Connect your own GitHub account first, on your account page under Repository access. "
                + "Changes are made in your name, so the workbench needs your GitHub account to make them.");

        var baseSha = await _github.GetBranchHeadShaAsync(token, repo.Owner, repo.Name, repo.DefaultBranch, ct)
            ?? throw Refuse(
                $"'{repo.FullName}' has no commits on {repo.DefaultBranch} yet, so there is nothing to open a "
                + "pull request against. Push something to it first, then come back.");
        return (repo, token, baseSha);
    }

    /// <summary>
    /// The solution a repository holds, read from the settings the workbench
    /// saved at its root - the same file picking the repository on the page
    /// fills the form from. Null when there is no such file, when it describes
    /// a single extension rather than a solution, or when it can no longer be
    /// read (a template since deleted, say): the extension is then added as a
    /// standalone one, which is what the page does with the same repository.
    /// </summary>
    private async Task<SiblingWorkspaceContext?> ReadSavedWorkspaceAsync(
        string token, GitHubRepositorySummary repo, CancellationToken ct)
    {
        var file = await _github.GetFileAsync(
            token, repo.Owner, repo.Name, WorkspaceConfigService.FileName, repo.DefaultBranch, ct);
        if (file is null) return null;

        WorkspaceConfigImport import;
        try
        {
            import = await _configs.ParseAsync(file.Text, ct);
        }
        catch (PlanValidationException ex)
        {
            _logger.LogWarning(
                "The saved config in {RepoFullName} could not be read, so the extension is added on its own: {Errors}",
                repo.FullName, string.Join("; ", ex.Errors.Select(e => $"{e.Key}: {e.Value}")));
            return null;
        }

        if (import.Workspace is null) return null;
        return SiblingWorkspaceContext.FromSavedWorkspace(import);
    }

    /// <summary>
    /// The generated file set, read straight back out of the archive the
    /// download would have handed over. Reading the ZIP rather than teaching
    /// the generator a second output shape is deliberate: there is then exactly
    /// one description of what a generated extension contains.
    ///
    /// <para>The workspace-root files a template opts into (a .gitignore, a
    /// README stub, the shared ruleset) are left out. A standalone download
    /// carries them because the extension folder <em>is</em> the root of what
    /// the user unzips; a repository already has its own root, and committing a
    /// second copy one level down would be noise at best.</para>
    /// </summary>
    private async Task<(List<GitHubCommitFile> Files, string ArchiveName, byte[] Archive)> BuildFilesAsync(
        StandaloneExtensionPlan plan, SiblingWorkspaceContext? sibling, CancellationToken ct)
    {
        var archive = await _generation.GenerateExtensionAsync(
            plan, sibling, includeWorkspaceRootFiles: false, ct);
        await using var stream = archive.Stream;
        stream.Position = 0;

        var files = new List<GitHubCommitFile>();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            foreach (var entry in zip.Entries)
            {
                // Directory entries have an empty name; the generator writes
                // none, but a ZIP reader should not assume that.
                if (string.IsNullOrEmpty(entry.Name)) continue;
                using var entryStream = entry.Open();
                using var buffer = new MemoryStream();
                await entryStream.CopyToAsync(buffer, ct);
                files.Add(new GitHubCommitFile(entry.FullName, buffer.ToArray()));
            }
        }
        return (files, archive.FileName, stream.ToArray());
    }

    /// <summary>
    /// Points a new branch at the commit, stepping the name when it is taken.
    /// A previous attempt's branch is never moved: its pull request may already
    /// be under review.
    /// </summary>
    private async Task<string> CreateBranchAsync(
        string token, GitHubRepositorySummary repo, string folderName, string commitSha, CancellationToken ct)
    {
        var baseName = BranchPrefix + Slug(folderName);
        for (var attempt = 1; attempt <= MaxBranchAttempts; attempt++)
        {
            var branch = attempt == 1 ? baseName : $"{baseName}-{attempt}";
            if (await _github.CreateBranchAsync(token, repo.Owner, repo.Name, branch, commitSha, ct))
            {
                return branch;
            }
            _logger.LogInformation(
                "Branch {Branch} already exists on {RepoFullName}; trying the next name.", branch, repo.FullName);
        }

        throw Refuse(
            $"'{repo.FullName}' already has branches named {baseName} through {baseName}-{MaxBranchAttempts}. "
            + "Delete the old ones on GitHub, then try again.");
    }

    /// <summary>The pull request's description: what it adds, and where it came from.</summary>
    private static string BuildBody(
        StandaloneExtensionPlan plan, string extensionName, SiblingWorkspaceContext? sibling, string folderName,
        int fileCount, NamingStyle folderStyle)
    {
        var lines = new List<string>
        {
            $"Adds the **{extensionName}** extension in `{folderName}/` ({fileCount} files), "
                + $"object IDs {plan.IdRangeFrom}-{plan.IdRangeTo}.",
        };
        if (!string.IsNullOrWhiteSpace(plan.Brief))
        {
            lines.Add(plan.Brief.Trim());
        }
        if (sibling is not null)
        {
            // Only when the builder rewrote it: an older saved workspace lists no
            // folders, and the file is then left alone.
            if (sibling.ExistingFolders.Count > 0)
            {
                lines.Add($"The `{sibling.CodeWorkspaceFileNameFor(folderStyle)}` file is "
                    + (sibling.CodeWorkspaceJson is null ? "added" : "updated")
                    + " so the new folder opens with the rest of the workspace.");
            }
            if (sibling.SavedPlan is not null && sibling.SavedExtensions is { Count: > 0 })
            {
                lines.Add($"`{WorkspaceConfigService.FileName}` now lists it too, so the next extension added "
                    + "here starts after its object IDs.");
            }
        }
        lines.Add("Generated by AL Workbench.");
        return string.Join("\n\n", lines);
    }

    /// <summary>
    /// A branch-safe form of the folder name. The extension name is already
    /// letters and digits by the time it gets here, so this is a belt on top of
    /// the generator's rule rather than the rule itself.
    /// </summary>
    private static string Slug(string folderName)
    {
        var slug = new string(folderName
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')
            .ToArray())
            .Trim('-', '.');
        return slug.Length == 0 ? "extension" : slug;
    }

    private static PlanValidationException Refuse(string message) =>
        new(new Dictionary<string, string> { ["GitHubRepository"] = message });
}
