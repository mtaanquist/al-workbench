using System.IO.Compression;
using System.Xml.Linq;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Domain.ValueObjects.ObjectExplorer;
using ALDevToolbox.Endpoints;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>What publishing one build to a repository's Releases page came to.</summary>
/// <param name="Published">True when the Release exists and carries this build's files.</param>
/// <param name="Tag">The tag the build was published at, when it was.</param>
/// <param name="Url">The Release's page on GitHub, when it was published.</param>
/// <param name="Error">Why it was not published, in words a consultant can act on.</param>
public sealed record GitHubReleasePublishResult(bool Published, string? Tag, string? Url, string? Error, string? Note = null)
{
    /// <summary>Nothing was asked of us: the pipeline does not publish anywhere.</summary>
    public static readonly GitHubReleasePublishResult NotRequested = new(false, null, null, null);
}

/// <summary>
/// One of a solution's GitHub repositories, offered as somewhere to publish builds or
/// to draw them from. <paramref name="FullName"/> is the <c>owner/name</c> GitHub
/// knows it by, shown so a person with two similarly-named repositories can tell them
/// apart.
/// </summary>
public sealed record GitHubReleaseRepositoryOption(int Id, string DisplayName, string FullName);

/// <summary>
/// What the release-repository picker should show, and why it has nothing to offer
/// when it hasn't: a deployment with no GitHub App at all hides the field, while an
/// organisation that simply has not connected GitHub yet is told so.
/// </summary>
/// <param name="Options">The repositories that can be picked, possibly empty.</param>
/// <param name="DeploymentConfigured">True when this deployment has a GitHub App at all.</param>
/// <param name="IsConnected">True once an admin has connected a GitHub organisation.</param>
/// <param name="HasGitHubRepositories">True when the solution names at least one GitHub repository.</param>
public sealed record GitHubReleaseRepositoryChoices(
    IReadOnlyList<GitHubReleaseRepositoryOption> Options,
    bool DeploymentConfigured,
    bool IsConnected,
    bool HasGitHubRepositories);

/// <summary>One Release offered as something to deploy, with the app files hanging off it.</summary>
public sealed record GitHubReleaseOption(
    string Tag,
    string? Name,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<string> AppFileNames);

/// <summary>
/// GitHub Releases as the workbench uses them (issue #632), in both directions:
///
/// <list type="bullet">
/// <item><description><strong>Out.</strong> A build pipeline can name one of its
/// solution's GitHub repositories, and every successful build is then published
/// there as a Release tagged <c>v&lt;version&gt;</c> (or <c>build-&lt;number&gt;</c> when
/// its apps have different versions) with its <c>.app</c> files
/// attached.</description></item>
/// <item><description><strong>In.</strong> A release pipeline can draw from a
/// repository's Releases instead of from a build pipeline. Choosing a tag downloads
/// its <c>.app</c> files and stages them as an ordinary <see cref="OeProjectBuild"/>,
/// so delivery and every downstream reader work unchanged.</description></item>
/// </list>
///
/// <para><strong>The credential is the installation token throughout.</strong> A
/// Release is an act of the organisation, and the publish half runs inside the build
/// worker where there may be no user at all. The repository is therefore checked
/// against the connected GitHub organisation here: a repository outside it, or one
/// that is not on GitHub, is refused in words rather than attempted. The token
/// never stands in for a person's own rights: listing and staging Releases need the
/// caller to see the repository with their own GitHub account, and a build is
/// published only when the person it ran as can write to the repository (choosing
/// the repository on a pipeline asks the same of whoever saves it).</para>
///
/// <para>See <c>.design/github-integration-phase2.md</c> (#632).</para>
/// </summary>
public sealed class GitHubReleaseService
{
    private readonly AppDbContext _db;
    private readonly GitHubAppClient _github;
    private readonly GitHubConnectionService _connection;
    private readonly ProjectAccess _access;
    private readonly GitHubAccessService _githubAccess;
    private readonly IOrganizationContext _orgContext;
    private readonly PublicOrigin _publicOrigin;
    private readonly TimeProvider _clock;
    private readonly ILogger<GitHubReleaseService> _logger;
    private readonly ALDevToolbox.Services.Tools.ToolEnablement _tools;

    public GitHubReleaseService(
        AppDbContext db,
        GitHubAppClient github,
        GitHubConnectionService connection,
        ProjectAccess access,
        GitHubAccessService githubAccess,
        IOrganizationContext orgContext,
        PublicOrigin publicOrigin,
        TimeProvider clock,
        ALDevToolbox.Services.Tools.ToolEnablement tools,
        ILogger<GitHubReleaseService> logger)
    {
        _tools = tools;
        _db = db;
        _github = github;
        _connection = connection;
        _access = access;
        _githubAccess = githubAccess;
        _orgContext = orgContext;
        _publicOrigin = publicOrigin;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// The solution's GitHub repositories that sit inside the connected GitHub
    /// organisation - the ones a pipeline can publish releases to, or draw them from.
    ///
    /// <para>Empty when the organisation has connected no GitHub organisation, which
    /// is what makes the option disappear from the editors rather than appear and
    /// refuse. Reads the database only, so it renders while GitHub is down.</para>
    /// </summary>
    public async Task<IReadOnlyList<GitHubReleaseRepositoryOption>> ListRepositoryOptionsAsync(
        int projectId, CancellationToken ct = default) =>
        (await DescribeRepositoryOptionsAsync(projectId, ct)).Options;

    /// <summary>
    /// The same repositories, plus what the editors need to explain an empty list. A
    /// solution that names GitHub repositories on a deployment that has a GitHub App
    /// but no connected organisation is somebody an admin can help, so the editors say
    /// so rather than silently dropping the field.
    /// </summary>
    public async Task<GitHubReleaseRepositoryChoices> DescribeRepositoryOptionsAsync(
        int projectId, CancellationToken ct = default)
    {
        await _access.EnsureCanViewAsync(projectId, ct);

        var connection = await _connection.GetStatusAsync(ct);

        var repositories = await _db.OeProjectRepositories.AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.Provider == RepositoryProvider.GitHub)
            .OrderBy(r => r.DisplayName)
            .Select(r => new { r.Id, r.DisplayName, r.Url })
            .ToListAsync(ct);

        var options = new List<GitHubReleaseRepositoryOption>();
        if (connection.IsConnected && connection.OrgLogin is { Length: > 0 } orgLogin)
        {
            foreach (var repository in repositories)
            {
                if (!TryParseRepository(repository.Url, out var owner, out var name)) continue;
                if (!string.Equals(owner, orgLogin, StringComparison.OrdinalIgnoreCase)) continue;
                options.Add(new GitHubReleaseRepositoryOption(repository.Id, repository.DisplayName, $"{owner}/{name}"));
            }
        }

        return new GitHubReleaseRepositoryChoices(
            options, connection.DeploymentConfigured, connection.IsConnected, repositories.Count > 0);
    }

    // ── Publishing a build ──────────────────────────────────────────────────

    /// <summary>
    /// Publishes <paramref name="projectBuildId"/>'s deliverables to the Releases page
    /// of the repository its pipeline names, and records the outcome on the build (tag
    /// and URL, or the reason it did not happen) plus a "GitHub Release" section in the
    /// build log.
    ///
    /// <para><strong>This never fails a build.</strong> The <c>.app</c> files exist and
    /// download whatever GitHub says, so every refusal - a tag rule, a missing grant, an
    /// unreachable GitHub - comes back as
    /// <see cref="GitHubReleasePublishResult.Error"/> on a build that stays
    /// <c>ready</c>.</para>
    ///
    /// <para>Publishing again under a tag that already exists replaces the Release's
    /// assets and rewrites its body. The tag is never moved: a version that has shipped points at
    /// the commit it shipped from.</para>
    /// </summary>
    public async Task<GitHubReleasePublishResult> PublishBuildAsync(int projectBuildId, CancellationToken ct = default)
    {
        var build = await _db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.Id == projectBuildId)
            .Select(b => new
            {
                b.Id,
                b.OrganizationId,
                b.ProjectId,
                RepositoryId = b.Pipeline!.GithubReleaseRepositoryId,
                RepositoryUrl = b.Pipeline.GithubReleaseRepository!.Url,
                RepositoryProvider = (RepositoryProvider?)b.Pipeline.GithubReleaseRepository.Provider,
                PipelineName = b.Pipeline.Name,
                PipelineDeleted = b.Pipeline.DeletedAt != null,
                PipelineDisabled = b.Pipeline.DisabledAt != null,
                b.BcTarget,
                b.StartedByUserId,
                b.Trigger,
            })
            .FirstOrDefaultAsync(ct);

        // A preview build compiled against a Business Central version the customers
        // don't run yet, from manifests that still name the current one: a release
        // of it would install on today's environments while built for tomorrow's.
        // It is a check, so it is never tagged, whatever the pipeline names.
        if (build is null || build.RepositoryId is null || ProjectBuildTarget.IsPreview(build.BcTarget))
        {
            return GitHubReleasePublishResult.NotRequested;
        }

        // Disabling a pipeline is how a person stops a bad release going out, and a
        // build can take minutes to compile after it started: the release is checked
        // again here, at the last moment before anything reaches GitHub (#1335).
        if (build.PipelineDeleted || build.PipelineDisabled)
        {
            var stopped = NotPublished(build.PipelineDeleted ? PipelineDeletedNotPublished : PipelineDisabledNotPublished);
            await RecordOutcomeAsync(projectBuildId, stopped, ct);
            return stopped;
        }

        GitHubReleasePublishResult result;
        try
        {
            // Builds run side by side (#1137): two of them publishing the same tag to
            // one repository would race between finding the release and creating it.
            using (await PublishGate.EnterAsync(build.RepositoryId.Value, ct))
            {
                result = await TryPublishAsync(projectBuildId, build.RepositoryId.Value, build.RepositoryProvider, build.RepositoryUrl, build.StartedByUserId,
                    automated: build.Trigger == ProjectBuildTrigger.Push, ct);
            }
        }
        catch (GitHubApiException ex)
        {
            // GitHub's own words are the useful ones here - "tag creation is
            // restricted" is something a consultant can take to their admin,
            // where "the publish failed" is not.
            result = new GitHubReleasePublishResult(false, null, null, ex.Message);
        }
        catch (GitHubAppNotConfiguredException)
        {
            result = new GitHubReleasePublishResult(false, null, null,
                "This server has no GitHub App set up, so nothing could be published.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "GitHub could not be reached while publishing build {BuildId}.", projectBuildId);
            result = new GitHubReleasePublishResult(false, null, null,
                "GitHub could not be reached, so this build was not published. Build again to retry.");
        }

        await RecordOutcomeAsync(projectBuildId, result, ct);
        return result;
    }

    /// <summary>Why a build whose pipeline was disabled while it ran was not published.</summary>
    public const string PipelineDisabledNotPublished =
        "The pipeline was disabled while this build ran, so no GitHub release was made.";

    /// <summary>Why a build whose pipeline was deleted while it ran was not published.</summary>
    public const string PipelineDeletedNotPublished =
        "The pipeline was deleted while this build ran, so no GitHub release was made.";

    /// <summary>One publish per GitHub repository at a time, keyed by its repository id. Internal for tests.</summary>
    internal static readonly ALDevToolbox.Services.Workers.KeyedGate<int> PublishGate = new();

    private async Task<GitHubReleasePublishResult> TryPublishAsync(
        int projectBuildId, int repositoryId, RepositoryProvider? provider, string repositoryUrl, int? startedByUserId, bool automated,
        CancellationToken ct)
    {
        if (provider != RepositoryProvider.GitHub || !TryParseRepository(repositoryUrl, out var owner, out var name))
        {
            return NotPublished("The repository chosen for releases is not a GitHub repository.");
        }

        var connection = await _connection.GetStatusAsync(ct);
        if (connection.InstallationId is not { } installationId)
        {
            return NotPublished("No GitHub organisation is connected, so this build was not published.");
        }
        if (!string.Equals(owner, connection.OrgLogin, StringComparison.OrdinalIgnoreCase))
        {
            return NotPublished(
                $"{owner}/{name} is outside the connected GitHub organisation ({connection.OrgLogin}), so nothing was published there.");
        }

        // An app carried over unchanged from an earlier build (#1094) was released by
        // that build already, so only what this build compiled itself goes up.
        var artifacts = await _db.OeProjectBuildArtifacts.AsNoTracking()
            .Where(a => a.ProjectBuildId == projectBuildId && a.CarriedFromBuildId == null)
            .OrderBy(a => a.FileName)
            .Select(a => new { a.FileName, a.AppName, a.AppVersion, a.Content })
            .ToListAsync(ct);
        var anyCarried = await _db.OeProjectBuildArtifacts.AsNoTracking()
            .AnyAsync(a => a.ProjectBuildId == projectBuildId && a.CarriedFromBuildId != null, ct);
        if (artifacts.Count == 0)
        {
            return anyCarried
                ? new GitHubReleasePublishResult(false, null, null, null,
                    "No extension changed since the last build, so no GitHub release was made.")
                : NotPublished("This build produced no app files to publish.");
        }

        // The installation token can write to every repository in the organisation, so
        // the release goes up only when the person this build ran as can write to this one
        // on GitHub themselves. Checked here rather than only when the pipeline was saved:
        // anyone who manages the solution can start a build, and a target saved long ago
        // says nothing about who is building today.
        if (startedByUserId is not { } builderId)
        {
            return NotPublished("Nobody is recorded as starting this build, so it was not published to GitHub.");
        }
        // A build a push started runs on its authoriser's standing rather than their
        // sign-in (#1990): GitHub is asked, as the App, what their linked account may do
        // here, so an expired personal authorisation does not hold a release back.
        bool? canPush;
        if (automated)
        {
            var linked = await _githubAccess.TryGetLinkedPermissionAsync(builderId, $"{owner}/{name}", ct);
            switch (linked.Permission)
            {
                // Not the person's doing, so the reason does not name them.
                case GitHubLinkedPermission.OutsideInstallation:
                    return NotPublished(
                        $"The AL Workbench GitHub App was not given access to {owner}/{name}, so this build was not published there. An administrator of the GitHub organisation adds the repository to the App.");
                case GitHubLinkedPermission.AppNotInstalled:
                    return NotPublished(
                        $"The AL Workbench GitHub App is no longer installed for this organisation, or is suspended there, so this build was not published to {owner}/{name}.");
                case GitHubLinkedPermission.Unknown:
                    canPush = null;
                    break;
                default:
                    // Nobody linked counts as no: the message below says what to connect.
                    canPush = linked.CanWrite;
                    break;
            }
        }
        else
        {
            canPush = await _githubAccess.TryCanPushRepoAsync(builderId, $"{owner}/{name}", ct);
        }
        if (canPush is null)
        {
            return NotPublished(
                $"GitHub couldn't be reached to check that the person who started this build can publish to {owner}/{name}. Build again to retry.");
        }
        if (canPush is false)
        {
            return NotPublished(
                $"The person who started this build can't publish to {owner}/{name} on GitHub, so it was not published. They need a connected GitHub account (Account → Repository access) with write access to the repository.");
        }

        var tag = ReleaseTag(artifacts.Select(a => a.AppVersion).ToList(), projectBuildId);
        var token = await _github.GetInstallationTokenAsync(installationId, ct);
        var body = ReleaseBody(artifacts.Select(a => (a.AppName, a.AppVersion)).ToList(), projectBuildId);

        var existing = await _github.GetReleaseByTagAsync(token, owner, name, tag, ct);
        if (existing is not null && anyCarried)
        {
            // Rewriting that release would drop the files of the apps this build carried
            // over (they are not uploaded again), so a build that releases only part of the
            // solution goes under its own number instead. Happens when numbering is off.
            tag = $"build-{projectBuildId}";
            existing = await _github.GetReleaseByTagAsync(token, owner, name, tag, ct);
        }
        GitHubRelease release;
        if (existing is null)
        {
            // The tag goes on the commit this build compiled from that repository.
            var builtCommit = await _db.OeProjectBuildRepoCommits.AsNoTracking()
                .Where(c => c.ProjectBuildId == projectBuildId && c.ProjectRepositoryId == repositoryId)
                .Select(c => c.CommitHash)
                .FirstOrDefaultAsync(ct);
            // As a draft: nobody can see or deploy it until every file is on it (#1230).
            release = await _github.CreateReleaseAsync(token, owner, name, tag, tag, body, builtCommit, draft: true, ct);
        }
        else
        {
            // Back to a draft before its files come off, for the same reason.
            release = await _github.UpdateReleaseAsync(token, owner, name, existing.Id, existing.Name ?? tag, body, draft: true, ct);
            // Replace, don't append: GitHub refuses a second asset with the same
            // name, and a stale file beside a fresh one is worse than either.
            try
            {
                foreach (var asset in existing.Assets)
                {
                    await _github.DeleteReleaseAssetAsync(token, owner, name, asset.Id, ct);
                }
            }
            catch
            {
                await DiscardDraftAsync(token, owner, name, release.Id, tag);
                throw;
            }
        }

        // Without an upload address there is nowhere to put the files, and a
        // Release with no .app on it is not something to report as published.
        if (string.IsNullOrWhiteSpace(release.UploadUrl))
        {
            _logger.LogWarning(
                "GitHub created the release {Tag} on {Owner}/{Repo} but said nothing about where to upload its files.",
                tag, owner, name);
            await DiscardDraftAsync(token, owner, name, release.Id, tag);
            return new GitHubReleasePublishResult(
                false, tag, null,
                "GitHub did not say where to upload the app files, so the release was not published. Build again to retry.");
        }

        // Only a draft with every file on it is published. One that loses a file part-way
        // is deleted rather than left on the Releases page for someone to deploy (#1230).
        try
        {
            foreach (var artifact in artifacts)
            {
                await _github.UploadReleaseAssetAsync(token, release.UploadUrl, artifact.FileName, artifact.Content, ct);
            }
            release = await _github.PublishReleaseAsync(token, owner, name, release.Id, ct);
        }
        catch
        {
            await DiscardDraftAsync(token, owner, name, release.Id, tag);
            throw;
        }

        _logger.LogInformation(
            "Published build {BuildId} as the GitHub release {Tag} on {Owner}/{Repo} with {AssetCount} app file(s).",
            projectBuildId, tag, owner, name, artifacts.Count);
        return new GitHubReleasePublishResult(true, tag, release.HtmlUrl, null);
    }

    /// <summary>
    /// Deletes a draft Release whose files did not all go up, so a half-made Release is
    /// never left behind to be published or deployed (#1230). Best effort, and not
    /// cancelled with the publish: the failure that brought us here is what gets reported.
    /// </summary>
    private async Task DiscardDraftAsync(string token, string owner, string name, long releaseId, string tag)
    {
        try
        {
            await _github.DeleteReleaseAsync(token, owner, name, releaseId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is GitHubApiException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Could not delete the unfinished draft release {Tag} on {Owner}/{Repo}.", tag, owner, name);
        }
    }

    /// <summary>
    /// Stamps the outcome onto the build and appends the "GitHub Release" section to
    /// its log, so the build page can say what happened without a second call to
    /// GitHub. Both are best-effort: a build that is already <c>ready</c> must not be
    /// undone by a bookkeeping failure.
    /// </summary>
    private async Task RecordOutcomeAsync(int projectBuildId, GitHubReleasePublishResult result, CancellationToken ct)
    {
        if (result == GitHubReleasePublishResult.NotRequested) return;

        var build = await _db.OeProjectBuilds.FirstOrDefaultAsync(b => b.Id == projectBuildId, ct);
        if (build is null) return;

        build.GithubReleaseTag = result.Tag;
        build.GithubReleaseUrl = result.Url;
        build.GithubReleaseError = result.Error;

        var nextOrdering = await _db.OeProjectBuildLogs.AsNoTracking()
            .Where(l => l.ProjectBuildId == projectBuildId)
            .Select(l => (int?)l.Ordering)
            .MaxAsync(ct) ?? -1;

        _db.OeProjectBuildLogs.Add(new OeProjectBuildLog
        {
            OrganizationId = build.OrganizationId,
            ProjectBuildId = projectBuildId,
            Section = "GitHub Release",
            Content = result.Published
                ? $"Published as {result.Tag} ({result.Url})."
                : result.Error ?? result.Note ?? "Not published.",
            Ordering = nextOrdering + 1,
            CreatedAt = _clock.GetUtcNow().UtcDateTime,
        });
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The tag a build is published under: <c>v&lt;version&gt;</c> when every app has the
    /// same version, else <c>build-&lt;number&gt;</c>. Apps that each keep their own
    /// Major.Minor share only the build number, and naming the Release after one app's
    /// version would put a name on the page that the other files disagree with.
    /// </summary>
    internal static string ReleaseTag(IReadOnlyCollection<string> appVersions, int projectBuildId)
    {
        var versions = appVersions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return versions.Count == 1 ? $"v{versions[0]}" : $"build-{projectBuildId}";
    }

    /// <summary>The Release body: which apps this build produced, and where the build itself is.</summary>
    private string ReleaseBody(IReadOnlyList<(string Name, string Version)> apps, int projectBuildId)
    {
        var lines = new List<string> { "Published by AL Workbench.", string.Empty };
        foreach (var app in apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add($"- {app.Name} {app.Version}");
        }
        if (_publicOrigin.Configured is { Length: > 0 } origin)
        {
            lines.Add(string.Empty);
            lines.Add($"Build: {origin}/artifacts/build/{projectBuildId}");
        }
        return string.Join('\n', lines);
    }

    // ── Deploying from a Release ────────────────────────────────────────────

    /// <summary>
    /// The Releases a release pipeline can deploy from, newest first, each with the
    /// <c>.app</c> files attached to it. Only app files are listed: a Release carrying
    /// source archives and a changelog has nothing there this can install.
    /// </summary>
    /// <exception cref="PlanValidationException">The pipeline does not draw from GitHub Releases, or its repository is unusable.</exception>
    /// <exception cref="ProjectAccessDeniedException">The caller may not manage the solution.</exception>
    public async Task<IReadOnlyList<GitHubReleaseOption>> ListReleasesAsync(
        int releasePipelineId, CancellationToken ct = default)
    {
        var source = await ResolveSourceAsync(releasePipelineId, ct);
        var token = await _github.GetInstallationTokenAsync(source.InstallationId, ct);
        var releases = await _github.ListReleasesAsync(token, source.Owner, source.Name, ct);

        return releases
            .Select(r => new GitHubReleaseOption(
                r.TagName,
                r.Name,
                r.PublishedAt,
                r.Assets.Where(IsAppAsset).Select(a => a.Name).ToList()))
            .ToList();
    }

    /// <summary>
    /// Downloads the <c>.app</c> files attached to <paramref name="tag"/> and stages
    /// them as a <see cref="OeProjectBuild"/> — status <c>ready</c>, no pipeline, the tag
    /// recorded — so the ordinary delivery flow can publish them to Business Central.
    /// Returns the staged build's id.
    ///
    /// <para>Staging the same tag twice returns the build already staged rather than
    /// downloading it again: a second identical build in the history would make "which
    /// one did we deploy" a question with two answers. "Identical" means the same app
    /// files by name and size; a Release whose files changed since is staged again.</para>
    /// </summary>
    /// <exception cref="PlanValidationException">No such tag, or the Release carries no app files.</exception>
    /// <exception cref="ProjectAccessDeniedException">The caller may not manage the solution.</exception>
    public async Task<int> StageReleaseAsync(int releasePipelineId, string tag, CancellationToken ct = default)
    {
        var orgId = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; staging a GitHub release called outside an authenticated request.");
        // Fetches the files that will be deployed; same rule as deploying.
        await _tools.EnsureStepUpAsync(Domain.Tools.ToolKey.Releases, ct);
        var source = await ResolveSourceAsync(releasePipelineId, ct);
        // Staging is the first half of a deployment, and a disabled pipeline refuses the second (#1131).
        if (await _db.OeReleasePipelines.AsNoTracking().AnyAsync(r => r.Id == releasePipelineId && r.DisabledAt != null, ct))
        {
            throw Validation("ReleasePipeline", ObjectExplorer.Delivery.DeliveryService.DisabledRefusal);
        }
        tag = (tag ?? string.Empty).Trim();
        if (tag.Length == 0) throw Validation("Tag", "Choose a release to deploy.");

        var token = await _github.GetInstallationTokenAsync(source.InstallationId, ct);
        var release = await _github.GetReleaseByTagAsync(token, source.Owner, source.Name, tag, ct)
            ?? throw Validation("Tag", $"{source.Owner}/{source.Name} has no release tagged {tag} any more. Refresh the list and pick another.");

        var assets = release.Assets.Where(IsAppAsset).ToList();
        if (assets.Count == 0)
        {
            throw Validation("Tag", $"The release {tag} has no app files attached, so there is nothing to install.");
        }

        // Reused only while the Release still carries the same files: one fixed since it
        // was staged (a file added or uploaded again) is staged afresh, not answered with
        // the build that missed it (#1230).
        var stagedBefore = await _db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.ProjectId == source.ProjectId
                        && b.PipelineId == null
                        && b.GithubReleaseTag == tag
                        && b.GithubReleaseUrl == release.HtmlUrl)
            .OrderByDescending(b => b.Id)
            .Select(b => new { b.Id, Files = b.Artifacts.Select(a => new { a.FileName, a.SizeBytes }).ToList() })
            .ToListAsync(ct);
        var wanted = assets
            .Select(a => (a.Name, a.SizeBytes))
            .ToHashSet();
        var alreadyStaged = stagedBefore
            .Where(b => b.Files.Count == wanted.Count && b.Files.All(f => wanted.Contains((f.FileName, f.SizeBytes))))
            .Select(b => (int?)b.Id)
            .FirstOrDefault();
        if (alreadyStaged is { } existingId)
        {
            // The release link matched, so this is the same GitHub repository. Record the
            // row it was just fetched through: the build may predate the column, its old row
            // may have been removed and added back, or the solution may list the repository
            // twice. Leaving a stale id would refuse this pipeline for good (#1178).
            await _db.OeProjectBuilds
                .Where(b => b.Id == existingId && b.StagedFromRepositoryId != source.RepositoryId)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.StagedFromRepositoryId, source.RepositoryId), ct);
            _logger.LogInformation(
                "Release {Tag} on {Owner}/{Repo} is already staged as build {BuildId}.",
                tag, source.Owner, source.Name, existingId);
            return existingId;
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        var build = new OeProjectBuild
        {
            OrganizationId = orgId,
            ProjectId = source.ProjectId,
            PipelineId = null,
            StartedByUserId = _orgContext.CurrentUserId,
            Branch = null,
            Status = ProjectBuildStatus.Ready,
            GithubReleaseTag = tag,
            GithubReleaseUrl = release.HtmlUrl,
            StagedFromRepositoryId = source.RepositoryId,
            StartedAt = now,
            FinishedAt = now,
        };

        foreach (var asset in assets)
        {
            var content = await _github.DownloadReleaseAssetAsync(token, source.Owner, source.Name, asset.Id, ct);
            var (appName, appVersion) = ReadAppIdentity(asset.Name, content);
            build.Artifacts.Add(new OeProjectBuildArtifact
            {
                OrganizationId = orgId,
                FileName = asset.Name,
                AppId = BuildArtifactAppIdBackfill.ReadAppId(content),
                AppName = appName,
                AppVersion = appVersion,
                SizeBytes = content.LongLength,
                Content = content,
                CreatedAt = now,
            });
        }

        _db.OeProjectBuilds.Add(build);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Staged the GitHub release {Tag} on {Owner}/{Repo} as build {BuildId} with {AppCount} app file(s).",
            tag, source.Owner, source.Name, build.Id, assets.Count);
        return build.Id;
    }

    /// <summary>A release pipeline that draws from GitHub Releases, resolved to a repository we may act on.</summary>
    private sealed record ReleaseSource(int ProjectId, int RepositoryId, string Owner, string Name, long InstallationId);

    /// <summary>
    /// The access gate both Release-sourced calls share: the caller must be able to
    /// manage the solution, the pipeline must actually draw from Releases, its
    /// repository must be one inside the connected GitHub organisation, and the
    /// caller must be able to see that repository on GitHub with their own account.
    /// </summary>
    private async Task<ReleaseSource> ResolveSourceAsync(int releasePipelineId, CancellationToken ct)
    {
        var rp = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId && r.DeletedAt == null)
            .Select(r => new
            {
                r.ProjectId,
                r.ArtifactSource,
                r.GithubReleaseRepositoryId,
                RepositoryUrl = r.GithubReleaseRepository!.Url,
                RepositoryProvider = (RepositoryProvider?)r.GithubReleaseRepository.Provider,
                OwnerId = r.Project!.CreatedByUserId,
            })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("ReleasePipeline", "This deployment pipeline no longer exists.");

        await _access.EnsureCanManageAsync(rp.ProjectId, rp.OwnerId, ct);

        if (rp.ArtifactSource != ReleaseArtifactSource.GithubRelease)
        {
            throw Validation("ArtifactSource", "This deployment pipeline deploys builds from a build pipeline, not GitHub releases.");
        }
        // The repository row can go while the pipeline still draws from Releases:
        // removing a repository from the solution nulls it. Saying the pipeline is
        // fed from a build pipeline would send the user looking in the wrong place.
        if (rp.GithubReleaseRepositoryId is null)
        {
            throw Validation("GithubReleaseRepositoryId",
                "This deployment pipeline no longer names a repository; pick one on the deployment pipeline.");
        }
        if (rp.RepositoryProvider != RepositoryProvider.GitHub
            || !TryParseRepository(rp.RepositoryUrl, out var owner, out var name))
        {
            throw Validation("GithubReleaseRepositoryId", "The repository this deployment pipeline draws from is not a GitHub repository.");
        }

        var connection = await _connection.GetStatusAsync(ct);
        if (connection.InstallationId is not { } installationId)
        {
            throw Validation("GithubReleaseRepositoryId",
                "No GitHub organisation is connected. Connect one under Administration -> Repositories, then try again.");
        }
        if (!string.Equals(owner, connection.OrgLogin, StringComparison.OrdinalIgnoreCase))
        {
            throw Validation("GithubReleaseRepositoryId",
                $"{owner}/{name} is outside the connected GitHub organisation ({connection.OrgLogin}).");
        }
        // The installation token below can read every repository in the organisation,
        // so whoever asks must be able to see this one on GitHub themselves; managing
        // the solution that names it is not enough (.design/github-integration.md).
        var canSee = _orgContext.CurrentUserId is { } userId
            ? await _githubAccess.TryCanAccessRepoAsync(userId, $"{owner}/{name}", ct)
            : false;
        if (canSee is null)
        {
            throw Validation("GithubReleaseRepositoryId",
                $"GitHub couldn't be reached to check your access to {owner}/{name}. Try again in a few minutes.");
        }
        if (canSee is false)
        {
            throw Validation("GithubReleaseRepositoryId",
                $"Your GitHub account doesn't have access to {owner}/{name}. Connect your GitHub account under Account → Repository access, or ask an owner of the repository for access, then try again.");
        }

        return new ReleaseSource(rp.ProjectId, rp.GithubReleaseRepositoryId.Value, owner, name, installationId);
    }

    // ── Shared helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Splits an https clone or browse URL into <c>owner</c> and repository name.
    /// False for anything that is not a github.com URL naming both.
    /// </summary>
    public static bool TryParseRepository(string? url, out string owner, out string name)
    {
        owner = string.Empty;
        name = string.Empty;
        if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;

        var host = uri.Host.ToLowerInvariant();
        if (host is not ("github.com" or "www.github.com")) return false;

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return false;

        owner = segments[0];
        name = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];
        return owner.Length > 0 && name.Length > 0;
    }

    /// <summary>
    /// Whether two repository links name the same GitHub repository, however they were
    /// typed (www., a .git ending, a trailing path, letter case). False when either is not
    /// a GitHub link. A solution may list one repository twice (#1178).
    /// </summary>
    public static bool IsSameRepository(string? first, string? second) =>
        TryParseRepository(first, out var firstOwner, out var firstName)
        && TryParseRepository(second, out var secondOwner, out var secondName)
        && string.Equals(firstOwner, secondOwner, StringComparison.OrdinalIgnoreCase)
        && string.Equals(firstName, secondName, StringComparison.OrdinalIgnoreCase);

    /// <summary>A Release asset the workbench can install: a compiled extension, not a packaging by-product.</summary>
    private static bool IsAppAsset(GitHubReleaseAsset asset) =>
        asset.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
        && !asset.Name.EndsWith(".dep.app", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The app's name and version, read from the <c>NavxManifest.xml</c> inside the
    /// <c>.app</c> when it can be, from the <c>Publisher_Name_Version.app</c> file-name
    /// convention when it cannot, and from the bare file name when that fails too.
    ///
    /// <para>The manifest is read directly rather than through the full package reader:
    /// staging wants two strings, and parsing every symbol in a base-app-sized package
    /// to get them would be minutes of work for nothing.</para>
    /// </summary>
    internal static (string AppName, string AppVersion) ReadAppIdentity(string fileName, byte[] content)
    {
        try
        {
            // A .app is a zip behind a 40-byte NAVX header.
            const int navxPrefix = 40;
            if (content.Length > navxPrefix)
            {
                using var stream = new MemoryStream(content, navxPrefix, content.Length - navxPrefix, writable: false);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                var entry = archive.Entries.FirstOrDefault(
                    e => e.Name.Equals("NavxManifest.xml", StringComparison.OrdinalIgnoreCase));
                if (entry is not null)
                {
                    using var manifestStream = entry.Open();
                    var app = XDocument.Load(manifestStream).Root?.Element("App");
                    var name = app?.Attribute("Name")?.Value;
                    var version = app?.Attribute("Version")?.Value;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(version))
                    {
                        return (name!, version!);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or NotSupportedException)
        {
            // Not a shape we can read; the file name still says something useful.
        }

        // Publisher_Name_Version.app — what the AL compiler emits.
        var bare = fileName.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : fileName;
        var parts = bare.Split('_');
        return parts.Length >= 3
            ? (string.Join('_', parts[1..^1]), parts[^1])
            : (bare, string.Empty);
    }

    private static GitHubReleasePublishResult NotPublished(string reason) => new(false, null, null, reason);

    private static PlanValidationException Validation(string field, string message) =>
        new(new Dictionary<string, string> { [field] = message });
}
