using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Gateways;
using Microsoft.EntityFrameworkCore;
using ALDevToolbox.Services.ObjectExplorer.Import;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// The project-build pipeline core. For one project it clones each repository,
/// discovers every extension's <c>app.json</c>, resolves and downloads the
/// matching Microsoft symbols (auto-importing the parent BC release inline when
/// the catalogue lacks it), compiles each extension with <c>alc</c> in dependency
/// order (source embedded), and returns the compiled <c>.app</c>s as
/// <see cref="AppFileUpload"/>s ready for the existing ingest seam plus a per-app
/// <see cref="OeProjectBuildResult"/> report. Partial failures are isolated — one
/// repo or extension that can't be cloned/compiled fails only itself. See
/// <c>.design/object-explorer-project-builds.md</c>.
///
/// <para>
/// Run by a <see cref="ProjectBuildWorker"/> inside the submitter's org scope. The
/// IO (git clone, artifact download, <c>alc</c>) sits behind
/// <see cref="IProcessRunner"/> / <see cref="BcArtifactService"/> /
/// <see cref="AlCompilerProvisioner"/> so the orchestration and the pure helpers
/// (manifest parse, app discovery, dependency ordering) are unit-testable. Every
/// transient artefact lives under one temp build root deleted in
/// <c>finally</c>; the compiled <c>.app</c> bytes are buffered into memory so the
/// returned uploads outlive the root.
/// </para>
/// </summary>
public sealed class ProjectBuildService
{
    /// <summary>Temp-dir prefix for a build root, mirroring the <c>oe-artifact-</c> / <c>oe-dvd-</c> convention.</summary>
    public const string TempPrefix = "oe-build-";

    /// <summary>
    /// What a build that finds no compiler says. Shown on the build row to whoever pressed
    /// Build, so it names no feed or setting; the log line beside it carries those (#1580).
    /// </summary>
    internal const string CompilerMissingMessage =
        "The tool that compiles AL isn't installed on this server yet. Ask whoever runs AL Workbench to check it can reach the internet, then try again.";

    /// <summary>
    /// Hard ceiling for a discovery clone — a stalled remote becomes a logged
    /// failure, not a hang. Discovery fetches only trees + app.json blobs (no
    /// working-tree checkout), so this is ample even for repos whose history is
    /// bloated by committed binaries.
    /// </summary>
    private static readonly TimeSpan DiscoveryCloneTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Default build-clone ceiling; generous because a build clones the full working tree, which can be gigabytes when <c>.alpackages</c> binaries are committed. Override via <c>OE_BUILD_CLONE_TIMEOUT_MINUTES</c>.</summary>
    private const int DefaultBuildCloneTimeoutMinutes = 30;

    /// <summary>The build-clone ceiling (env-overridable). git's low-speed abort (~60s) catches genuine stalls; this only backstops a stuck process.</summary>
    private static TimeSpan BuildCloneTimeout() =>
        MinutesOrDefault(Environment.GetEnvironmentVariable("OE_BUILD_CLONE_TIMEOUT_MINUTES"), DefaultBuildCloneTimeoutMinutes);

    /// <summary>Default ceiling for compiling one extension. Override via <c>OE_BUILD_COMPILE_TIMEOUT_MINUTES</c>.</summary>
    private const int DefaultCompileTimeoutMinutes = 30;

    /// <summary>
    /// The ceiling for one <c>alc</c> run (env-overridable). A compiler that never exits
    /// would hold one of the build workers, and the build slot with it, until a restart
    /// (#1132, #1137); past this it is killed and that extension fails.
    /// </summary>
    private static TimeSpan CompileTimeout() =>
        MinutesOrDefault(Environment.GetEnvironmentVariable("OE_BUILD_COMPILE_TIMEOUT_MINUTES"), DefaultCompileTimeoutMinutes);

    /// <summary>
    /// The ceiling for a git command that only reads the clone (diff, log, merge-base,
    /// show, symbolic-ref). These take seconds; the bound only stops a stuck one from
    /// holding a build worker (#1132).
    /// </summary>
    private static readonly TimeSpan LocalGitTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// For a git call that only reads the clone: it carries no credential, so it must not
    /// prompt or fetch a missing object, and fails with git's own reason instead.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> LocalGitEnv = new Dictionary<string, string>
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GIT_NO_LAZY_FETCH"] = "1",
    };

    /// <summary><paramref name="raw"/> as a positive number of minutes, else <paramref name="defaultMinutes"/>.</summary>
    internal static TimeSpan MinutesOrDefault(string? raw, int defaultMinutes) =>
        int.TryParse(raw, out var m) && m > 0 ? TimeSpan.FromMinutes(m) : TimeSpan.FromMinutes(defaultMinutes);

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ProjectAccess _access;
    private readonly BcArtifactService _artifacts;
    private readonly BcArtifactCache _artifactCache;
    private readonly ReleaseImportService _importer;
    private readonly AlCompilerProvisioner _compiler;
    private readonly AlSymbolFeedResolver _symbolFeeds;
    private readonly CloneCredentialResolver _credentials;
    private readonly IProcessRunner _processRunner;
    private readonly TimeProvider _clock;
    private readonly ILogger<ProjectBuildService> _logger;

    /// <summary>
    /// The build queue, so a build can give up its place while it waits on another
    /// import (#1180). Optional so a test, or any caller that builds this service by
    /// hand, can run a build without one; in the app it is always injected.
    /// </summary>
    private readonly ProjectBuildQueue? _buildQueue;

    /// <summary>
    /// Where a build keeps the Git LFS files it downloads for the next build of the same
    /// repository. Optional for the same reason as the queue: without it, each build
    /// downloads its repositories' LFS files into the clone.
    /// </summary>
    private readonly GitLfsCache? _lfsCache;

    public ProjectBuildService(
        AppDbContext db,
        IOrganizationContext orgContext,
        ProjectAccess access,
        BcArtifactService artifacts,
        BcArtifactCache artifactCache,
        ReleaseImportService importer,
        AlCompilerProvisioner compiler,
        AlSymbolFeedResolver symbolFeeds,
        CloneCredentialResolver credentials,
        IProcessRunner processRunner,
        TimeProvider clock,
        ILogger<ProjectBuildService> logger,
        ProjectBuildQueue? buildQueue = null,
        GitLfsCache? lfsCache = null)
    {
        _buildQueue = buildQueue;
        _lfsCache = lfsCache;
        _db = db;
        _orgContext = orgContext;
        _access = access;
        _artifacts = artifacts;
        _artifactCache = artifactCache;
        _importer = importer;
        _compiler = compiler;
        _symbolFeeds = symbolFeeds;
        _credentials = credentials;
        _processRunner = processRunner;
        _clock = clock;
        _logger = logger;
    }

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organization in scope; ProjectBuildService called outside an authenticated request.");

    /// <summary>
    /// Builds <paramref name="projectId"/> into the already-created ingesting
    /// Release <paramref name="releaseId"/>: clone → discover → resolve symbols →
    /// compile. Finalises the Release's label and parent pointer, then returns the
    /// compiled uploads and the per-app report. Throws only on whole-build failures
    /// (project gone, compiler unavailable, no apps found, symbols unresolvable) —
    /// per-app problems come back as <c>failed</c> results, not exceptions.
    /// </summary>
    public async Task<ProjectBuildOutcome> BuildAsync(
        int projectId, int releaseId, ProjectBuildOptions? options = null, CancellationToken ct = default)
    {
        options ??= ProjectBuildOptions.Manual;
        RequireOrganizationId();
        var project = await _db.OeProjects.AsNoTracking()
            .Where(c => c.Id == projectId && c.DeletedAt == null)
            .Include(c => c.Repositories)
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException($"Project {projectId} not found for build.");

        // The first-class build row the importer created and linked to this
        // release. The clone/changelog/log/artifact provenance hangs off it. Null
        // only for a release without a ProjectBuild (legacy / synthetic) — the new
        // persistence then no-ops, leaving the old per-app report as the record.
        var build = await _db.OeProjectBuilds
            .FirstOrDefaultAsync(b => b.ReleaseId == releaseId, ct);
        // The automation settings are checked on the first run only: a Retry or Recover
        // symbols is a person's own choice, made and run as them. Whether the pipeline was
        // deleted or disabled is checked on every pickup - a first run, a build resumed
        // after a restart, a Retry or a Recover symbols - because each can wait in the
        // queue, and the page promises a disabled pipeline won't build (#1335).
        // Such a first run is also the one that clones with the GitHub App rather than
        // with the person's own credentials (#1990); a rerun is a person's, and clones as them.
        var automated = build is { Trigger: ProjectBuildTrigger.Push or ProjectBuildTrigger.PreviewCheck, FinishedAt: null };
        if (automated)
        {
            await EnsureAutomationStillOnAsync(build!, project.CreatedByUserId, ct);
            await EnsureAutomationCanCloneAsync(project, ct);
        }
        else if (build is { PipelineId: not null })
        {
            await EnsurePipelineStillBuildsAsync(build, project.CreatedByUserId, ct);
        }
        if (build is not null)
        {
            build.Status = ProjectBuildStatus.Building;
            build.BuildingStartedAt = _clock.GetUtcNow().UtcDateTime;
            // A rerun starts clean: the earlier attempt's reason is no longer the build's.
            build.FailureMessage = null;
            await _db.SaveChangesAsync(ct);
            // A push may have moved this build onto its own commit between the read
            // above and the save (ProjectBuildImporter.StartPushBuildAsync). That move
            // only lands on a queued row, so once this one says building, the commit
            // read now is the one it builds.
            if (build.Trigger == ProjectBuildTrigger.Push)
            {
                await _db.Entry(build).ReloadAsync(ct);
            }
        }

        // The build row carries the target it was started with (so a restart-resumed
        // job builds the same thing). An explicit target in the options wins, which is
        // how a caller with no pipeline asks for one.
        if (options.Target == BcBuildTarget.Current && build is not null)
        {
            options = options with { Target = ProjectBuildTarget.ToBuildTarget(build.BcTarget) };
        }
        else if (build is not null && ProjectBuildTarget.ToBuildTarget(build.BcTarget) != options.Target)
        {
            // Every guard (publishing, deploying, symbols) reads the row, so the row has
            // to say what was actually built.
            build.BcTarget = options.Target switch
            {
                BcBuildTarget.NextMinor => ProjectBuildTarget.NextMinor,
                BcBuildTarget.NextMajor => ProjectBuildTarget.NextMajor,
                _ => ProjectBuildTarget.Current,
            };
            await _db.SaveChangesAsync(ct);
        }

        // A build started by a push checks the pushed repository out at the push's own
        // commit, through the same option a pull-request build uses for its head. The
        // row carries it so a restart-resumed job builds the same commit (#1079).
        if (build is { Trigger: ProjectBuildTrigger.Push, HeadSha.Length: > 0, HeadRepositoryId: { } pushedRepositoryId }
            && options.HeadSha is null)
        {
            options = options with { RepositoryId = pushedRepositoryId, HeadSha = build.HeadSha };
        }

        // A second run of the same build (Retry, symbol recovery, a restart resume)
        // builds the commits its first run cloned, not wherever the branches are now.
        // The build number, and with it every app's version, belongs to that code: a
        // rerun that picked up later commits would ship different apps under a version
        // environments already have, and they would never be offered it (#1110).
        if (build is not null && build.Trigger != ProjectBuildTrigger.PullRequest && options.PinnedCommits is null)
        {
            var earlier = await _db.OeProjectBuildRepoCommits.AsNoTracking()
                .Where(c => c.ProjectBuildId == build.Id && c.ProjectRepositoryId != null && c.CommitHash != "")
                .OrderBy(c => c.Id)
                .Select(c => new { RepositoryId = c.ProjectRepositoryId!.Value, c.CommitHash })
                .ToListAsync(ct);
            if (earlier.Count > 0)
            {
                // A run that recorded its commits more than once keeps the latest.
                options = options with
                {
                    PinnedCommits = earlier
                        .GroupBy(c => c.RepositoryId)
                        .ToDictionary(g => g.Key, g => g.Last().CommitHash),
                };
            }
        }

        // A next-major build compiles with the newest beta compiler, because the
        // stable one may not read the next major's symbols; everything else keeps
        // the stable compiler every build has used.
        // The lease keeps the compiler on the volume while this build uses it: another
        // build may bring in a newer beta meanwhile (#1137).
        using var compilerLease = await _compiler.UseAsync(prerelease: options.Target == BcBuildTarget.NextMajor, ct);
        if (compilerLease is null)
        {
            // The person who pressed Build can't act on the feed or the network; the log is for whoever can (#1580).
            _logger.LogWarning("The AL compiler is not installed and could not be downloaded from NuGet; check the server's outbound access.");
            throw new InvalidOperationException(CompilerMissingMessage);
        }
        var compiler = compilerLease.Value;

        var buildRoot = Path.Combine(Path.GetTempPath(), TempPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(buildRoot);
        var results = new List<BuildAppResult>();
        var logs = new List<PendingLog>();
        // Compiler diagnostics as rows, not only as log text - the build page
        // counts them and the pull-request check run draws each one against its
        // own line (#627).
        var diagnostics = new List<PendingDiagnostic>();
        try
        {
            // 1. Clone every repo. A clone failure fails only that repo.
            // A pipeline build (manual or the nightly preview check) checks out the
            // branch its pipeline watches; a pull-request build keeps its own head and
            // ignores it (#963).
            var branch = build is not null && build.Trigger != ProjectBuildTrigger.PullRequest ? build.Branch : null;
            var clones = await CloneRepositoriesAsync(project, buildRoot, results, logs, options, branch, automated, ct);

            // A build of the default branch records which branch that was, so the
            // pipeline can name it. A pull-request build is labelled by its head ref.
            // A rerun builds its first run's commits, so it keeps the first run's answer,
            // even when that was none: today's default may not be where those commits came
            // from (the deployment branch rule reads it, #1129, #1193).
            if (build is not null && build.Branch is null && build.Trigger != ProjectBuildTrigger.PullRequest
                && options.PinnedCommits is null)
            {
                var names = clones.Select(c => c.Branch).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
                build.DefaultBranch = names.Count == 0 ? null : Truncate(string.Join(", ", names), 250);
            }

            // Record the per-repo commit set + changelog while the clones are still
            // on disk (the changelog runs `git log` against them). Best-effort: a
            // provenance failure never sinks the build.
            if (build is not null)
            {
                await PersistRepoProvenanceAsync(build, project, clones, logs, ct);
            }

            // 2. Discover extensions across the successful clones.
            var discovered = new List<DiscoveredApp>();
            var testApps = new List<string>();
            foreach (var clone in clones)
            {
                foreach (var projectDir in DiscoverAppProjectDirs(clone.Dir))
                {
                    var manifest = TryReadManifest(projectDir);
                    if (manifest is null)
                    {
                        results.Add(new BuildAppResult(Path.GetFileName(projectDir), string.Empty,
                            ProjectBuildResultStatus.Failed, "Could not read app.json in this folder.",
                            RepoUrl: clone.Url, CommitSha: clone.CommitSha, CommitDate: clone.CommitDate));
                        continue;
                    }
                    if (AppJsonManifestParser.IsTestApp(manifest))
                    {
                        testApps.Add(string.IsNullOrWhiteSpace(manifest.Name) ? Path.GetFileName(projectDir) : manifest.Name);
                        continue;
                    }
                    discovered.Add(new DiscoveredApp(projectDir, manifest, clone));
                }
            }
            if (testApps.Count > 0)
            {
                logs.Add(new PendingLog(null, "Build", DescribeSkippedTestApps(testApps)));
            }
            if (discovered.Count == 0)
            {
                throw new InvalidOperationException(DescribeNothingToBuild(results));
            }

            // 2b. Narrow to the extensions the user picked in the "New build"
            //     dialog (null selection = build everything, the default). A note
            //     in the log explains why the output is smaller than the repos.
            var selectedIds = ParseSelectedAppIds(build?.RequestedAppIdsJson);
            if (selectedIds is not null)
            {
                var kept = FilterBySelection(discovered, selectedIds);
                var skipped = discovered.Count - kept.Count;
                if (kept.Count == 0)
                {
                    throw new InvalidOperationException(
                        "None of the selected extensions were found in the repositories. They may have moved or been removed since the build was requested.");
                }
                if (skipped > 0)
                {
                    logs.Add(new PendingLog(null, "Build",
                        $"Compiling {kept.Count} of {discovered.Count} discovered extension(s); {skipped} were excluded by the build's selection."));
                }
                discovered = kept;
            }

            // 2b'. A shared extension's build keeps each app's folder as it was committed,
            //      before 2c and 2d write versions into the clone, so New Workspace can copy
            //      it into a customer's repository without asking GitHub (#1921).
            var sources = build is not null && project.Kind == ProjectKind.SharedExtension
                    && MayNumberApps(build.PipelineId, build.Trigger, options.Target)
                ? CaptureSources(discovered, logs)
                : new Dictionary<string, PendingSource>(StringComparer.Ordinal);

            // 2c. On a pipeline that publishes only what changed, find the apps with no
            //     change since the pipeline last produced them. They keep that earlier
            //     version (written into the clone so the app.json agrees), and the build
            //     carries the earlier .app without compiling it again (#1094, #1140).
            var settings = build is not null && MayNumberApps(build.PipelineId, build.Trigger, options.Target)
                ? await ReadPipelineBuildSettingsAsync(_db, build.PipelineId!.Value, ct)
                : null;
            var carried = new Dictionary<string, CarriedApp>(StringComparer.Ordinal);
            if (settings is { ChangedAppsOnly: true })
            {
                carried = await FindUnchangedAppsAsync(build!, discovered, settings.PublishesToGitHub, logs, ct);
                discovered = discovered
                    .Select(d => carried.TryGetValue(NormalizeAppId(d.Manifest.Id), out var c)
                        ? d with { Manifest = d.Manifest with { Version = c.Version } }
                        : d)
                    .ToList();
            }

            // 2d. Number the apps: the build's number goes into the third part of each
            //     version, in this build's own copy of the repository only. Before the
            //     compile so the .app, its file name and every record of it agree.
            if (settings is { AutoVersion: true })
            {
                var numbered = StampBuildNumber(
                    discovered.Where(d => !carried.ContainsKey(NormalizeAppId(d.Manifest.Id))).ToList(), build!.Id, logs);
                var byDir = numbered.ToDictionary(d => d.ProjectDir, StringComparer.Ordinal);
                discovered = discovered.Select(d => byDir.GetValueOrDefault(d.ProjectDir) ?? d).ToList();
            }

            // 3. Resolve the target BC version + country, download Microsoft symbols.
            var country = ResolveCountry(project.DefaultArtifactCountry);
            var target = SelectBuildTarget(discovered.Select(d => d.Manifest).ToList())
                ?? throw new InvalidOperationException(
                    "None of the extensions declare an 'application' (or 'platform') version, so the matching Business Central symbols can't be resolved.");

            // Read before the artifact, so a solution that stores its own Business Central
            // symbols can build a version Microsoft no longer publishes.
            var supplemental = await LoadSupplementalSymbolsAsync(projectId, ct);
            ResolvedArtifact? resolved;
            string? storedBaseMajorMinor = null;
            if (options.Target == BcBuildTarget.Current)
            {
                var raised = target.RaisedBy is not null
                    ? await _artifacts.ResolveOnPremAsync(country, target.MajorMinor, ct)
                    : null;
                if (raised is not null)
                {
                    resolved = raised;
                    logs.Add(new PendingLog(null, "Build",
                        $"Building against Business Central {target.MajorMinor} rather than {target.DeclaredMajorMinor} from app.json, "
                        + $"because the extensions depend on {target.RaisedBy!.Name} {target.RaisedBy.Version}."));
                }
                else
                {
                    resolved = await _artifacts.ResolveOnPremAsync(country, target.DeclaredMajorMinor, ct);
                    if (resolved is null)
                    {
                        // Microsoft no longer publishes this version (or never did for the
                        // country): the solution's stored symbols stand in for it when they
                        // carry the base apps of that version, else the build cannot start.
                        var stored = StoredBaseSymbols(supplemental);
                        if (stored is null || !IsSameMajorAtLeast(stored, target.DeclaredMajorMinor))
                        {
                            var found = stored is null ? "" : $" The solution stores Business Central {stored} symbols, which do not match.";
                            throw new InvalidOperationException(
                                $"No Business Central artifact matched application {target.DeclaredMajorMinor} for country '{country}'.{found} "
                                + "Check the version and country, or upload that version's Microsoft symbols (System and Base Application) on the solution's Symbols tab to build against them.");
                        }
                        storedBaseMajorMinor = stored;
                        logs.Add(new PendingLog(null, "Build",
                            $"Microsoft publishes no Business Central {target.DeclaredMajorMinor} ({country}) symbols, "
                            + $"so this build uses the Business Central {stored} symbols stored on this solution."));
                    }
                    else if (target.RaisedBy is not null)
                    {
                        // A cumulative update Microsoft has not published as an artifact for
                        // this country yet: build against app.json rather than not at all.
                        logs.Add(new PendingLog(null, "Build",
                            $"The extensions depend on {target.RaisedBy.Name} {target.RaisedBy.Version}, but there is no Business Central {target.MajorMinor} ({country}) "
                            + $"to build against yet, so this build uses {target.DeclaredMajorMinor} from app.json and {target.RaisedBy.Name} may be reported missing."));
                    }
                }
            }
            else
            {
                // The manifests are left as they are: the build compiles the code
                // as it stands against the next version's symbols, which is the point.
                var nextName = options.Target == BcBuildTarget.NextMajor ? "next major" : "next minor";
                resolved = await _artifacts.ResolveTargetAsync(country, options.Target, ct)
                    ?? throw new InvalidOperationException(
                        $"Microsoft has not published a preview of the {nextName} Business Central version for country '{country}' yet.");
                logs.Add(new PendingLog(null, "Build",
                    $"Building against the {nextName} Business Central version: preview build {resolved.Version} ({country}) "
                    + $"from Microsoft's insider artifacts, compiled with AL compiler {compiler.Version}. "
                    + "The extensions' app.json files are not changed."));
            }

            // Stamped now rather than when the build finishes: a preview build that
            // fails to compile is the expected outcome, and it still has to say which
            // Business Central build it failed against.
            var targetMajorMinor = resolved?.MajorMinor ?? storedBaseMajorMinor ?? target.DeclaredMajorMinor;
            if (build is not null && resolved is not null)
            {
                build.BcArtifactVersion = resolved.Version;
                await _db.SaveChangesAsync(ct);
            }

            var symbolsDir = Path.Combine(buildRoot, "symbols");
            Directory.CreateDirectory(symbolsDir);
            // Kept between builds, so the next build of this version reads it from disk (#1140).
            using var artifactLease = resolved is null ? null : await _artifactCache.GetAsync(
                resolved.ApplicationUrl,
                token => _artifacts.DownloadArtifactSetAsync(resolved.ApplicationUrl, token),
                ct);
            var download = artifactLease?.Value;
            int? parentReleaseId;
            IReadOnlyList<ResolvedSymbolPackage> fromFeeds = [];
            var sharedDependencies = new List<ResolvedBuildArtifact>();
            try
            {
                try
                {
                    if (download is not null) ExtractArtifactSymbols(download, symbolsDir);
                }
                catch (InvalidDataException)
                {
                    // A zip that cannot be read would fail every later build of this
                    // version too; drop it so the next one downloads it again.
                    artifactLease!.Discard();
                    throw;
                }
                CopyCommittedSymbols(clones.Select(c => c.Dir).ToList(), symbolsDir);
                // Whatever is still missing comes from Microsoft's public symbol
                // feeds, then from the organisation's own earlier builds (#901).
                // Stored uploads are read first so neither fetches an app the
                // operator has deliberately supplied.
                fromFeeds = await ResolveDependencySymbolsAsync(projectId, discovered, supplemental, symbolsDir, targetMajorMinor, country, logs, sharedDependencies, ct);
                // Operator-supplied symbols (the manual-symbols recovery path) are
                // written last so they win over a stale committed/artifact/feed/build
                // copy of the same package — the upload is the deliberate fix.
                await WriteSupplementalSymbolsAsync(projectId, supplemental, symbolsDir, ct);
                // 4. Auto-import the parent BC release inline (best-effort) so
                //    cross-release references into Base App resolve. Reuses the
                //    artifact we already downloaded. A preview check indexes no
                //    objects of its own (#1140), so it has no references to resolve:
                //    it links the catalogue's preview when there is one and imports
                //    nothing.
                //    Built from stored symbols, there is no Microsoft release to link.
                parentReleaseId = resolved is null || download is null ? null
                    : options.Target == BcBuildTarget.Current
                        ? await EnsureParentReleaseAsync(resolved, download, releaseId, ct)
                        : await ExistingParentReleaseAsync(resolved, ct);
            }
            finally
            {
                artifactLease?.Dispose();
            }

            // 4b. Put each vendor package the feeds resolved into the Object
            //     Explorer, once per (app id, version), so our code's references
            //     into it resolve (#901, Part 4). Best-effort, like the parent. Not
            //     for a preview check, which has no references to resolve (#1140).
            IReadOnlyList<int> dependencyReleaseIds = options.Target == BcBuildTarget.Current
                ? await EnsureVendorReleasesAsync(fromFeeds, symbolsDir, parentReleaseId, releaseId, logs, ct)
                : [];

            // 5. Compile each extension in dependency order; a compiled sibling
            //    becomes a symbol for the apps that depend on it.
            var uploads = new List<AppFileUpload>();
            var artifacts = new List<PendingArtifact>();
            List<StoredSymbolPackage>? storedSymbols = null;
            List<InstalledAppFact>? installedApps = null;

            // Puts an unchanged app's earlier .app into this build in place of a new
            // one: into the symbols folder for the apps that depend on it, the upload
            // and the build's artifacts. The log line is given the earlier file's name.
            async Task<bool> CarryEarlierAppAsync(DiscoveredApp app, CarriedApp earlier, Func<string, string> logLine)
            {
                var kept = await _db.OeProjectBuildArtifacts.AsNoTracking()
                    .Where(a => a.Id == earlier.ArtifactId)
                    .Select(a => new { a.FileName, a.AppVersion, a.RuntimeVersion, a.Content })
                    .FirstOrDefaultAsync(ct);
                if (kept is null)
                {
                    // The earlier build was removed while this one ran. Building again
                    // finds no earlier build and gives the app a new version.
                    results.Add(new BuildAppResult(app.Manifest.Name, app.Manifest.Id,
                        ProjectBuildResultStatus.Failed,
                        $"The earlier build of {app.Manifest.Name} was removed while this one ran. Build again.",
                        RepoUrl: app.Repo.Url, CommitSha: app.Repo.CommitSha, CommitDate: app.Repo.CommitDate));
                    return false;
                }
                await File.WriteAllBytesAsync(Path.Combine(symbolsDir, SafeAppFileName(app.Manifest)), kept.Content, ct);
                uploads.Add(new AppFileUpload(
                    FileName: kept.FileName,
                    AppStream: new MemoryStream(kept.Content, writable: false),
                    SourceZipStream: null));
                // Deliver exactly the .app the earlier build produced, so an
                // environment already on it sees the same version and skips it.
                artifacts.Add(new PendingArtifact(kept.FileName, BuildArtifactAppIdBackfill.CanonicalAppId(app.Manifest.Id), app.Manifest.Name,
                    kept.AppVersion, kept.RuntimeVersion, kept.Content, earlier.OriginBuildId));
                logs.Add(new PendingLog(app.Repo.RepositoryId, $"Compile: {app.Manifest.Name}", logLine(kept.FileName)));
                results.Add(new BuildAppResult(app.Manifest.Name, app.Manifest.Id,
                    ProjectBuildResultStatus.Compiled, null,
                    RepoUrl: app.Repo.Url, CommitSha: app.Repo.CommitSha, CommitDate: app.Repo.CommitDate));
                return true;
            }

            // Extensions that declare .NET types (on-premises only) compile with the
            // .NET Framework reference assemblies and their repository's .netpackages on
            // the probing paths, and, where the current compiler would take the .NET
            // runtime's System.* assemblies instead, with the last compiler that does not.
            // Only the extensions this build compiles: an unchanged one is carried as it is.
            var dotNetApps = discovered
                .Where(d => !(carried.TryGetValue(NormalizeAppId(d.Manifest.Id), out var c) && !c.CompileFirst))
                .Where(d => DotNetAssemblyProbing.DeclaresDotNet(d.ProjectDir))
                .Select(d => d.ProjectDir).ToHashSet(StringComparer.Ordinal);
            var frameworkAssemblies = dotNetApps.Count > 0 ? await _compiler.EnsureFrameworkReferenceAssembliesAsync(ct) : null;
            // A preview build keeps its beta compiler: the point is to compile against
            // the next version's symbols, which the older compiler may not read.
            var mayFallBack = options.Target == BcBuildTarget.Current;
            using var frameworkCompilerLease = mayFallBack && discovered.Any(d => dotNetApps.Contains(d.ProjectDir)
                    && DotNetAssemblyProbing.NeedsFrameworkAssemblyCompiler(d.Manifest, compiler))
                ? await _compiler.UseVersionAsync(AlCompilerProvisioner.FrameworkAssemblyCompilerVersion, ct)
                : null;

            foreach (var app in TopologicalOrder(discovered))
            {
                ct.ThrowIfCancellationRequested();
                carried.TryGetValue(NormalizeAppId(app.Manifest.Id), out var earlier);
                if (earlier is { CompileFirst: false })
                {
                    // Unchanged, and so is every sibling it depends on: compiling it again
                    // would only produce what the earlier build already did, so its .app is
                    // used as it is (#1140).
                    await CarryEarlierAppAsync(app, earlier, file =>
                        $"Not compiled: nothing in it or in the extensions it depends on changed since build #{earlier.OriginBuildId}, so this build uses that build's {file}.");
                    continue;
                }

                var appCompiler = compiler;
                var probingPaths = new List<string>();
                var compileNotes = new List<string>();
                if (dotNetApps.Contains(app.ProjectDir))
                {
                    if (frameworkAssemblies is not null) probingPaths.Add(frameworkAssemblies);
                    else compileNotes.Add("The .NET Framework reference assemblies could not be downloaded, so .NET types are looked up only in the repository's .netpackages folders.");
                    probingPaths.AddRange(DotNetAssemblyProbing.NetPackagesFolders(app.ProjectDir, app.Repo.Dir));
                    if (mayFallBack && DotNetAssemblyProbing.NeedsFrameworkAssemblyCompiler(app.Manifest, compiler))
                    {
                        if (frameworkCompilerLease is not null)
                        {
                            appCompiler = frameworkCompilerLease.Value;
                            compileNotes.Add($"Compiled with AL compiler {appCompiler.Version} rather than {compiler.Version}, "
                                + "because the newer compiler cannot find .NET Framework types such as System.Data.SqlClient.");
                        }
                        else
                        {
                            compileNotes.Add($"AL compiler {AlCompilerProvisioner.FrameworkAssemblyCompilerVersion} could not be installed, so this used {compiler.Version}, "
                                + "which cannot find some .NET Framework types such as System.Data.SqlClient.");
                        }
                    }
                }
                var (compiled, compileLog) = await CompileAsync(app, symbolsDir, appCompiler, probingPaths, compileNotes, ct);
                // A check's compiler output shares its section with the note on what was
                // carried (below), so the log has one section per extension.
                if (!string.IsNullOrWhiteSpace(compileLog) && (earlier is null || compiled is null))
                {
                    logs.Add(new PendingLog(app.Repo.RepositoryId, $"Compile: {app.Manifest.Name}", compileLog));
                }
                if (!string.IsNullOrWhiteSpace(compileLog))
                {
                    foreach (var diagnostic in AlcOutputParser.Parse(compileLog))
                    {
                        // The compiler names the file by its absolute path inside
                        // this build's temp root; a check-run annotation needs the
                        // path the repository knows it by.
                        diagnostics.Add(new PendingDiagnostic(
                            app.Repo.RepositoryId,
                            AlcOutputParser.MakeRelative(diagnostic.Path, app.Repo.Dir),
                            diagnostic));
                    }
                }
                if (compiled is null)
                {
                    // Name the dependency when that is what stopped it, so the row
                    // says what to supply rather than pointing at the log.
                    string? missingMessage = null;
                    var missing = AlcOutputParser.ParseMissingPackages(compileLog);
                    if (missing.Count > 0)
                    {
                        storedSymbols ??= await ReadStoredSymbolPackagesAsync(projectId, ct);
                        installedApps ??= await ReadInstalledAppsAsync(projectId, ct);
                        var failedSiblings = results
                            .Where(r => r.Status == ProjectBuildResultStatus.Failed && !string.IsNullOrEmpty(r.AppId))
                            .Select(r => r.AppId)
                            .ToList();
                        missingMessage = MissingDependencyReport.Compose(app.Manifest, missing, storedSymbols, failedSiblings,
                        [
                            .. (resolved is null ? Array.Empty<string>() : [$"the Business Central {resolved.MajorMinor} ({country}) symbols"]),
                            "the repositories' .alpackages folders",
                            "Microsoft's public symbol feeds",
                            "the builds of this organisation's Public and Read-only solutions",
                            "the symbols stored on this solution",
                        ], installedApps);
                    }
                    results.Add(new BuildAppResult(app.Manifest.Name, app.Manifest.Id,
                        ProjectBuildResultStatus.Failed, missingMessage ?? $"Compilation failed (see the build report for {app.Manifest.Name}).",
                        RepoUrl: app.Repo.Url, CommitSha: app.Repo.CommitSha, CommitDate: app.Repo.CommitDate));
                    continue;
                }
                if (earlier is not null)
                {
                    // Unchanged itself, but compiled because something it depends on
                    // changed, to prove it still builds against that. It did, so the new
                    // output is set aside and the earlier .app is delivered as it was:
                    // Business Central recompiles an installed app when what it depends on
                    // is upgraded, and this compile was that same check, run first.
                    var checkedLog = compileLog;
                    if (!await CarryEarlierAppAsync(app, earlier, file =>
                            $"Compiled against the changed extensions it depends on to check it still builds, and it does. Nothing in it changed since build #{earlier.OriginBuildId}, so this build uses that build's {file} instead of a new version."
                            + (string.IsNullOrWhiteSpace(checkedLog) ? string.Empty : "\n\n" + checkedLog)))
                    {
                        // Nothing is delivered for it, so its dependents must not compile
                        // against the check's output either.
                        File.Delete(compiled);
                    }
                    continue;
                }
                // Read the .app into memory so the upload survives the temp-root
                // cleanup, and copy it into the symbol dir for dependents.
                var bytes = await File.ReadAllBytesAsync(compiled, ct);
                var fileName = Path.GetFileName(compiled);
                uploads.Add(new AppFileUpload(
                    FileName: fileName,
                    AppStream: new MemoryStream(bytes, writable: false),
                    SourceZipStream: null));
                // Retain the compiled .app as a downloadable deliverable. Packaging
                // artifacts (.dep.app) are never compiler output here, but guard
                // anyway so they can't slip in as a download. See .design/artifacts.md.
                if (!fileName.EndsWith(".dep.app", StringComparison.OrdinalIgnoreCase))
                {
                    artifacts.Add(new PendingArtifact(fileName, BuildArtifactAppIdBackfill.CanonicalAppId(app.Manifest.Id), app.Manifest.Name, app.Manifest.Version, app.Manifest.Runtime, bytes));
                }
                results.Add(new BuildAppResult(app.Manifest.Name, app.Manifest.Id,
                    ProjectBuildResultStatus.Compiled, null,
                    RepoUrl: app.Repo.Url, CommitSha: app.Repo.CommitSha, CommitDate: app.Repo.CommitDate));
            }

            // Persist the retained deliverables against the build (best-effort; the
            // captured logs are persisted in the finally so they survive a throw too).
            if (build is not null)
            {
                await PersistArtifactsAsync(build, artifacts, sources, ct);
                await PersistSharedDependenciesAsync(build, sharedDependencies, ct);
            }

            // Project labels aren't unique (the release id is their identity), so
            // a rebuild of the same project+version reuses the same clean label.
            var finalLabel = $"{project.Name} on BC {targetMajorMinor}";
            await FinalizeReleaseAsync(releaseId, finalLabel, parentReleaseId, dependencyReleaseIds, ct);

            _logger.LogInformation(
                "Project build for {Project} (release {ReleaseId}): {Compiled} compiled, {Failed} failed, parent release {ParentReleaseId}.",
                project.Name, releaseId, uploads.Count, results.Count(r => r.Status == ProjectBuildResultStatus.Failed), parentReleaseId);

            return new ProjectBuildOutcome(uploads, results, parentReleaseId, finalLabel, targetMajorMinor,
                IsPreview: options.Target != BcBuildTarget.Current);
        }
        finally
        {
            // Persist whatever logs we captured even on a whole-build failure (e.g.
            // unresolved symbols throws before compile), so the user can diagnose.
            if (build is not null && logs.Count > 0)
            {
                try { await PersistLogsAsync(build, logs, ct); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to persist build logs for release {ReleaseId}.", releaseId); }
            }
            if (build is not null)
            {
                try { await PersistDiagnosticsAsync(build, diagnostics, ct); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to persist build diagnostics for release {ReleaseId}.", releaseId); }
            }
            TryDeleteDirectory(buildRoot);
        }
    }

    // ── Build numbers in app versions ───────────────────────────────────

    /// <summary>
    /// Whether the pipeline has numbering on. Read at build time, so a build queued
    /// before the setting changed follows it. See <see cref="BuildVersionStamp"/>.
    /// </summary>
    internal static async Task<bool> PipelineNumbersAppsAsync(AppDbContext db, int pipelineId, CancellationToken ct) =>
        (await ReadPipelineBuildSettingsAsync(db, pipelineId, ct))?.AutoVersion ?? false;

    /// <summary>
    /// The pipeline settings that shape what a build produces, read at build time so a
    /// build queued before a setting changed follows it. Null when the pipeline is gone.
    /// </summary>
    private static Task<PipelineBuildSettings?> ReadPipelineBuildSettingsAsync(AppDbContext db, int pipelineId, CancellationToken ct) =>
        db.OePipelines.AsNoTracking()
            .Where(p => p.Id == pipelineId)
            .Select(p => new PipelineBuildSettings(p.AutoVersion, p.ChangedAppsOnly, p.GithubReleaseRepositoryId != null))
            .FirstOrDefaultAsync(ct);

    private sealed record PipelineBuildSettings(bool AutoVersion, bool ChangedAppsOnly, bool PublishesToGitHub);

    // ── Publishing only what changed (#1094) ────────────────────────────

    /// <summary>
    /// The apps in <paramref name="apps"/> with no change since this build's pipeline
    /// last produced them, keyed by normalised app id, each with the earlier artifact
    /// to carry. An app counts as changed when the pipeline has no earlier build of it,
    /// when that build targeted another Business Central version, when the pipeline
    /// publishes to GitHub and the app never made it into a release, when git can't say
    /// (the earlier commit is not in this clone's history, say), or when any file under its
    /// folder differs. An unchanged app whose earlier build was not checked against the
    /// very siblings it depends on in this build (one changed, was compiled again, or is
    /// itself being checked) is carried with <see cref="CarriedApp.CompileFirst"/>: it is
    /// compiled against them first, so it is never delivered beside a sibling it no
    /// longer builds against. Writes one <b>Changes</b> log section saying which is which.
    /// </summary>
    private async Task<Dictionary<string, CarriedApp>> FindUnchangedAppsAsync(
        OeProjectBuild build, IReadOnlyList<DiscoveredApp> apps, bool publishesToGitHub, List<PendingLog> logs, CancellationToken ct)
    {
        var ids = apps.Select(a => NormalizeAppId(a.Manifest.Id)).Where(id => id.Length > 0).ToList();
        // The newest artifact of each app from a finished build of this pipeline. A
        // carried artifact counts: its build's commit has the same folder contents.
        var earlier = (await _db.OeProjectBuildArtifacts.AsNoTracking()
                .Where(a => a.AppId != null && ids.Contains(a.AppId)
                            && a.ProjectBuildId != build.Id
                            && a.ProjectBuild!.PipelineId == build.PipelineId
                            && a.ProjectBuild.Status == ProjectBuildStatus.Ready
                            && a.ProjectBuild.BcTarget == ProjectBuildTarget.Current
                            && a.ProjectBuild.Trigger != ProjectBuildTrigger.PullRequest)
                .Select(a => new
                {
                    a.Id, AppId = a.AppId!, a.ProjectBuildId, a.AppVersion, a.CarriedFromBuildId,
                    a.ProjectBuild!.StartedAt, a.ProjectBuild.BcVersion,
                })
                .ToListAsync(ct))
            .GroupBy(a => a.AppId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.StartedAt).ThenByDescending(a => a.Id).First(), StringComparer.Ordinal);

        var buildIds = earlier.Values.Select(a => a.ProjectBuildId).Distinct().ToList();
        // A build that was rebuilt or resumed records its commits again, so the newest
        // row per repository is the one its artifacts came from.
        var commits = (await _db.OeProjectBuildRepoCommits.AsNoTracking()
                .Where(c => buildIds.Contains(c.ProjectBuildId) && c.ProjectRepositoryId != null && c.CommitHash != "")
                .Select(c => new { c.Id, c.ProjectBuildId, RepoId = c.ProjectRepositoryId!.Value, c.CommitHash })
                .ToListAsync(ct))
            .GroupBy(c => (c.ProjectBuildId, c.RepoId))
            .ToDictionary(g => g.Key, g => g.MaxBy(c => c.Id)!.CommitHash);

        // The build each app's bytes were compiled in. Where the pipeline publishes to
        // GitHub, an app whose build never made a release (the publish failed, or
        // publishing was set up later) is built again so it reaches one.
        int Origin(int artifactBuildId, int? carriedFrom) => carriedFrom ?? artifactBuildId;

        // What each of those builds delivered for each app, by the build that compiled
        // the bytes. Every app in a finished build was compiled or checked against the
        // siblings delivered beside it, so a sibling delivered there with the same
        // origin as now is one the app is already known to build against.
        var deliveredWith = (await _db.OeProjectBuildArtifacts.AsNoTracking()
                .Where(a => a.AppId != null && ids.Contains(a.AppId) && buildIds.Contains(a.ProjectBuildId))
                .Select(a => new { a.ProjectBuildId, AppId = a.AppId!, a.CarriedFromBuildId })
                .ToListAsync(ct))
            .GroupBy(a => (a.ProjectBuildId, a.AppId))
            .ToDictionary(g => g.Key, g => g.Select(a => Origin(a.ProjectBuildId, a.CarriedFromBuildId)).ToHashSet());
        var released = new HashSet<int>();
        if (publishesToGitHub)
        {
            var origins = earlier.Values.Select(a => Origin(a.ProjectBuildId, a.CarriedFromBuildId)).Distinct().ToList();
            released = (await _db.OeProjectBuilds.AsNoTracking()
                    .Where(b => origins.Contains(b.Id) && b.GithubReleaseTag != null)
                    .Select(b => b.Id)
                    .ToListAsync(ct))
                .ToHashSet();
        }

        var target = SelectTargetMajorMinor(apps.Select(a => a.Manifest));
        var gitPath = NullIfBlank(Environment.GetEnvironmentVariable("GIT_PATH")) ?? "git";
        var unchanged = new Dictionary<string, CarriedApp>(StringComparer.Ordinal);
        var lines = new List<string>();
        // Dependencies first, so a changed sibling is known before its dependents.
        foreach (var app in TopologicalOrder(apps))
        {
            var id = NormalizeAppId(app.Manifest.Id);
            var name = app.Manifest.Name;
            if (!earlier.TryGetValue(id, out var prior))
            {
                lines.Add($"{name}: changed (no earlier build of this pipeline produced it).");
                continue;
            }
            var origin = Origin(prior.ProjectBuildId, prior.CarriedFromBuildId);
            if (!string.Equals(prior.BcVersion, target, StringComparison.Ordinal))
            {
                lines.Add($"{name}: rebuilt, because build #{prior.ProjectBuildId} targeted Business Central {prior.BcVersion} and this one targets {target}.");
                continue;
            }
            if (publishesToGitHub && !released.Contains(origin))
            {
                lines.Add($"{name}: rebuilt, because build #{origin} did not publish it to a GitHub release.");
                continue;
            }
            if (app.Repo.CommitSha is null)
            {
                lines.Add($"{name}: changed (this build could not tell which commit it built).");
                continue;
            }
            if (app.Repo.RepositoryId is not { } repoId || app.Repo.CommitSha is not { } headSha
                || !commits.TryGetValue((prior.ProjectBuildId, repoId), out var priorSha)
                || !CommitShaRegex.IsMatch(priorSha) || !CommitShaRegex.IsMatch(headSha))
            {
                lines.Add($"{name}: changed (build #{prior.ProjectBuildId} did not record its commit).");
                continue;
            }
            // A sibling it depends on, directly or through another sibling, that changed,
            // that is being checked itself, or whose bytes the earlier build did not
            // deliver beside it: its .app was compiled against something other than what
            // this build delivers, so it is checked. Transitively, because a checked
            // sibling keeps its old origin and so hides a change further down.
            // The log names a direct dependency where one qualifies, then the others by
            // name: apps arrive in the order the clone's folders were listed, which
            // differs between file systems.
            var dependencyIds = DependencyClosure(app, apps);
            var directIds = app.Manifest.Dependencies.Select(d => NormalizeAppId(d.Id)).ToHashSet(StringComparer.Ordinal);
            var changedSibling = apps
                .OrderBy(a => directIds.Contains(NormalizeAppId(a.Manifest.Id)) ? 0 : 1)
                .ThenBy(a => a.Manifest.Name, StringComparer.Ordinal)
                .FirstOrDefault(a =>
            {
                var siblingId = NormalizeAppId(a.Manifest.Id);
                if (!dependencyIds.Contains(siblingId)) return false;
                if (!unchanged.TryGetValue(siblingId, out var sibling) || sibling.CompileFirst) return true;
                return !(deliveredWith.TryGetValue((prior.ProjectBuildId, siblingId), out var beside)
                         && beside.Contains(sibling.OriginBuildId));
            });

            var folder = Path.GetRelativePath(app.Repo.Dir, app.ProjectDir).Replace('\\', '/');
            var diff = await _processRunner.RunAsync(new ProcessRunRequest(
                gitPath,
                ["-C", app.Repo.Dir, "diff", "--name-only", "--no-renames", priorSha, headSha, "--",
                 folder == "." ? "." : ":(literal)" + folder],
                app.Repo.Dir,
                // Never prompt or fetch: the answer is in the clone's history or not at all.
                new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_NO_LAZY_FETCH"] = "1" },
                LocalGitTimeout), ct);
            if (!diff.Succeeded)
            {
                lines.Add($"{name}: changed (the commit build #{prior.ProjectBuildId} used, {Short(priorSha)}, could not be compared).");
                continue;
            }
            if (!string.IsNullOrWhiteSpace(diff.StdOut))
            {
                lines.Add($"{name}: changed since build #{prior.ProjectBuildId}.");
                continue;
            }
            if (!TryWriteVersion(app, prior.AppVersion))
            {
                lines.Add($"{name}: changed (its app.json could not be set back to {prior.AppVersion}).");
                continue;
            }
            if (changedSibling is not null)
            {
                unchanged[id] = new CarriedApp(prior.Id, origin, prior.AppVersion, CompileFirst: true);
                var siblingState = unchanged.TryGetValue(NormalizeAppId(changedSibling.Manifest.Id), out var s)
                    ? s.CompileFirst ? "depends on a changed extension" : $"was built again after build #{prior.ProjectBuildId}"
                    : "changed";
                lines.Add($"{name}: unchanged since build #{origin}, but {changedSibling.Manifest.Name} {siblingState}. It is compiled to check it still builds; if it does, it keeps {prior.AppVersion} and is not published again.");
                continue;
            }
            unchanged[id] = new CarriedApp(prior.Id, origin, prior.AppVersion);
            lines.Add($"{name}: unchanged since build #{origin}, so it keeps {prior.AppVersion} and is not published again.");
        }

        logs.Add(new PendingLog(null, "Changes",
            "This pipeline publishes only the extensions that changed since it last built them.\n" + string.Join("\n", lines)));
        return unchanged;
    }

    /// <summary>
    /// The ids of the apps in <paramref name="apps"/> that <paramref name="app"/> depends
    /// on, directly or through each other.
    /// </summary>
    private static HashSet<string> DependencyClosure(DiscoveredApp app, IReadOnlyList<DiscoveredApp> apps)
    {
        var byId = new Dictionary<string, DiscoveredApp>(StringComparer.Ordinal);
        foreach (var a in apps) byId.TryAdd(NormalizeAppId(a.Manifest.Id), a);
        var closure = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<DiscoveredApp>([app]);
        while (pending.TryPop(out var next))
        {
            foreach (var dependency in next.Manifest.Dependencies)
            {
                var id = NormalizeAppId(dependency.Id);
                if (byId.TryGetValue(id, out var sibling) && closure.Add(id)) pending.Push(sibling);
            }
        }
        return closure;
    }

    /// <summary>
    /// An unchanged app's earlier artifact, carried into this build in place of the one
    /// it compiles, and the build that compiled those bytes. <paramref name="CompileFirst"/>
    /// when a sibling it depends on changed: it is compiled against that sibling as a
    /// check, and carried only if that succeeds (a failure fails it as any compile does).
    /// </summary>
    private sealed record CarriedApp(int ArtifactId, int OriginBuildId, string Version, bool CompileFirst = false);

    /// <summary>
    /// The kinds of build that can number their apps: a pipeline's own build against the
    /// current version. A pull-request check and a preview check are never deployed or
    /// published, so they compile the manifests as they are.
    /// </summary>
    internal static bool MayNumberApps(int? pipelineId, string trigger, BcBuildTarget target) =>
        pipelineId is not null && trigger != ProjectBuildTrigger.PullRequest && target == BcBuildTarget.Current;

    /// <summary>
    /// Writes each app's numbered version into its <c>app.json</c> in the clone and
    /// returns the apps with their manifests saying the same, plus one build-log section
    /// listing what each became. An app whose version can't be read or written keeps
    /// its own and says so in the log; it still compiles.
    /// </summary>
    internal static List<DiscoveredApp> StampBuildNumber(List<DiscoveredApp> apps, int buildNumber, List<PendingLog> logs)
    {
        var lines = new List<string>();
        var stamped = new List<DiscoveredApp>(apps.Count);
        foreach (var app in apps)
        {
            var version = BuildVersionStamp.Compute(app.Manifest.Version, buildNumber);
            if (version is null)
            {
                lines.Add($"{app.Manifest.Name}: kept {app.Manifest.Version}, because that version isn't made of whole numbers.");
                stamped.Add(app);
                continue;
            }
            if (!TryWriteVersion(app, version))
            {
                lines.Add($"{app.Manifest.Name}: kept {app.Manifest.Version}, because its app.json couldn't be updated.");
                stamped.Add(app);
                continue;
            }
            lines.Add($"{app.Manifest.Name}: {app.Manifest.Version} in app.json is built as {version}.");
            stamped.Add(app with { Manifest = app.Manifest with { Version = version } });
        }
        logs.Add(new PendingLog(null, "Version",
            $"Build #{buildNumber} adds its build number to the third part of each app's version. The app.json files in the repositories are not changed.\n" + string.Join("\n", lines)));
        return stamped;
    }

    /// <summary>
    /// Writes <paramref name="version"/> into the app's <c>app.json</c> in the clone.
    /// False, leaving the file alone, when it can't be done safely: the file is a link
    /// (a repository could point one anywhere the server can write, so it is only ever
    /// read through), it doesn't sit inside the clone, or reading or writing it fails.
    /// </summary>
    private static bool TryWriteVersion(DiscoveredApp app, string version)
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(app.ProjectDir, "app.json"));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(app.Repo.Dir)) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(root, StringComparison.Ordinal)) return false;
            // Every folder between the clone and the file as well, since a linked folder
            // would carry the write out of the clone just the same.
            FileSystemInfo? info = new FileInfo(path);
            while (info is not null && info.FullName.Length >= root.Length)
            {
                if (info.LinkTarget is not null) return false;
                info = info is FileInfo file ? file.Directory : ((DirectoryInfo)info).Parent;
            }

            var rewritten = BuildVersionStamp.WriteVersion(File.ReadAllText(path), version);
            if (rewritten is null) return false;
            File.WriteAllText(path, rewritten);
            return true;
        }
        // ArgumentException and JsonException: a manifest the whole-document fallback
        // can't hold (duplicate keys, say) keeps its version rather than failing the build.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                       or ArgumentException or JsonException)
        {
            return false;
        }
    }

    // ── Extension discovery (the pipeline editor's checklist cache) ─────────

    /// <summary>
    /// Re-discovers <paramref name="projectId"/>'s extensions and writes the result
    /// to the project's denormalised cache (<see cref="OeProject.DiscoveredExtensionsJson"/>
    /// / <see cref="OeProject.DiscoveredAt"/> / <see cref="OeProject.DiscoveryError"/>), so
    /// the pipeline editor's checklist appears instantly from cache. Run by
    /// <see cref="ProjectDiscoveryWorker"/> in the background under the requesting
    /// user's identity — it has <em>no</em> access check (the request-side
    /// <see cref="ProjectDiscoveryService"/> gates the enqueue) and captures failures
    /// into <see cref="OeProject.DiscoveryError"/> instead of throwing, leaving any prior
    /// good list intact. See <c>.design/artifacts.md</c>.
    /// </summary>
    public async Task DiscoverExtensionsForCacheAsync(int projectId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        // Tracked (not AsNoTracking) — we write the cache back onto the row.
        var project = await _db.OeProjects
            .Where(c => c.Id == projectId && c.DeletedAt == null)
            .Include(c => c.Repositories)
            .FirstOrDefaultAsync(ct);
        if (project is null)
        {
            _logger.LogWarning("Discovery: project {ProjectId} no longer exists; skipping cache warm.", projectId);
            return;
        }

        var (extensions, error) = await DiscoverCoreAsync(project, ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        if (error is not null)
        {
            // Keep the prior good list; only record why the refresh couldn't improve it.
            project.DiscoveryError = Truncate(error, 2000);
        }
        else
        {
            project.DiscoveredExtensionsJson = JsonSerializer.Serialize(extensions);
            project.DiscoveredAt = now;
            project.DiscoveryError = null;
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The clone-and-walk core behind discovery: shallow-clones each of
    /// <paramref name="project"/>'s repositories (blobless + sparse <c>app.json</c>, so
    /// it stays fast even on repos whose <c>.git</c> is bloated by committed binaries),
    /// reads each <c>app.json</c>, and returns the de-duplicated extension list. Returns
    /// a human-readable <c>Error</c> instead of throwing when nothing can be discovered
    /// (no repos, no token, clone failed, no app.json), so callers can cache it. Has no
    /// access check — the caller owns authorization.
    /// </summary>
    private async Task<(IReadOnlyList<DiscoveredExtension> Extensions, string? Error)> DiscoverCoreAsync(
        OeProject project, CancellationToken ct)
    {
        if (project.Repositories.Count == 0)
        {
            return (Array.Empty<DiscoveredExtension>(), "Add at least one repository to this solution before building.");
        }

        var gitPath = NullIfBlank(Environment.GetEnvironmentVariable("GIT_PATH")) ?? "git";
        var root = Path.Combine(Path.GetTempPath(), TempPrefix + "discover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        _logger.LogInformation("Discovery: cloning {RepoCount} repo(s) for project {ProjectId}.",
            project.Repositories.Count, project.Id);
        var discovered = new List<DiscoveredExtension>();
        var failures = new List<string>();
        try
        {
            var index = 0;
            foreach (var repo in project.Repositories)
            {
                ct.ThrowIfCancellationRequested();
                var dest = Path.Combine(root, $"repo-{index++}");
                if (!repo.IsAccessConfirmed)
                {
                    failures.Add($"Left out \"{RepositoryLabel(repo)}\": nobody has confirmed they can open it. Someone who can should press Confirm access on the solution's Repositories tab.");
                    continue;
                }
                var credentials = await _credentials.ResolveAsync(repo.Provider, ct);
                if (credentials.Count == 0)
                {
                    failures.Add($"Couldn't reach \"{repo.DisplayName}\": {CloneCredentialResolver.NothingToCloneWith(repo.Provider)}");
                    continue;
                }

                // Discovery only needs app.json — never the (often gigabytes of
                // committed .alpackages) working tree. A blobless, no-checkout,
                // shallow clone fetches just commit + trees; a non-cone
                // sparse-checkout limited to app.json then materialises only those
                // files, lazily fetching only their tiny blobs. This keeps discovery
                // fast even on repos whose .git is bloated by committed binaries. The
                // token travels in git config (http.extraHeader), never the URL or argv.
                var (clone, used, cloneFailure) = await CloneWithAsync(gitPath,
                    new[] { "clone", "--filter=blob:none", "--no-checkout", "--depth", "1", "--single-branch", "--no-tags", "--quiet", repo.Url, dest },
                    root, dest, DiscoveryCloneTimeout, credentials, repo, ct);
                var pat = used.Secret;
                var env = GitAuthEnv(repo.Provider, pat);
                if (!clone.Succeeded || !Directory.Exists(dest))
                {
                    failures.Add($"Couldn't clone \"{repo.DisplayName}\": {cloneFailure}".Trim());
                    _logger.LogWarning("Discovery: clone of {Repo} for project {ProjectId} failed (exit {Exit}).",
                        repo.DisplayName, project.Id, clone.ExitCode);
                    continue;
                }

                // Limit the working tree to app.json (gitignore-style match at any
                // depth) and materialise it — fetches only those blobs.
                await _processRunner.RunAsync(new ProcessRunRequest(gitPath,
                    new[] { "-C", dest, "sparse-checkout", "set", "--no-cone", "app.json" }, dest, env, DiscoveryCloneTimeout), ct);
                var checkout = await _processRunner.RunAsync(new ProcessRunRequest(gitPath,
                    new[] { "-C", dest, "checkout" }, dest, env, DiscoveryCloneTimeout), ct);
                if (!checkout.Succeeded)
                {
                    failures.Add($"Couldn't read \"{repo.DisplayName}\": {Sanitize(checkout.StdErr, pat)}".Trim());
                    _logger.LogWarning("Discovery: checkout of {Repo} for project {ProjectId} failed (exit {Exit}).",
                        repo.DisplayName, project.Id, checkout.ExitCode);
                    continue;
                }

                foreach (var projectDir in DiscoverAppProjectDirs(dest))
                {
                    var manifest = TryReadManifest(projectDir);
                    if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id)) continue;
                    if (AppJsonManifestParser.IsTestApp(manifest)) continue;
                    discovered.Add(new DiscoveredExtension(
                        manifest.Id, manifest.Name, manifest.Publisher, manifest.Version, repo.Url, repo.DisplayName));
                }
            }

            if (discovered.Count == 0)
            {
                var reason = failures.Count > 0
                    ? string.Join(" ", failures)
                    : "No extensions with an app.json were found outside test folders, apart from test apps.";
                _logger.LogWarning("Discovery: found no extensions for project {ProjectId}. {Reason}", project.Id, reason);
                return (Array.Empty<DiscoveredExtension>(), reason);
            }

            // Stable, de-duplicated by app id (the same app cloned twice is one row),
            // ordered by name for a predictable checklist.
            var deduped = discovered
                .GroupBy(d => NormalizeAppId(d.AppId))
                .Select(g => g.First())
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _logger.LogInformation("Discovery: found {Count} extension(s) for project {ProjectId}.", deduped.Count, project.Id);
            return (deduped, null);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    // ── Persistence helpers (worker calls these around ProcessReleaseAsync) ──

    /// <summary>
    /// Replaces the per-app build report for a release with <paramref name="results"/>.
    /// Clears any prior rows first so a rebuild/retry reports the latest attempt
    /// rather than accumulating duplicates.
    /// </summary>
    public async Task PersistResultsAsync(int releaseId, IReadOnlyList<BuildAppResult> results, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var now = _clock.GetUtcNow().UtcDateTime;

        var stale = await _db.OeProjectBuildResults
            .Where(r => r.ReleaseId == releaseId)
            .ToListAsync(ct);
        if (stale.Count > 0) _db.OeProjectBuildResults.RemoveRange(stale);

        foreach (var r in results)
        {
            _db.OeProjectBuildResults.Add(new OeProjectBuildResult
            {
                OrganizationId = orgId,
                ReleaseId = releaseId,
                AppName = Truncate(r.AppName, 250),
                AppId = Truncate(r.AppId, 50),
                Status = r.Status,
                Message = r.Message,
                RepoUrl = r.RepoUrl,
                CommitSha = r.CommitSha,
                CommitDate = r.CommitDate,
                CreatedAt = now,
            });
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Promotes the <c>compiled</c> rows to <c>ingested</c> once the shared
    /// importer has accepted the uploads — called by the worker after a successful
    /// <see cref="ReleaseImportService.ProcessReleaseAsync"/>.
    /// </summary>
    public async Task MarkCompiledResultsIngestedAsync(int releaseId, CancellationToken ct = default)
    {
        var rows = await _db.OeProjectBuildResults
            .Where(r => r.ReleaseId == releaseId && r.Status == ProjectBuildResultStatus.Compiled)
            .ToListAsync(ct);
        foreach (var row in rows) row.Status = ProjectBuildResultStatus.Ingested;
        if (rows.Count > 0) await _db.SaveChangesAsync(ct);
    }

    // ── ProjectBuild lifecycle (worker calls these around the build) ────────

    /// <summary>
    /// Flips the build that produced <paramref name="releaseId"/> to <c>ready</c>,
    /// stamping its BC version and finish time. Mirrors the Release flip. Answers false,
    /// and changes nothing, when the release has no <see cref="OeProjectBuild"/> (legacy
    /// / synthetic) or the build is no longer queued or building: something else closed
    /// it meanwhile (the sweep that gives up on stuck pull-request builds, see
    /// <c>GitHubWebhookRecoveryScheduler</c>), and that answer stands.
    /// </summary>
    public async Task<bool> MarkBuildReadyAsync(int releaseId, string? bcVersion, CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return await FinishOpenBuildAsync(releaseId, ct, set => set
            .SetProperty(b => b.Status, ProjectBuildStatus.Ready)
            .SetProperty(b => b.BcVersion, b => bcVersion ?? b.BcVersion)
            .SetProperty(b => b.FinishedAt, now));
    }

    /// <summary>
    /// Writes a build's finish in one conditional statement, so a build two writers
    /// finish at once (the run and the stuck-build sweep) ends as whichever got there
    /// first rather than as the last one to save. A tracked copy of the row is reloaded
    /// so later reads in this scope see the finish.
    /// </summary>
    private async Task<bool> FinishOpenBuildAsync(
        int releaseId,
        CancellationToken ct,
        Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<OeProjectBuild>> set)
    {
        var changed = await _db.OeProjectBuilds
            .Where(b => b.ReleaseId == releaseId
                        && (b.Status == ProjectBuildStatus.Queued || b.Status == ProjectBuildStatus.Building))
            .ExecuteUpdateAsync(set, ct);
        foreach (var tracked in _db.ChangeTracker.Entries<OeProjectBuild>().Where(e => e.Entity.ReleaseId == releaseId).ToList())
        {
            await tracked.ReloadAsync(ct);
        }
        return changed > 0;
    }

    /// <summary>
    /// Compares the objects the build behind <paramref name="releaseId"/> produced with the
    /// licence of each linked on-premises environment of its Solution that is Production or
    /// that a deployment pipeline of the build's pipeline targets, and keeps the answer on
    /// the build (#1370). Called once the build is ready and its objects are
    /// indexed. Best-effort: an object outside the licence is a warning on the build, and a
    /// check that cannot run must never fail a build that compiled, so anything thrown is
    /// logged and the build stays as it is. See <c>.design/on-prem-gateway.md</c>, "Licensed
    /// object ranges, as built".
    /// </summary>
    public async Task RecordLicenceCheckAsync(int releaseId, CancellationToken ct = default)
    {
        try
        {
            var build = await _db.OeProjectBuilds.FirstOrDefaultAsync(b => b.ReleaseId == releaseId, ct);
            if (build is null || build.Status != ProjectBuildStatus.Ready) return;
            var checks = await LicenceRangeCheck.ForBuildAsync(_db, build.Id, _clock.GetUtcNow().UtcDateTime, ct);
            build.LicenceCheckJson = LicenceRangeCheck.Serialize(checks);
            await _db.SaveChangesAsync(ct);
            foreach (var check in checks)
            {
                if (check.IsOutside)
                    _logger.LogInformation("Build {BuildId}: {Count} object(s) are outside the licence on {Environment}.",
                        build.Id, check.OutsideCount, check.EnvironmentName);
                else if (check.IsNotChecked)
                    _logger.LogInformation("Build {BuildId}: licence not checked for {Environment}: {Reason}",
                        build.Id, check.EnvironmentName, check.Reason);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't compare the build of release {ReleaseId} with the customer's licence.", releaseId);
        }
    }

    private const string PipelineDeletedRefusal = "The pipeline was deleted before this build started.";
    private const string PipelineDisabledRefusal = "The pipeline was disabled before this build started.";
    private const string PushTurnedOffRefusal = "Building automatically on push was turned off before this build started.";
    private const string PreviewCheckTurnedOffRefusal = "The nightly preview check was turned off before this build started.";
    private const string TakenOverRefusal = "Someone else took over this pipeline's automatic builds before this build started.";
    private const string InactiveRefusal = "The person this build runs as no longer has an active account.";
    private const string NoAccessRefusal = "The person this build runs as can no longer manage this solution.";

    /// <summary>
    /// The reasons <see cref="EnsureAutomationStillOnAsync"/> fails a build with. Such a
    /// build did not fail on its own merits, so it sends no build email, does not count
    /// as the build before the next one (<c>BuildNotifier</c>), and does not count as
    /// having built its commit when that commit is pushed again (<c>PushBuildService</c>).
    /// </summary>
    public static readonly IReadOnlyList<string> AutomationRefusals =
    [
        PipelineDeletedRefusal, PipelineDisabledRefusal, PushTurnedOffRefusal, PreviewCheckTurnedOffRefusal,
        TakenOverRefusal, InactiveRefusal, NoAccessRefusal,
        GitHubUnansweredRefusal, GitHubNoAccessRefusal, GitHubAppNotInstalledRefusal,
    ];

    /// <summary>Why an automatic build did not run when GitHub could not be asked about the person it runs as (#1990).</summary>
    public const string GitHubUnansweredRefusal =
        "GitHub did not say whether the person this build runs as can still open the solution's repositories, so nothing was built. The next build asks again.";

    /// <summary>Why an automatic build did not run when GitHub says that person can open none of the repositories it would clone.</summary>
    public const string GitHubNoAccessRefusal =
        "The person this build runs as can no longer open this solution's repositories on GitHub.";

    /// <summary>Why an automatic build did not run when the GitHub App was uninstalled or suspended.</summary>
    public const string GitHubAppNotInstalledRefusal =
        "The AL Workbench GitHub App is no longer installed for this organisation, or is suspended there, so nothing was built.";

    /// <summary>
    /// Refuses a build the pipeline started on its own when GitHub, asked again as the
    /// build's turn comes, no longer lets it clone on that person's standing (#1990): it
    /// could not say, the GitHub App is gone, or the person can open none of the
    /// repositories. Refused as a whole, with the reason as the build's message, rather
    /// than run with repositories missing: a nightly preview check that compiled
    /// nothing because GitHub was down for a minute is not a compatibility failure, and
    /// <see cref="AutomationRefusals"/> keeps it from being reported as one. Losing one
    /// repository of several still builds the rest; the clone leaves that one out.
    /// </summary>
    private async Task EnsureAutomationCanCloneAsync(OeProject project, CancellationToken ct)
    {
        var (refused, cloneable) = (0, 0);
        foreach (var repo in project.Repositories.Where(r => r.IsAccessConfirmed))
        {
            var clone = await _credentials.ResolveForAutomationAsync(repo.Provider, repo.Url, ct);
            if (AutomationCloneRefusal(clone.Checked) is { } reason)
            {
                throw new PlanValidationException(new Dictionary<string, string> { ["Build"] = reason });
            }
            if (clone.Checked == ALDevToolbox.Services.GitHub.GitHubLinkedPermission.None) refused++;
            else cloneable++;
        }
        if (refused > 0 && cloneable == 0)
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["Build"] = GitHubNoAccessRefusal });
        }
    }

    /// <summary>The answers about the person that stop a whole automatic build, and what the build says.</summary>
    private static string? AutomationCloneRefusal(ALDevToolbox.Services.GitHub.GitHubLinkedPermission? answer) => answer switch
    {
        ALDevToolbox.Services.GitHub.GitHubLinkedPermission.Unknown => GitHubUnansweredRefusal,
        ALDevToolbox.Services.GitHub.GitHubLinkedPermission.AppNotInstalled => GitHubAppNotInstalledRefusal,
        _ => null,
    };

    /// <summary>
    /// Refuses a pipeline build whose pipeline was deleted or disabled while it waited
    /// in the queue: the part of <see cref="EnsureAutomationStillOnAsync"/> that holds
    /// for every build, by hand or rerun as well (#1335). The worker fails the build
    /// with the reason. The person the build runs as is held to what an automatic build's
    /// is (#1551): a build by hand can wait in the queue too, and it clones with their
    /// credentials, so one whose account was disabled or who can no longer manage the
    /// solution by the time it starts is refused rather than run as them.
    /// </summary>
    private async Task EnsurePipelineStillBuildsAsync(OeProjectBuild build, int? projectOwnerId, CancellationToken ct)
    {
        var pipeline = await _db.OePipelines.AsNoTracking()
            .Where(p => p.Id == build.PipelineId && p.DeletedAt == null)
            .Select(p => new { Disabled = p.DisabledAt != null })
            .FirstOrDefaultAsync(ct);
        var runsAs = _orgContext.CurrentUserId;
        var reason = pipeline is null ? PipelineDeletedRefusal
            : pipeline.Disabled ? PipelineDisabledRefusal
            : runsAs is not { } userId ? null
            : !await _db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.Status == UserStatus.Active, ct)
                ? InactiveRefusal
            : !await _access.CanManageAsync(build.ProjectId, projectOwnerId, ct)
                ? NoAccessRefusal
            : null;
        if (reason is not null)
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["Build"] = reason });
        }
    }

    /// <summary>
    /// Refuses a build the pipeline started on its own once that is no longer what the
    /// pipeline asks for. Pipeline state and access are checked when the build is
    /// queued, but up to five can wait behind a running one (#1112): in the meantime the
    /// pipeline may have been deleted or disabled, the setting turned off, someone else may have
    /// taken the automatic builds over, or the person they run as may have lost access.
    /// None of those should still clone with that person's credentials, publish a
    /// release or prepare a deployment. The worker fails the build with the reason.
    /// </summary>
    private async Task EnsureAutomationStillOnAsync(OeProjectBuild build, int? projectOwnerId, CancellationToken ct)
    {
        var push = build.Trigger == ProjectBuildTrigger.Push;
        var pipeline = build.PipelineId is not { } pipelineId ? null : await _db.OePipelines.AsNoTracking()
            .Where(p => p.Id == pipelineId && p.DeletedAt == null)
            .Select(p => new
            {
                On = push ? p.BuildOnPush : p.PreviewCheck,
                RunsAs = push ? p.BuildOnPushByUserId : p.PreviewCheckByUserId,
                Disabled = p.DisabledAt != null,
            })
            .FirstOrDefaultAsync(ct);

        string? reason;
        if (pipeline is null)
            reason = PipelineDeletedRefusal;
        else if (pipeline.Disabled)
            reason = PipelineDisabledRefusal;
        else if (!pipeline.On)
            reason = push ? PushTurnedOffRefusal : PreviewCheckTurnedOffRefusal;
        else if (pipeline.RunsAs != build.StartedByUserId)
            reason = TakenOverRefusal;
        else if (build.StartedByUserId is not { } userId
                 || !await _db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.Status == UserStatus.Active, ct))
            reason = InactiveRefusal;
        else if (!await _access.CanManageAsync(build.ProjectId, projectOwnerId, ct))
            reason = NoAccessRefusal;
        else
            return;

        throw new PlanValidationException(new Dictionary<string, string> { ["Build"] = reason });
    }

    /// <summary>
    /// Flips the build that produced <paramref name="releaseId"/> to <c>failed</c>
    /// with <paramref name="message"/> and a finish time. Like
    /// <see cref="MarkBuildReadyAsync"/>, answers false and changes nothing when there
    /// is no such build or it is already finished.
    /// </summary>
    public async Task<bool> MarkBuildFailedAsync(int releaseId, string message, CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var truncated = Truncate(message, 2000);
        return await FinishOpenBuildAsync(releaseId, ct, set => set
            .SetProperty(b => b.Status, ProjectBuildStatus.Failed)
            .SetProperty(b => b.FailureMessage, truncated)
            .SetProperty(b => b.FinishedAt, now));
    }

    /// <summary>
    /// Where pull-request build <paramref name="releaseId"/> stands before a worker runs
    /// it, or after its run was stopped: whether something else already closed it (the
    /// restart clean-up, or the sweep that stops builds running far past their time, see
    /// <c>GitHubWebhookRecoveryScheduler</c>), and whether a newer build of the same
    /// commit was asked for since (a Re-run on GitHub, or "Build again"). Null when
    /// there is no such build.
    /// </summary>
    public async Task<PullRequestBuildStanding?> GetPullRequestBuildStandingAsync(int releaseId, CancellationToken ct = default)
    {
        var build = await _db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.ReleaseId == releaseId)
            .Select(b => new { b.Id, b.ProjectId, b.Status, b.PullRequestNumber, b.HeadSha, b.CheckRunId, b.FailureMessage })
            .FirstOrDefaultAsync(ct);
        if (build is null) return null;
        var closed = build.Status is not (ProjectBuildStatus.Queued or ProjectBuildStatus.Building);
        var replaced = !closed && await _db.OeProjectBuilds.AsNoTracking()
            .AnyAsync(b => b.Id > build.Id
                           && b.ProjectId == build.ProjectId
                           && b.Trigger == ProjectBuildTrigger.PullRequest
                           && b.PullRequestNumber == build.PullRequestNumber
                           && b.HeadSha == build.HeadSha, ct);
        return new PullRequestBuildStanding(closed, replaced, build.CheckRunId, build.FailureMessage);
    }

    // ── ProjectBuild provenance (repo commit set + changelog) ───────────────

    /// <summary>The newest N commits we record in the changelog before collapsing the tail into a summary note.</summary>
    internal const int ChangelogCommitCap = 100;

    /// <summary>
    /// Records the per-repo commit set (<see cref="OeProjectBuildRepoCommit"/>) and
    /// the changelog (<see cref="OeProjectBuildCommit"/>) for the build, computing the
    /// latter as <c>git log &lt;prev&gt;..&lt;HEAD&gt;</c> against the pipeline's last
    /// <em>successful</em> build per repo. Best-effort: a provenance failure logs and
    /// returns rather than sinking the build.
    /// </summary>
    private async Task PersistRepoProvenanceAsync(OeProjectBuild build, OeProject project, List<ClonedRepo> clones, List<PendingLog> logs, CancellationToken ct)
    {
        try
        {
            var orgId = build.OrganizationId;
            // A retried or resumed build records its provenance again; clear the earlier
            // rows so its changelog isn't listed twice (same as PersistArtifactsAsync).
            _db.OeProjectBuildRepoCommits.RemoveRange(await _db.OeProjectBuildRepoCommits
                .Where(c => c.ProjectBuildId == build.Id).ToListAsync(ct));
            _db.OeProjectBuildCommits.RemoveRange(await _db.OeProjectBuildCommits
                .Where(c => c.ProjectBuildId == build.Id).ToListAsync(ct));
            // The commit set for this build.
            foreach (var clone in clones)
            {
                _db.OeProjectBuildRepoCommits.Add(new OeProjectBuildRepoCommit
                {
                    OrganizationId = orgId,
                    ProjectBuildId = build.Id,
                    ProjectRepositoryId = clone.RepositoryId,
                    RepoUrl = Truncate(clone.Url, 2000),
                    RepoDisplayName = Truncate(clone.DisplayName, 250),
                    CommitHash = Truncate(clone.CommitSha ?? string.Empty, 64),
                    CommittedAt = clone.CommitDate,
                });
            }
            await _db.SaveChangesAsync(ct);

            await ComputeAndPersistChangelogAsync(build, clones, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record build provenance for build {BuildId} (release {ReleaseId}).", build.Id, build.ReleaseId);
        }
    }

    /// <summary>
    /// Computes and persists the per-repo changelog for the build. For each repo it
    /// finds the commit the pipeline's last successful build pinned, then records
    /// <c>git log &lt;prev&gt;..&lt;HEAD&gt;</c>. A repo with no prior build, or whose
    /// previous commit is no longer an ancestor (force-push / rebase), gets a single
    /// summary note instead of a commit list. Over-cap ranges are truncated with a
    /// "...and N more" note.
    /// </summary>
    private async Task ComputeAndPersistChangelogAsync(OeProjectBuild build, List<ClonedRepo> clones, CancellationToken ct)
    {
        var gitPath = NullIfBlank(Environment.GetEnvironmentVariable("GIT_PATH")) ?? "git";
        var orgId = build.OrganizationId;

        // A pull-request build is of a commit that isn't on any pipeline's branch yet, and
        // its clone is shallow, so there is nothing to measure from; the pull request on
        // GitHub already lists its commits.
        if (build.Trigger == ProjectBuildTrigger.PullRequest)
        {
            foreach (var clone in clones.Where(c => c.RepositoryId is not null && c.CommitSha is not null))
            {
                _db.OeProjectBuildCommits.Add(SummaryNote(orgId, build.Id, clone.RepositoryId,
                    "Pull request build: its commits are listed on the pull request."));
            }
            await _db.SaveChangesAsync(ct);
            return;
        }

        var prevByRepo = await FindChangelogBaselineAsync(_db, build, ct);

        foreach (var clone in clones)
        {
            if (clone.RepositoryId is null || clone.CommitSha is null) continue;

            var rows = new List<OeProjectBuildCommit>();

            if (!prevByRepo.TryGetValue(clone.RepositoryId.Value, out var prevSha))
            {
                rows.Add(SummaryNote(orgId, build.Id, clone.RepositoryId.Value,
                    "First build of this repository — no previous successful build to compare against."));
            }
            else if (prevSha == clone.CommitSha)
            {
                rows.Add(SummaryNote(orgId, build.Id, clone.RepositoryId.Value, "No new commits since the last successful build."));
            }
            else
            {
                var ancestry = await _processRunner.RunAsync(new ProcessRunRequest(
                    gitPath, new[] { "-C", clone.Dir, "merge-base", "--is-ancestor", prevSha, "HEAD" }, clone.Dir,
                    Timeout: LocalGitTimeout), ct);
                if (!ancestry.Succeeded)
                {
                    rows.Add(SummaryNote(orgId, build.Id, clone.RepositoryId.Value,
                        $"The previous build's commit ({Short(prevSha)}) is no longer in history — the branch was force-pushed or rebased, so the changelog can't be computed."));
                }
                else
                {
                    var log = await _processRunner.RunAsync(new ProcessRunRequest(
                        gitPath,
                        new[] { "-C", clone.Dir, "log", "--no-merges", "-n", (ChangelogCommitCap + 1).ToString(),
                                "--pretty=format:%h\u001F%an\u001F%cI\u001F%s\u001F%ae", $"{prevSha}..HEAD" },
                        clone.Dir, Timeout: LocalGitTimeout), ct);
                    var (parsed, truncated) = ParseChangelog(log.StdOut, ChangelogCommitCap);
                    var ordering = 0;
                    foreach (var entry in parsed)
                    {
                        rows.Add(new OeProjectBuildCommit
                        {
                            OrganizationId = orgId,
                            ProjectBuildId = build.Id,
                            ProjectRepositoryId = clone.RepositoryId,
                            ShortHash = Truncate(entry.ShortHash, 64),
                            Message = entry.Subject,
                            Author = Truncate(entry.Author, 250),
                            AuthorEmail = entry.AuthorEmail is { } email ? Truncate(email, 320) : null,
                            CommittedAt = entry.CommittedAt,
                            Ordering = ordering++,
                        });
                    }
                    if (truncated)
                    {
                        var more = SummaryNote(orgId, build.Id, clone.RepositoryId.Value,
                            $"...and more commits not shown (the changelog is capped at {ChangelogCommitCap}).");
                        more.Ordering = ordering;
                        rows.Add(more);
                    }
                    if (parsed.Count == 0 && !truncated)
                    {
                        rows.Add(SummaryNote(orgId, build.Id, clone.RepositoryId.Value, "No new commits since the last successful build."));
                    }
                }
            }

            _db.OeProjectBuildCommits.AddRange(rows);
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The commit per repository that <paramref name="build"/>'s changelog is measured
    /// from: the newest finished build of the <em>same pipeline and branch</em> (a pipeline
    /// moved to another branch starts over rather than reading as a force-push). Pipelines of one
    /// solution watch different branches and each build clones only its own branch, so
    /// a build of another pipeline pins a commit this clone usually doesn't have, which
    /// read as a force-push on nearly every build. A preview build is a check, not
    /// something that shipped (#994), and a pull-request build is of a commit that
    /// isn't on the branch yet, so neither becomes the baseline - the same builds
    /// <c>FindUnchangedAppsAsync</c> leaves out.
    /// <para>Per repository it is the newest such build that recorded a commit for it: a
    /// build that could not say which commit it built would otherwise make the next one
    /// read as the repository's first build (#1453). How far back it looks is capped at
    /// <see cref="ChangelogBaselineLookback"/> builds.</para>
    /// </summary>
    internal static async Task<Dictionary<int, string>> FindChangelogBaselineAsync(AppDbContext db, OeProjectBuild build, CancellationToken ct)
    {
        var candidates = await db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.ProjectId == build.ProjectId && b.PipelineId == build.PipelineId && b.Branch == build.Branch
                        && b.Id != build.Id
                        && b.Status == ProjectBuildStatus.Ready
                        && b.BcTarget == ProjectBuildTarget.Current
                        && b.Trigger != ProjectBuildTrigger.PullRequest)
            .OrderByDescending(b => b.StartedAt).ThenByDescending(b => b.Id)
            .Select(b => b.Id)
            .Take(ChangelogBaselineLookback)
            .ToListAsync(ct);

        var prevByRepo = new Dictionary<int, string>();
        if (candidates.Count == 0) return prevByRepo;

        var rows = await db.OeProjectBuildRepoCommits.AsNoTracking()
            .Where(c => candidates.Contains(c.ProjectBuildId) && c.ProjectRepositoryId != null && c.CommitHash != "")
            .Select(c => new { c.Id, c.ProjectBuildId, RepoId = c.ProjectRepositoryId!.Value, c.CommitHash })
            .ToListAsync(ct);
        var newestFirst = candidates.Select((id, rank) => (id, rank)).ToDictionary(x => x.id, x => x.rank);
        // A build that recorded its commits more than once (a rerun) keeps its latest row.
        foreach (var group in rows.GroupBy(c => c.RepoId))
        {
            prevByRepo[group.Key] = group
                .OrderBy(c => newestFirst[c.ProjectBuildId]).ThenByDescending(c => c.Id)
                .First().CommitHash;
        }
        return prevByRepo;
    }

    /// <summary>How many earlier builds the changelog looks back through for one that recorded its commit.</summary>
    internal const int ChangelogBaselineLookback = 50;

    private static OeProjectBuildCommit SummaryNote(int orgId, int buildId, int? repoId, string text) => new()
    {
        OrganizationId = orgId,
        ProjectBuildId = buildId,
        ProjectRepositoryId = repoId,
        ShortHash = string.Empty,
        Message = text,
        Author = string.Empty,
        CommittedAt = null,
        Ordering = 0,
    };

    /// <summary>
    /// Parses <c>git log</c> output formatted as short-hash / author / committer-date
    /// / subject / author email (missing from output recorded before #1464), separated by the ASCII unit-separator (0x1F) with one commit per
    /// line, into changelog entries. Returns whether the range exceeded
    /// <paramref name="cap"/> (the caller passed <c>cap + 1</c> to <c>-n</c>).
    /// </summary>
    internal static (IReadOnlyList<ChangelogEntry> Entries, bool Truncated) ParseChangelog(string stdout, int cap)
    {
        var entries = new List<ChangelogEntry>();
        if (string.IsNullOrWhiteSpace(stdout)) return (entries, false);

        foreach (var line in stdout.Split('\n'))
        {
            if (line.Length == 0) continue;
            var parts = line.Split('\u001F');
            if (parts.Length < 4) continue;
            DateTime? date = DateTimeOffset.TryParse(parts[2].Trim(), out var dto) ? dto.UtcDateTime : null;
            entries.Add(new ChangelogEntry(parts[0].Trim(), parts[1].Trim(), date, parts[3].Trim(),
                parts.Length > 4 && parts[4].Trim() is { Length: > 0 } email ? email : null));
        }

        var truncated = entries.Count > cap;
        if (truncated) entries = entries.Take(cap).ToList();
        return (entries, truncated);
    }

    private static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;

    // ── ProjectBuild artifacts + logs ───────────────────────────────────────

    /// <summary>
    /// Zips each discovered app's folder for <see cref="OeProjectBuildArtifactSource"/>, keyed
    /// by normalised app id. A folder past <see cref="SharedExtensionSource"/>'s limits, or one
    /// that cannot be read, is left out with a line in the build log: the build itself is
    /// never failed for it.
    /// </summary>
    private Dictionary<string, PendingSource> CaptureSources(IReadOnlyList<DiscoveredApp> discovered, List<PendingLog> logs)
    {
        var sources = new Dictionary<string, PendingSource>(StringComparer.Ordinal);
        var dirs = discovered.Select(d => d.ProjectDir).ToList();
        foreach (var app in discovered)
        {
            try
            {
                var atRoot = string.Equals(Path.GetFullPath(app.ProjectDir).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(app.Repo.Dir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);
                var (zip, refusal) = SharedExtensionSource.Capture(app.ProjectDir, dirs, atRoot);
                if (zip is null)
                {
                    logs.Add(new PendingLog(app.Repo.RepositoryId, "Build",
                        $"New workspaces cannot copy {app.Manifest.Name} from this build, because {refusal}."));
                    continue;
                }
                var folder = Path.GetRelativePath(app.Repo.Dir, app.ProjectDir).Replace('\\', '/');
                sources[NormalizeAppId(app.Manifest.Id)] = new PendingSource(
                    folder == "." ? string.Empty : folder, app.Repo.Url, app.Repo.CommitSha ?? string.Empty, zip);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not keep the source of {App} for new workspaces.", app.Manifest.Name);
                logs.Add(new PendingLog(app.Repo.RepositoryId, "Build",
                    $"New workspaces cannot copy {app.Manifest.Name} from this build, because its folder could not be read."));
            }
        }
        return sources;
    }

    /// <summary>
    /// Replaces the build's retained deliverables with <paramref name="artifacts"/> (clears stale
    /// rows so a retry doesn't duplicate), each with its source when <paramref name="sources"/>
    /// holds one for its app.
    /// </summary>
    private async Task PersistArtifactsAsync(OeProjectBuild build, List<PendingArtifact> artifacts,
        IReadOnlyDictionary<string, PendingSource> sources, CancellationToken ct)
    {
        var stale = await _db.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == build.Id).ToListAsync(ct);
        if (stale.Count > 0) _db.OeProjectBuildArtifacts.RemoveRange(stale);

        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var a in artifacts)
        {
            var row = new OeProjectBuildArtifact
            {
                OrganizationId = build.OrganizationId,
                ProjectBuildId = build.Id,
                FileName = Truncate(a.FileName, 400),
                AppId = a.AppId,
                AppName = Truncate(a.AppName, 250),
                AppVersion = Truncate(a.AppVersion, 50),
                RuntimeVersion = a.Runtime is null ? null : Truncate(a.Runtime, 50),
                SizeBytes = a.Content.LongLength,
                Content = a.Content,
                CarriedFromBuildId = a.CarriedFromBuildId,
                CreatedAt = now,
            };
            _db.OeProjectBuildArtifacts.Add(row);
            if (a.AppId is not null && sources.TryGetValue(NormalizeAppId(a.AppId), out var source))
            {
                _db.OeProjectBuildArtifactSources.Add(new OeProjectBuildArtifactSource
                {
                    OrganizationId = build.OrganizationId,
                    Artifact = row,
                    Folder = Truncate(source.Folder, 400),
                    RepositoryUrl = Truncate(source.RepositoryUrl, 500),
                    CommitSha = Truncate(source.CommitSha, 64),
                    Content = source.Zip,
                    CreatedAt = now,
                });
            }
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Replaces the build's links to the shared extensions it compiled against (clears stale
    /// rows so a retry doesn't duplicate). An app a stored upload later overwrote in the
    /// symbols is never among them: the resolver skips anything an upload carries.
    /// Best-effort, like the logs: the apps compiled whatever happens here, so a failure
    /// only costs the record, never the build.
    /// </summary>
    private async Task PersistSharedDependenciesAsync(OeProjectBuild build, List<ResolvedBuildArtifact> shared, CancellationToken ct)
    {
        try
        {
            var stale = await _db.OeProjectBuildDependencies.Where(d => d.ProjectBuildId == build.Id).ToListAsync(ct);
            if (stale.Count > 0) _db.OeProjectBuildDependencies.RemoveRange(stale);

            // The artifact ids were read before compiling. A rerun of the source build in
            // the meantime replaces its rows under new ids, and inserting the old id would
            // break the foreign key; the source build and app id still say what was used.
            var artifactIds = shared.Select(d => d.ArtifactId).ToList();
            var stillThere = await _db.OeProjectBuildArtifacts.AsNoTracking()
                .Where(a => artifactIds.Contains(a.Id))
                .Select(a => a.Id)
                .ToListAsync(ct);

            var now = _clock.GetUtcNow().UtcDateTime;
            foreach (var d in shared)
            {
                _db.OeProjectBuildDependencies.Add(new OeProjectBuildDependency
                {
                    OrganizationId = build.OrganizationId,
                    ProjectBuildId = build.Id,
                    AppId = d.AppId,
                    AppName = Truncate(d.AppName, 250),
                    AppVersion = Truncate(d.AppVersion, 50),
                    SourceArtifactId = stillThere.Contains(d.ArtifactId) ? d.ArtifactId : null,
                    SourceProjectId = d.ProjectId,
                    SourceBuildId = d.BuildId,
                    CreatedAt = now,
                });
            }
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Recording the shared extensions build {BuildId} compiled against failed; the build is unaffected.", build.Id);
            // Only these rows are let go: the build itself stays tracked, and later saves
            // of its status must not retry the failed insert.
            foreach (var entry in _db.ChangeTracker.Entries<OeProjectBuildDependency>().ToList())
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    /// <summary>Replaces the build's logs with <paramref name="logs"/> (idempotent across the success-path and the failure finally).</summary>
    private async Task PersistLogsAsync(OeProjectBuild build, List<PendingLog> logs, CancellationToken ct)
    {
        var stale = await _db.OeProjectBuildLogs.Where(l => l.ProjectBuildId == build.Id).ToListAsync(ct);
        if (stale.Count > 0) _db.OeProjectBuildLogs.RemoveRange(stale);

        var now = _clock.GetUtcNow().UtcDateTime;
        var ordering = 0;
        foreach (var l in logs)
        {
            _db.OeProjectBuildLogs.Add(new OeProjectBuildLog
            {
                OrganizationId = build.OrganizationId,
                ProjectBuildId = build.Id,
                ProjectRepositoryId = l.RepoId,
                Section = Truncate(l.Section, 250),
                Content = l.Content,
                Ordering = ordering++,
                CreatedAt = now,
            });
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Replaces the build's compiler diagnostics with <paramref name="diagnostics"/>.
    /// Clears stale rows first, like the logs, so a rebuild reports the latest
    /// attempt rather than accumulating both.
    /// </summary>
    private async Task PersistDiagnosticsAsync(OeProjectBuild build, List<PendingDiagnostic> diagnostics, CancellationToken ct)
    {
        var stale = await _db.OeProjectBuildDiagnostics
            .Where(d => d.ProjectBuildId == build.Id).ToListAsync(ct);
        if (stale.Count == 0 && diagnostics.Count == 0) return;
        if (stale.Count > 0) _db.OeProjectBuildDiagnostics.RemoveRange(stale);

        var ordering = 0;
        foreach (var d in diagnostics)
        {
            _db.OeProjectBuildDiagnostics.Add(new OeProjectBuildDiagnostic
            {
                OrganizationId = build.OrganizationId,
                ProjectBuildId = build.Id,
                ProjectRepositoryId = d.RepoId,
                Path = Truncate(d.RelativePath, 1000),
                Line = d.Diagnostic.Line,
                Column = d.Diagnostic.Column,
                Severity = d.Diagnostic.Severity,
                Code = Truncate(d.Diagnostic.Code, 50),
                Message = d.Diagnostic.Message,
                Ordering = ordering++,
            });
        }
        await _db.SaveChangesAsync(ct);
    }

    // ── Clone ───────────────────────────────────────────────────────────

    private async Task<List<ClonedRepo>> CloneRepositoriesAsync(
        OeProject project, string buildRoot, List<BuildAppResult> results, List<PendingLog> logs,
        ProjectBuildOptions options, string? branch, bool automated, CancellationToken ct)
    {
        var gitPath = NullIfBlank(Environment.GetEnvironmentVariable("GIT_PATH")) ?? "git";
        var clones = new List<ClonedRepo>();

        // The branch came from a form a person filled in, so it is held to the
        // same rule here, at the boundary that runs git, as the pipeline editor
        // held it to - a stored value that predates the rule, or a second caller,
        // must not reach the command line unchecked.
        if (branch is not null && !GitBranchName.IsValid(branch))
        {
            foreach (var repo in project.Repositories)
            {
                results.Add(new BuildAppResult(repo.DisplayName, string.Empty, ProjectBuildResultStatus.Failed,
                    "The pipeline's branch name is not one git accepts. Edit the pipeline and correct it.", RepoUrl: repo.Url));
            }
            logs.Add(new PendingLog(null, "Build", "Refused a branch name that git does not accept."));
            return clones;
        }
        var index = 0;
        foreach (var repo in project.Repositories)
        {
            var dest = Path.Combine(buildRoot, $"repo-{index++}");
            // Nobody has confirmed they can read this repository, so it is not cloned
            // with anyone's access - the person who started the build, or the App's on
            // a pull request. See OeProjectRepository.AccessConfirmedAt.
            if (!repo.IsAccessConfirmed)
            {
                // Failed, for want of a "skipped" result status: the message says why.
                results.Add(new BuildAppResult(RepositoryLabel(repo), string.Empty, ProjectBuildResultStatus.Failed,
                    UnconfirmedRepositoryMessage, RepoUrl: repo.Url));
                logs.Add(new PendingLog(repo.Id, RepositoryLabel(repo), UnconfirmedRepositoryMessage));
                continue;
            }
            // A pull-request build has no user, so there is nothing personal to
            // clone with: it clones as the app's installation instead, in the same
            // http.extraHeader shape a token travels in (#627). A manual build
            // clones as the person who started it - their connected GitHub
            // account first, their stored build token after that. A build the
            // pipeline started on its own clones as the installation too, once
            // GitHub has said the person who turned that on can still read the
            // repository; asked here, right before the clone, because the build
            // may have waited in the queue since it was started (#1990).
            IReadOnlyList<CloneCredential> credentials;
            if (options.InstallationToken is not null)
            {
                credentials = repo.Provider == RepositoryProvider.GitHub
                    ? [new CloneCredential(options.InstallationToken, "the installation")]
                    : [];
            }
            else if (automated)
            {
                var clone = await _credentials.ResolveForAutomationAsync(repo.Provider, repo.Url, ct);
                // No answer, a minute after there was one: the build stops with that as
                // its reason rather than compiling with a repository missing.
                if (AutomationCloneRefusal(clone.Checked) is { } stop)
                {
                    throw new PlanValidationException(new Dictionary<string, string> { ["Build"] = stop });
                }
                if (clone.Refusal is { } refusal)
                {
                    // Failed, for want of a "skipped" result status: the message says why.
                    results.Add(new BuildAppResult(repo.DisplayName, string.Empty, ProjectBuildResultStatus.Failed,
                        refusal, RepoUrl: repo.Url));
                    logs.Add(new PendingLog(repo.Id, repo.DisplayName, $"Skipped: {refusal}"));
                    continue;
                }
                credentials = clone.Credentials;
            }
            else
            {
                credentials = await _credentials.ResolveAsync(repo.Provider, ct);
            }
            if (credentials.Count == 0)
            {
                var reason = options.InstallationToken is not null
                    ? $"This build was started from a pull request, and the workbench can only reach {RepositoryProvider.GitHub.DisplayName()} repositories that way. Build this solution by hand to include the {repo.Provider.DisplayName()} repository."
                    : $"{CloneCredentialResolver.NothingToCloneWith(repo.Provider)} Then rebuild.";
                results.Add(new BuildAppResult(repo.DisplayName, string.Empty, ProjectBuildResultStatus.Failed,
                    reason, RepoUrl: repo.Url));
                logs.Add(new PendingLog(repo.Id, repo.DisplayName,
                    options.InstallationToken is not null
                        ? $"Skipped: a pull-request build has no credential for a {repo.Provider.DisplayName()} repository."
                        : $"Skipped: nothing to reach {repo.Provider.DisplayName()} with for the user who started this build."));
                continue;
            }

            // A blobless single-branch clone keeps the full commit history (so the
            // changelog's `git log <prev>..<new>` and the force-push ancestry check
            // work) while fetching file blobs lazily on checkout — close to a
            // depth-1 clone's transfer for the working tree, but with the metadata
            // the changelog needs. The token travels in the environment
            // (GIT_CONFIG_* http.extraHeader), never in the URL, on disk, or in the
            // world-readable process argv.
            var args = new List<string> { "clone", "--filter=blob:none", "--single-branch", "--quiet" };
            // The pipeline's watched branch, when it names one. A repository
            // without that branch fails its clone with git's own message, which
            // names the branch - the same as any other clone failure.
            if (branch is not null) args.AddRange(["--branch", branch]);
            args.AddRange([repo.Url, dest]);
            var (result, used, cloneFailure) = await CloneWithAsync(gitPath, args, buildRoot, dest, BuildCloneTimeout(), credentials, repo, ct);
            var pat = used.Secret;
            var env = GitAuthEnv(repo.Provider, pat);
            var cloneLog = Sanitize(string.Join("\n", new[] { result.StdOut, result.StdErr }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim(), credentials);
            if (result.Succeeded && Directory.Exists(dest))
            {
                // The pull request's own repository is moved onto the head commit
                // the delivery named. The clone above is of the default branch, so
                // the commit under review usually is not in it yet - fetch exactly
                // that object and detach onto it. Everything else about the build
                // (symbols, dependency order, ingest) is then identical to a manual
                // one, which is the point.
                // The branch is read before that checkout, which detaches HEAD: a build
                // on push of the default branch still records which branch it was.
                var clonedBranch = branch is null ? await CaptureBranchAsync(gitPath, dest, ct) : branch;
                var commit = options.HeadSha is { Length: > 0 } headSha && options.RepositoryId == repo.Id
                    ? headSha
                    : options.PinnedCommits?.GetValueOrDefault(repo.Id);
                if (commit is not null)
                {
                    var checkedOut = await CheckoutCommitAsync(gitPath, dest, commit, env, pat, repo, logs, results,
                        shallow: options.InstallationToken is not null, ct);
                    if (!checkedOut) continue;
                }

                if (!await PullGitLfsFilesAsync(gitPath, dest, repo, pat, logs, results, ct)) continue;

                var (sha, date) = await CaptureCommitAsync(gitPath, dest, ct);
                // git checked out exactly this commit a moment ago, so when it can't name
                // HEAD now, the commit it was asked for is the answer (#1453).
                if (sha is null && commit is { Length: 40 }) sha = commit;
                clones.Add(new ClonedRepo(dest, repo.Url, sha, date, repo.Id, repo.DisplayName, clonedBranch));
                logs.Add(new PendingLog(repo.Id, repo.DisplayName,
                    $"Cloned {repo.Url} at {(sha is null ? "(unknown commit)" : sha)} using {used.Source}.{(cloneLog.Length > 0 ? "\n" + cloneLog : "")}"));
            }
            else
            {
                results.Add(new BuildAppResult(repo.DisplayName, string.Empty, ProjectBuildResultStatus.Failed,
                    $"git clone failed: {cloneFailure}".Trim(), RepoUrl: repo.Url));
                logs.Add(new PendingLog(repo.Id, repo.DisplayName, $"git clone failed (exit {result.ExitCode}): {cloneFailure}".Trim()));
                _logger.LogWarning("Project {ProjectId}: clone of {Repo} exited {Exit}.", project.Id, repo.DisplayName, result.ExitCode);
            }
        }
        return clones;
    }

    /// <summary>
    /// Runs a clone with each of <paramref name="credentials"/> in turn until one
    /// succeeds, and returns the last outcome with the credential it was tried
    /// with.
    ///
    /// <para>Trying rather than choosing is deliberate: the connected GitHub
    /// account reaches only the repositories the App is installed on, and the
    /// build token may reach more or fewer, and only git knows which for the
    /// repository in front of it. A failed attempt's directory is removed before
    /// the next, because git refuses to clone into a path that exists.</para>
    ///
    /// <para><c>Failure</c> describes every attempt, not just the last, so a person
    /// reading a failed clone can tell which of their credentials was refused and
    /// why - the last error alone once sent someone chasing the wrong token.</para>
    /// </summary>
    private async Task<(ProcessRunResult Result, CloneCredential Used, string Failure)> CloneWithAsync(
        string gitPath, IReadOnlyList<string> args, string workDir, string dest, TimeSpan timeout,
        IReadOnlyList<CloneCredential> credentials, OeProjectRepository repo, CancellationToken ct)
    {
        ProcessRunResult result = null!;
        CloneCredential used = null!;
        var attempts = new List<(CloneCredential Credential, string StdErr)>(credentials.Count);
        for (var i = 0; i < credentials.Count; i++)
        {
            used = credentials[i];
            result = await _processRunner.RunAsync(new ProcessRunRequest(
                gitPath, args, workDir, GitAuthEnv(repo.Provider, used.Secret), timeout), ct);
            if (result.Succeeded && Directory.Exists(dest)) return (result, used, string.Empty);
            attempts.Add((used, result.StdErr));
            if (i + 1 < credentials.Count)
            {
                _logger.LogInformation(
                    "Clone of {Repo} using {Source} exited {Exit}; trying {Next}.",
                    repo.DisplayName, used.Source, result.ExitCode, credentials[i + 1].Source);
                TryDeleteDirectory(dest);
            }
        }
        return (result, used, DescribeCloneFailures(attempts, credentials));
    }

    /// <summary>
    /// Why a build or a discovery left a repository out: nobody has confirmed they can
    /// read it. Shown on the build's results and log, and on the pipeline editor.
    /// </summary>
    internal const string UnconfirmedRepositoryMessage =
        "Left out of this build because nobody has confirmed they can open this repository. Someone who can open it should press Confirm access on the solution's Repositories tab, then build again.";

    /// <summary>
    /// What to call a repository in a build's results and log: its display name, which
    /// is optional, else the last part of its address, else the address.
    /// </summary>
    internal static string RepositoryLabel(OeProjectRepository repo)
    {
        if (!string.IsNullOrWhiteSpace(repo.DisplayName)) return repo.DisplayName;
        var last = repo.Url.TrimEnd('/').Split('/').LastOrDefault();
        if (last is { Length: > 0 } && last.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) last = last[..^4];
        return string.IsNullOrWhiteSpace(last) ? repo.Url : last;
    }

    /// <summary>The build log's note for extensions left out as test apps (#1130).</summary>
    internal static string DescribeSkippedTestApps(IReadOnlyList<string> names)
    {
        var distinct = names.Distinct(StringComparer.Ordinal).ToList();
        return distinct.Count == 1
            ? $"Not built: {distinct[0]}. It depends on Microsoft's test framework, so it is a test app rather than an extension to ship."
            : $"Not built: {string.Join(", ", distinct)}. They depend on Microsoft's test framework, so they are test apps rather than extensions to ship.";
    }

    /// <summary>
    /// The whole-build error when nothing was found to compile. The per-repository
    /// reasons are the only record of why, and a thrown build keeps only this
    /// message, so a repository that could not be checked out (no credential for
    /// the person who started the build, a failed clone) is named here rather than
    /// reported as a repository without extensions.
    /// </summary>
    internal static string DescribeNothingToBuild(IReadOnlyList<BuildAppResult> failures)
    {
        if (failures.Count == 0)
        {
            return "No buildable extensions were found. Check the repositories contain an app.json outside test folders, for an extension that is not a test app.";
        }
        // git's own error can run over several lines; this becomes a headline, a
        // notification's first line and a check-run summary, so keep it on one.
        static string OneLine(string? text) => Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
        var reasons = failures.Select(f => OneLine(f.Message)).Distinct(StringComparer.Ordinal).ToList();
        return failures.Count > 1 && reasons.Count == 1
            ? $"Nothing was built. {reasons[0]}"
            : "Nothing was built. " + string.Join(" ", failures.Select(f => $"{f.AppName}: {OneLine(f.Message)}"));
    }

    /// <summary>
    /// Words for a clone that failed with every credential it had. One attempt
    /// reads as git's own error, as it always has; several name each credential
    /// before its error, so "the build token was refused" and "the connected
    /// account was refused" stop looking identical. Secrets are scrubbed from
    /// every attempt's output, not only the one that produced it.
    /// </summary>
    internal static string DescribeCloneFailures(
        IReadOnlyList<(CloneCredential Credential, string StdErr)> attempts,
        IReadOnlyList<CloneCredential> credentials)
    {
        if (attempts.Count == 0) return string.Empty;
        if (attempts.Count == 1) return Sanitize(attempts[0].StdErr ?? string.Empty, credentials).Trim();

        return string.Join(" ", attempts.Select(a =>
        {
            var error = Regex.Replace(Sanitize(a.StdErr ?? string.Empty, credentials), @"\s+", " ").Trim().TrimEnd('.');
            return $"With {a.Credential.Source}: {(error.Length > 0 ? error : "failed without a message")}.";
        }));
    }

    /// <summary>
    /// Fetches one commit into an already-cloned repository and detaches onto it,
    /// returning whether it worked.
    ///
    /// <para>A shallow single-commit fetch is what a pull-request build needs and
    /// all it needs: the head commit is on a branch the blobless single-branch
    /// clone did not follow, and nothing downstream reads history from this
    /// repository - the changelog is a manual build's concern. A failure is that
    /// repository's failure, not the whole build's, so it is recorded the way a
    /// clone failure is: the head may have been force-pushed away between GitHub
    /// telling us and us asking, which is an ordinary race rather than a fault.</para>
    /// </summary>
    private async Task<bool> CheckoutCommitAsync(
        string gitPath, string cloneDir, string commitSha, Dictionary<string, string> env, string pat,
        OeProjectRepository repo, List<PendingLog> logs, List<BuildAppResult> results, bool shallow, CancellationToken ct)
    {
        // The commit reaches this method from a GitHub webhook, so it is checked
        // against what a git object name can be before it goes on a command line.
        // The webhook parser refuses anything else too; this is the guard at the
        // boundary that actually runs git, and it is the one that has to hold if a
        // second caller ever arrives.
        if (!CommitShaRegex.IsMatch(commitSha))
        {
            results.Add(new BuildAppResult(repo.DisplayName, string.Empty, ProjectBuildResultStatus.Failed,
                "The build was not given a commit that could be checked out.", RepoUrl: repo.Url));
            logs.Add(new PendingLog(repo.Id, repo.DisplayName, "Refused a commit name that is not a git object id."));
            _logger.LogWarning(
                "Build: refused a commit name that is not a git object id in {Repo}.", repo.DisplayName);
            return false;
        }

        // A pull-request head is fetched shallow: nothing reads history from that
        // repository. A build on push is not, because the changelog walks this clone's
        // history and a shallow fetch would graft it at the pushed commit; usually the
        // commit is already on the cloned branch and the fetch has nothing to bring (#1079).
        string[] fetch = shallow
            // "--" ends git's option parsing, so a revision beginning with a dash
            // can never be read as a switch.
            ? ["-C", cloneDir, "fetch", "--depth", "1", "origin", "--", commitSha]
            : ["-C", cloneDir, "fetch", "origin", "--", commitSha];
        var outcome = await _processRunner.RunAsync(new ProcessRunRequest(
            gitPath, fetch, cloneDir, env, BuildCloneTimeout()), ct);
        if (outcome.Succeeded)
        {
            outcome = await _processRunner.RunAsync(new ProcessRunRequest(
                gitPath, new[] { "-C", cloneDir, "checkout", "--detach", commitSha }, cloneDir, env,
                // The clone is blobless, so the checkout downloads the commit's files:
                // it gets the clone's limit, not the local one.
                BuildCloneTimeout()), ct);
            if (outcome.Succeeded)
            {
                logs.Add(new PendingLog(repo.Id, repo.DisplayName, $"Checked out {commitSha}."));
                return true;
            }
        }

        var detail = Sanitize(string.IsNullOrWhiteSpace(outcome.StdErr) ? outcome.StdOut : outcome.StdErr, pat).Trim();
        results.Add(new BuildAppResult(repo.DisplayName, string.Empty, ProjectBuildResultStatus.Failed,
            $"Could not check out the commit this build was asked to build ({Short(commitSha)}). It may have been replaced since.",
            RepoUrl: repo.Url));
        logs.Add(new PendingLog(repo.Id, repo.DisplayName, $"Could not check out {commitSha}: {detail}".Trim()));
        _logger.LogWarning("Build: could not check out {CommitSha} in {Repo}.", commitSha, repo.DisplayName);
        return false;
    }

    /// <summary>
    /// Downloads the files a repository keeps in Git LFS into its checkout, returning
    /// whether the build can go on with it. A repository with no LFS rule in any
    /// <c>.gitattributes</c> is left alone, so git-lfs is only ever needed for one that uses it.
    ///
    /// <para>The clone leaves every LFS file as a small pointer (see <see cref="GitAuthEnv"/>),
    /// and a pointer compiled in place of a symbol, a layout or an image breaks the build or,
    /// worse, the extension. So a failed download fails the repository with git's reason,
    /// rather than letting it build on pointers.</para>
    ///
    /// <para>Everything is downloaded, Microsoft's symbols included: an on-premises
    /// repository's committed copies can be the only source of a localised app or a
    /// specific update. The include and exclude are explicit so a repository's
    /// <c>.lfsconfig</c> cannot narrow the download and leave pointers behind on success.</para>
    /// </summary>
    private async Task<bool> PullGitLfsFilesAsync(
        string gitPath, string cloneDir, OeProjectRepository repo, string pat,
        List<PendingLog> logs, List<BuildAppResult> results, CancellationToken ct)
    {
        if (!UsesGitLfs(cloneDir)) return true;

        var env = GitLfsPullEnv(repo.Provider, pat, repo.Url);
        ProcessRunResult outcome;
        // The repository's own store from earlier builds, so only what changed is downloaded.
        using (var store = _lfsCache is null ? null : await _lfsCache.EnterAsync(repo.Id, repo.Url, ct))
        {
            if (store is not null) AddGitConfig(env, "lfs.storage", store.Value);
            outcome = await _processRunner.RunAsync(new ProcessRunRequest(
                gitPath, ["-C", cloneDir, "lfs", "pull", "--include=*", "--exclude="],
                cloneDir, env, BuildCloneTimeout()), ct);
        }
        if (outcome.Succeeded)
        {
            logs.Add(new PendingLog(repo.Id, repo.DisplayName,
                "Downloaded the files this repository keeps in Git LFS."));
            return true;
        }

        var detail = Sanitize(string.IsNullOrWhiteSpace(outcome.StdErr) ? outcome.StdOut : outcome.StdErr, pat).Trim();
        results.Add(new BuildAppResult(repo.DisplayName, string.Empty, ProjectBuildResultStatus.Failed,
            $"Could not download the files this repository keeps in Git LFS: {Regex.Replace(detail, @"\s+", " ")}".Trim(),
            RepoUrl: repo.Url));
        logs.Add(new PendingLog(repo.Id, repo.DisplayName, $"git lfs pull failed (exit {outcome.ExitCode}): {detail}".Trim()));
        _logger.LogWarning("Build: Git LFS download in {Repo} exited {Exit}.", repo.DisplayName, outcome.ExitCode);
        return false;
    }

    /// <summary>Whether any <c>.gitattributes</c> in the checkout sends files to Git LFS.</summary>
    internal static bool UsesGitLfs(string cloneDir) =>
        Directory.EnumerateFiles(cloneDir, ".gitattributes", NoLinksRecursive)
            .Any(f => File.ReadLines(f).Any(l => !l.TrimStart().StartsWith('#') && l.Contains("filter=lfs", StringComparison.Ordinal)));

    /// <summary>
    /// Whether a file is a Git LFS pointer rather than the content it stands for. A
    /// pointer is a few lines of text under a kilobyte that begins with the spec line.
    /// </summary>
    internal static bool IsGitLfsPointer(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 1024) return false;
        var prefix = "version https://git-lfs.github.com/spec/v1"u8;
        Span<byte> head = stackalloc byte[prefix.Length];
        using var stream = info.OpenRead();
        return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length
            && head.SequenceEqual(prefix);
    }

    /// <summary>
    /// A git object name: hex, and between an abbreviated and a full SHA-1.
    ///
    /// <para><c>git checkout</c> cannot take a <c>--</c> before a revision - that
    /// turns the revision into a pathspec and git refuses it - so this, not an
    /// end-of-options marker, is what keeps a hostile name off that command line.
    /// <c>git fetch</c> does take one, and gets it.</para>
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex CommitShaRegex =
        new("^[0-9a-fA-F]{7,40}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Reads the cloned repo's pinned commit — full SHA + committer date (UTC) —
    /// for build provenance. Best-effort: a failure (shallow clone oddity, missing
    /// HEAD) returns nulls rather than failing the build.
    /// </summary>
    private async Task<(string? Sha, DateTime? Date)> CaptureCommitAsync(string gitPath, string cloneDir, CancellationToken ct)
    {
        try
        {
            // %H = full SHA, %cI = committer date (strict ISO-8601), tab-separated.
            var r = await _processRunner.RunAsync(new ProcessRunRequest(
                gitPath, new[] { "-C", cloneDir, "show", "-s", "--format=%H%x09%cI", "HEAD" }, cloneDir,
                LocalGitEnv, LocalGitTimeout), ct);
            var parts = r.Succeeded ? r.StdOut.Trim().Split('\t') : [];
            var sha = parts.Length > 0 && CommitShaRegex.IsMatch(parts[0].Trim()) ? parts[0].Trim() : null;
            if (sha is not null)
            {
                DateTime? date = parts.Length > 1 && DateTimeOffset.TryParse(parts[1].Trim(), out var dto)
                    ? dto.UtcDateTime : null;
                return (sha, date);
            }

            // A build that can't say which commit it built has nothing to compare the next
            // one with, so every extension reads as changed and is published again (#1453).
            // git's own words are the only clue to why, so they are logged, and the commit is
            // asked for a second way that reads only the ref, not the commit object.
            _logger.LogWarning(
                "Could not read the commit for {CloneDir}: git show exited {ExitCode}: {StdErr}",
                cloneDir, r.ExitCode, r.StdErr.Trim());
            var parsed = await _processRunner.RunAsync(new ProcessRunRequest(
                gitPath, new[] { "-C", cloneDir, "rev-parse", "--verify", "HEAD" }, cloneDir,
                LocalGitEnv, LocalGitTimeout), ct);
            var fallback = parsed.StdOut.Trim();
            if (parsed.Succeeded && CommitShaRegex.IsMatch(fallback)) return (fallback, null);
            _logger.LogWarning(
                "Could not read the commit for {CloneDir}: git rev-parse exited {ExitCode}: {StdErr}",
                cloneDir, parsed.ExitCode, parsed.StdErr.Trim());
            return (null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the commit for {CloneDir}; build provenance will be incomplete.", cloneDir);
            return (null, null);
        }
    }

    /// <summary>
    /// The branch a clone is on: the repository's default branch for a clone that
    /// named none. Null when HEAD is detached (a pull request's head commit) or git
    /// can't say; best-effort, like <see cref="CaptureCommitAsync"/>.
    /// </summary>
    private async Task<string?> CaptureBranchAsync(string gitPath, string cloneDir, CancellationToken ct)
    {
        try
        {
            var r = await _processRunner.RunAsync(new ProcessRunRequest(
                gitPath, new[] { "-C", cloneDir, "symbolic-ref", "--short", "-q", "HEAD" }, cloneDir,
                Timeout: LocalGitTimeout), ct);
            var name = r.Succeeded ? r.StdOut.Trim() : string.Empty;
            return name.Length > 0 && GitBranchName.IsValid(name) ? name : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the branch for {CloneDir}.", cloneDir);
            return null;
        }
    }

    // ── Symbols ─────────────────────────────────────────────────────────

    /// <summary>Extracts every Microsoft <c>.app</c> from the downloaded artifact set into <paramref name="symbolsDir"/>.</summary>
    private void ExtractArtifactSymbols(BcArtifactDownload download, string symbolsDir)
    {
        var openedStreams = new List<Stream>();
        try
        {
            var (appUploads, appArchive) = ReleaseZipStaging.OpenBcArtifactZip(download.ApplicationZipPath, isPlatform: false, openedStreams);
            using (appArchive) WriteSymbolApps(appUploads, symbolsDir);
            if (download.PlatformZipPath is not null)
            {
                var (platUploads, platArchive) = ReleaseZipStaging.OpenBcArtifactZip(download.PlatformZipPath, isPlatform: true, openedStreams);
                using (platArchive) WriteSymbolApps(platUploads, symbolsDir);
            }
        }
        finally
        {
            foreach (var s in openedStreams) { try { s.Dispose(); } catch { /* swallow */ } }
        }
    }

    private static void WriteSymbolApps(IReadOnlyList<AppFileUpload> uploads, string symbolsDir)
    {
        foreach (var upload in uploads)
        {
            var dest = Path.Combine(symbolsDir, Path.GetFileName(upload.FileName));
            using var file = File.Create(dest);
            upload.AppStream.CopyTo(file);
        }
    }

    /// <summary>
    /// Reads the operator-supplied dependency symbols stored for the project (the
    /// manual-symbols recovery path). Persisted at the project level, so every
    /// later build benefits. See <c>.design/object-explorer-project-builds.md</c>.
    /// </summary>
    private async Task<List<SupplementalSymbol>> LoadSupplementalSymbolsAsync(int projectId, CancellationToken ct) =>
        await _db.OeProjectSymbols.AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .Select(s => new SupplementalSymbol(s.FileName, s.Content))
            .ToListAsync(ct);

    /// <summary>
    /// Writes the stored uploads into the symbol dir, overwriting a same-named
    /// copy so the upload — the deliberate fix for a dependency nothing else
    /// supplies — takes effect.
    /// </summary>
    private async Task WriteSupplementalSymbolsAsync(int projectId, List<SupplementalSymbol> symbols, string symbolsDir, CancellationToken ct)
    {
        foreach (var symbol in symbols)
        {
            var dest = Path.Combine(symbolsDir, Path.GetFileName(symbol.FileName));
            await File.WriteAllBytesAsync(dest, symbol.Content, ct);
        }
        if (symbols.Count > 0)
        {
            _logger.LogInformation("Merged {Count} supplemental symbol(s) into the build cache for project {ProjectId}.",
                symbols.Count, projectId);
        }
    }

    /// <summary>
    /// Supplies the dependencies nothing else supplied - from Microsoft's public
    /// symbol feeds first, then from the <c>.app</c>s the organisation's earlier
    /// builds retained (a PTE another solution builds, #901 Part 3) - and records in
    /// the build log where each one came from or why it could not be found. An app
    /// counts as supplied when the artifact or a committed <c>.alpackages/</c>
    /// already put it in the symbol dir, when this build compiles it, or when a
    /// stored upload carries it. Never fails the build: an unresolved app fails only
    /// the extensions that need it, at compile time, as a missing dependency always has.
    /// Returns the packages the feeds supplied, which Part 4 ingests as vendor releases,
    /// and adds to <paramref name="shared"/> the apps taken from another solution's build.
    /// </summary>
    private async Task<IReadOnlyList<ResolvedSymbolPackage>> ResolveDependencySymbolsAsync(
        int projectId, IReadOnlyList<DiscoveredApp> discovered, List<SupplementalSymbol> supplemental, string symbolsDir,
        string applicationVersion, string country, List<PendingLog> logs, List<ResolvedBuildArtifact> shared, CancellationToken ct)
    {
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in discovered) provided.Add(NormalizeAppId(app.Manifest.Id));
        foreach (var upload in supplemental)
        {
            using var stream = new MemoryStream(upload.Content, writable: false);
            if (AppPackageReader.TryReadManifest(stream) is { } manifest) provided.Add(NormalizeAppId(manifest.AppId.ToString()));
        }

        var dependencies = discovered
            .SelectMany(d => d.Manifest.Dependencies)
            .Where(d => NormalizeAppId(d.Id).Length > 0)
            .GroupBy(d => NormalizeAppId(d.Id))
            .Select(g => new SymbolDependency(g.Key, g.First().Name,
                g.Select(d => d.Version).OrderByDescending(v => Version.TryParse(v, out var parsed) ? parsed : null).First()))
            .ToList();

        var lines = new List<string>();
        var fromFeeds = new List<ResolvedSymbolPackage>();
        var unresolved = new List<UnresolvedSymbol>(
            await ResolveFromSymbolFeedsAsync(dependencies, symbolsDir, provided, applicationVersion, country, lines, fromFeeds, ct));

        // The feeds only know published apps; a PTE another solution in the
        // organisation builds is in that solution's retained build output.
        var fromBuilds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var outcome = await new BuildArtifactSymbolResolver(_db, _logger).ResolveAsync(
                new BuildArtifactSymbolRequest(projectId, dependencies, symbolsDir, provided, applicationVersion), ct);
            foreach (var hit in outcome.Resolved)
            {
                fromBuilds.Add(hit.AppId);
                if (hit.ProjectId != projectId) shared.Add(hit);
                var source = hit.ProjectId == projectId
                    ? $"this solution's build #{hit.BuildId}"
                    : $"solution {hit.ProjectName}'s build #{hit.BuildId}";
                lines.Add($"Resolved {hit.AppName} {hit.AppVersion} from {source}.");
            }
            // What those apps need in turn and no build carried: the feeds have
            // not been asked about these yet.
            if (outcome.TransitiveMisses.Count > 0)
            {
                unresolved.AddRange(await ResolveFromSymbolFeedsAsync(
                    outcome.TransitiveMisses, symbolsDir, provided, applicationVersion, country, lines, fromFeeds, ct));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Resolving symbols from earlier builds failed; the build continues with the symbols it already has.");
            lines.Add($"Could not look up dependencies in earlier builds: {ex.Message}");
        }

        foreach (var missing in unresolved.Where(u => !fromBuilds.Contains(NormalizeAppId(u.AppId))))
        {
            var wanted = missing.MinVersion is null ? string.Empty : $" {missing.MinVersion} or later";
            lines.Add($"Could not resolve {missing.Name ?? "app"} ({missing.AppId}){wanted}: {missing.Reason}, "
                + "and no successful build of this solution or of a Public or Read-only solution has it.");
        }
        if (lines.Count > 0) logs.Add(new PendingLog(null, "Symbols", string.Join("\n", lines)));
        return fromFeeds;
    }

    /// <summary>
    /// One pass over Microsoft's public symbol feeds: logs a line per package
    /// fetched, adds what it fetched to <paramref name="resolved"/>, and returns
    /// what could not be found. Never throws except on cancellation.
    /// </summary>
    private async Task<IReadOnlyList<UnresolvedSymbol>> ResolveFromSymbolFeedsAsync(
        IReadOnlyList<SymbolDependency> dependencies, string symbolsDir, IReadOnlySet<string> provided,
        string applicationVersion, string country, List<string> lines, List<ResolvedSymbolPackage> resolved, CancellationToken ct)
    {
        SymbolFeedOutcome outcome;
        try
        {
            outcome = await _symbolFeeds.ResolveAsync(
                new SymbolFeedRequest(dependencies, symbolsDir, provided, applicationVersion, country), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The resolver promises not to throw; this keeps that promise from
            // being the only thing between a feed bug and a sunk build.
            _logger.LogWarning(ex, "Symbol feed resolution failed; the build continues with the symbols it already has.");
            lines.Add($"Could not look up dependencies on the public symbol feeds: {ex.Message}");
            return [];
        }

        foreach (var package in outcome.Resolved)
        {
            lines.Add($"Resolved {package.Name} {package.Version} from the {package.Feed}{(package.FromCache ? " (cached)" : string.Empty)}.");
        }
        resolved.AddRange(outcome.Resolved);
        return outcome.Unresolved;
    }

    /// <summary>Copies any third-party symbols the repos committed under <c>.alpackages/</c> into the symbol dir, never through a symbolic link, and never a Git LFS pointer.</summary>
    internal static void CopyCommittedSymbols(IReadOnlyList<string> cloneDirs, string symbolsDir)
    {
        foreach (var cloneDir in cloneDirs)
        {
            foreach (var pkgDir in Directory.EnumerateDirectories(cloneDir, ".alpackages", NoLinksRecursive))
            {
                foreach (var app in Directory.EnumerateFiles(pkgDir, "*.app", NoLinks))
                {
                    // A Git LFS pointer is not a package. The build downloads LFS files
                    // (PullGitLfsFilesAsync), so one is left only where git-lfs could not run.
                    if (IsGitLfsPointer(app)) continue;
                    var dest = Path.Combine(symbolsDir, Path.GetFileName(app));
                    if (!File.Exists(dest)) File.Copy(app, dest);
                }
            }
        }
    }

    /// <summary>The catalogue's ready release for <paramref name="resolved"/>, or null; never imports one.</summary>
    private Task<int?> ExistingParentReleaseAsync(ResolvedArtifact resolved, CancellationToken ct) =>
        _db.OeReleases.AsNoTracking()
            .Where(r => r.DedupKey == resolved.DedupKey && r.DeletedAt == null && r.Status == "ready")
            .Select(r => (int?)r.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Ensures a non-deleted first-party Release exists for the resolved artifact
    /// (so the project Release's <c>ParentReleaseId</c> can point at it), importing
    /// it inline from the already-downloaded zips when absent. Best-effort: a failed
    /// parent import logs and returns null rather than sinking the project build.
    /// </summary>
    private async Task<int?> EnsureParentReleaseAsync(
        ResolvedArtifact resolved, BcArtifactDownload download, int buildReleaseId, CancellationToken ct)
    {
        var existing = await _db.OeReleases.AsNoTracking()
            .Where(r => r.DedupKey == resolved.DedupKey && r.DeletedAt == null)
            .Select(r => new { r.Id, r.Status, r.ImportedAt, r.BcVersion })
            .FirstOrDefaultAsync(ct);

        // Only a current-version build gets here: a next-version build links the
        // catalogue's preview as it is (ExistingParentReleaseAsync, #1140) and leaves
        // refreshing it to the daily sweep. A current build resolves a released
        // artifact, so the prerelease clause below - the sweep's own refresh rule:
        // older than PreviewRefreshAge, a different insider build, not mid-ingest -
        // only applies should a prerelease ever be resolved here.
        int? stalePreviewId = null;
        if (existing is not null)
        {
            // A failed release is replaced straight away, preview or not: it holds
            // no objects to parent onto, and keeping it would hand every later build
            // of this version a broken parent (#1180).
            var refresh = existing.Status != "ingesting"
                && (existing.Status == "failed"
                    || (resolved.IsPrerelease
                        && !string.Equals(existing.BcVersion, resolved.Version, StringComparison.OrdinalIgnoreCase)
                        && _clock.GetUtcNow().UtcDateTime - existing.ImportedAt >= ArtifactReleaseImporter.PreviewRefreshAge));
            if (!refresh)
            {
                return existing.Status == "ingesting"
                    ? await AfterIngestAsync(buildReleaseId, existing.Id, resolved.Label, ct)
                    : existing.Id;
            }
            stalePreviewId = existing.Id;
        }

        // The release this call creates, so a failure of its own import is never
        // mistaken below for someone else's import still running.
        int? createdId = null;
        // Marks the release as being imported by this process from the moment it
        // exists, through the wait for the import gate, so a build waiting on it
        // never takes it for abandoned (#1180).
        IDisposable? tracked = null;
        try
        {
            var metadata = new ReleaseImportMetadata(
                Label: resolved.Label, Kind: "first_party", ParentReleaseId: null, ApplicationVersionId: null,
                DedupKey: resolved.DedupKey, IsPrerelease: resolved.IsPrerelease);
            int parentId;
            if (stalePreviewId is null)
            {
                parentId = await _importer.BeginReleaseAsync(metadata, ct);
                createdId = parentId;
                tracked = _importer.Ingests.Track(parentId);
            }
            else
            {
                // One transaction, so a refused replacement (the quota guard) leaves
                // the org the preview it had - the same rule the daily sweep keeps.
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var stale = await _db.OeReleases.FirstAsync(r => r.Id == stalePreviewId.Value, ct);
                stale.DeletedAt = stale.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                await _db.SaveChangesAsync(ct);
                parentId = await _importer.BeginReleaseAsync(metadata, ct);
                await tx.CommitAsync(ct);
                createdId = parentId;
                tracked = _importer.Ingests.Track(parentId);
                _logger.LogInformation("Replaced release {OldReleaseId} ({Status}) with build {Version} for a project build.",
                    stalePreviewId.Value, existing!.Status, resolved.Version);
            }

            // Whole Business Central releases import one at a time, here and on the
            // import worker alike (#1180).
            using var heavy = await EnterHeavyImportAsync(buildReleaseId, ct);
            var openedStreams = new List<Stream>();
            System.IO.Compression.ZipArchive? appArchive = null;
            System.IO.Compression.ZipArchive? platArchive = null;
            try
            {
                List<AppFileUpload> uploads;
                (uploads, appArchive) = ReleaseZipStaging.OpenBcArtifactZip(download.ApplicationZipPath, isPlatform: false, openedStreams);
                if (download.PlatformZipPath is not null)
                {
                    var (platUploads, archive) = ReleaseZipStaging.OpenBcArtifactZip(download.PlatformZipPath, isPlatform: true, openedStreams);
                    platArchive = archive;
                    uploads = uploads.Concat(platUploads).ToList();
                }
                await _importer.ProcessReleaseAsync(parentId, uploads, storeSymbolReference: false, ct);
            }
            finally
            {
                foreach (var s in openedStreams) { try { s.Dispose(); } catch { /* swallow */ } }
                appArchive?.Dispose();
                platArchive?.Dispose();
            }

            _logger.LogInformation("Auto-imported parent BC release {Label} (release {ParentId}) for a project build.", resolved.Label, parentId);
            return parentId;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // This build was cancelled (a newer commit on its pull request, or a
            // shutdown) part way through an import it started. Nothing else will
            // finish that import, so it is failed now rather than left importing for
            // every later build of this version to wait on (#1180). Whatever was
            // thrown, the build is being cancelled, so that is what it hears.
            if (createdId is { } abandoned)
            {
                await MarkAbandonedImportFailedAsync(abandoned);
            }
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex)
        {
            // A concurrent first-party/artifact import (independent of the
            // single-reader project-build worker) may have won the unique-
            // dedup_key insert, surfacing here as a Postgres 23505. Re-query: if a
            // good parent release now exists, adopt it rather than losing the
            // cross-release link by returning null. See issue #431.
            _db.ChangeTracker.Clear();
            // A release whose ingest just failed is not adopted: the next build
            // replaces it, and until then the build carries on without a parent.
            var adopted = await _db.OeReleases.AsNoTracking()
                .Where(r => r.DedupKey == resolved.DedupKey && r.DeletedAt == null)
                .Where(r => r.Status != "failed")
                .Select(r => (int?)r.Id)
                .FirstOrDefaultAsync(ct);
            if (adopted is not null)
            {
                _logger.LogInformation(
                    "Adopted concurrently-created parent BC release {Label} (release {ParentId}) for a project build.",
                    resolved.Label, adopted);
                return adopted == createdId
                    ? adopted
                    : await AfterIngestAsync(buildReleaseId, adopted.Value, resolved.Label, ct);
            }

            _logger.LogError(ex,
                "Failed to auto-import the parent BC release {Label}; the project build continues without cross-release resolution.",
                resolved.Label);
            return null;
        }
        finally
        {
            tracked?.Dispose();
        }
    }

    /// <summary>What a release says when the build importing it was stopped part way through.</summary>
    internal const string StoppedImportMessage =
        "The build that started this import was stopped before the import finished.";

    /// <summary>What a release says when a build found it importing with nothing left working on it.</summary>
    internal const string AbandonedImportMessage =
        "This import stopped before it finished. Import the release again to use it.";

    /// <summary>
    /// Fails a release this build started importing and is abandoning. Never
    /// cancelled, since the build's own token already is; a failure to write is
    /// logged, never thrown over the cancellation that brought us here.
    /// </summary>
    private async Task MarkAbandonedImportFailedAsync(int releaseId)
    {
        try
        {
            _db.ChangeTracker.Clear();
            await _importer.MarkFailedAsync(releaseId, StoppedImportMessage, CancellationToken.None);
            _logger.LogInformation("Marked release {ReleaseId} failed: the build importing it was stopped.", releaseId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not mark release {ReleaseId} failed after its build was stopped.", releaseId);
        }
    }

    /// <summary>
    /// Takes the import gate of <see cref="ReleaseIngests"/>. When another import
    /// holds it, the build gives up its place in the build queue while it waits, and
    /// takes the place back at once when it gets the gate, over the limit if need be:
    /// waiting for a place while holding the gate would stall every other import.
    /// </summary>
    private async Task<IDisposable> EnterHeavyImportAsync(int buildReleaseId, CancellationToken ct) =>
        _importer.Ingests.TryEnterHeavy()
        ?? await StepAsideAsync(buildReleaseId, () => _importer.Ingests.EnterHeavyAsync(ct), ct, comeBackAtOnce: true);

    /// <summary>Runs <paramref name="wait"/> without holding this build's place in the queue, when there is a queue.</summary>
    private Task<T> StepAsideAsync<T>(int buildReleaseId, Func<Task<T>> wait, CancellationToken ct, bool comeBackAtOnce = false) =>
        _buildQueue is null ? wait() : _buildQueue.StepAsideAsync(buildReleaseId, wait, ct, comeBackAtOnce);

    /// <summary>
    /// How long a build waits for a release another import is still ingesting. Kept
    /// well under the build worker's 90-minute ceiling, which also has to cover the
    /// build's own compile and ingest.
    /// </summary>
    internal static readonly TimeSpan IngestWaitLimit = TimeSpan.FromMinutes(45);

    internal static readonly TimeSpan IngestPollInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Where a release another import owns stands: its status, whether that import is
    /// still waiting for a worker, and whether anything in this process is working on
    /// it (#1180).
    /// </summary>
    internal sealed record IngestState(string? Status, bool WaitingForWorker, bool ImportRunning = true);

    /// <summary>
    /// Waits while another import is still ingesting <paramref name="releaseId"/>
    /// (another build's inline parent import, or the catalogue sweep), now that builds
    /// run side by side (#1137). This build's own ingest resolves references into it,
    /// and a half-imported parent would drop them for good. While it waits, the build
    /// of <paramref name="buildReleaseId"/> gives its place in the build queue to
    /// another build (#1180).
    /// </summary>
    private Task<int?> AfterIngestAsync(int buildReleaseId, int releaseId, string label, CancellationToken ct) =>
        WaitForIngestAsync(
            releaseId, label,
            async token =>
            {
                // The status is read before the jobs and the in-process imports, so an
                // import that finishes in between reads as ready on the next poll.
                var status = await _db.OeReleases.AsNoTracking()
                    .Where(r => r.Id == releaseId)
                    .Select(r => r.Status)
                    .FirstOrDefaultAsync(token);
                var jobs = await _db.OeImportJobs.AsNoTracking()
                    .Where(j => j.ReleaseId == releaseId && (j.Status == "queued" || j.Status == "running"))
                    .Select(j => j.Status)
                    .ToListAsync(token);
                return new IngestState(
                    status,
                    WaitingForWorker: jobs.Contains("queued"),
                    ImportRunning: jobs.Contains("running") || _importer.Ingests.IsRunning(releaseId));
            },
            async token =>
            {
                // Only while it still reads as importing: an import finishing at this
                // moment keeps its result.
                await _db.OeReleases
                    .Where(r => r.Id == releaseId && r.Status == "ingesting")
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, "failed")
                        .SetProperty(r => r.StatusMessage, AbandonedImportMessage)
                        .SetProperty(r => r.UpdatedAt, _clock.GetUtcNow().UtcDateTime), token);
            },
            wait => StepAsideAsync(buildReleaseId, wait, ct),
            _clock, _logger, ct);

    /// <summary>
    /// Returns the id once the release is ready, null when its import failed, and the
    /// id regardless, as before builds overlapped, when its import has not started
    /// (it waits behind other imports, so waiting here would hold a build worker for
    /// nothing) or after <see cref="IngestWaitLimit"/>.
    ///
    /// <para>
    /// Returns null, after <paramref name="markAbandoned"/>, when two polls in a row
    /// find nothing in this process importing it: a build cancelled part way through
    /// left it behind, and waiting the full limit for it would hold the build for
    /// nothing (#1180). Two polls rather than one, because a release exists a moment
    /// before its import is recorded as running. Only a real wait goes through
    /// <paramref name="stepAside"/>, so a build never gives up its place for a release
    /// that is already settled.
    /// </para>
    /// </summary>
    internal static async Task<int?> WaitForIngestAsync(
        int releaseId, string label, Func<CancellationToken, Task<IngestState>> read,
        Func<CancellationToken, Task> markAbandoned, Func<Func<Task<int?>>, Task<int?>> stepAside,
        TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        var first = await read(ct);
        if (Settled(first, releaseId, out var settled)) return settled;
        return await stepAside(PollAsync);

        async Task<int?> PollAsync()
        {
            logger.LogInformation("Waiting for release {Label} (release {ReleaseId}) to finish importing.", label, releaseId);
            var giveUpAt = clock.GetUtcNow() + IngestWaitLimit;
            var state = first;
            var unattended = false;
            while (true)
            {
                if (state.ImportRunning)
                {
                    unattended = false;
                }
                else if (unattended)
                {
                    logger.LogWarning(
                        "Release {Label} (release {ReleaseId}) is importing but nothing is working on it; marking it failed and carrying on without it.",
                        label, releaseId);
                    await markAbandoned(ct);
                    return null;
                }
                else
                {
                    unattended = true;
                }
                if (clock.GetUtcNow() >= giveUpAt)
                {
                    logger.LogWarning("Release {Label} (release {ReleaseId}) is still importing; the build carries on without waiting for it.",
                        label, releaseId);
                    return releaseId;
                }
                await Task.Delay(IngestPollInterval, clock, ct);
                state = await read(ct);
                if (Settled(state, releaseId, out var done)) return done;
            }
        }
    }

    // Whether a wait is over: a release gone or failed gives null, one that is ready
    // or still waiting for a worker gives its id.
    private static bool Settled(IngestState state, int releaseId, out int? id)
    {
        id = state.Status is null or "failed" ? null : releaseId;
        return state.Status != "ingesting" || state.WaitingForWorker;
    }

    /// <summary>
    /// Ensures a <c>third_party</c> Release exists for each package the symbol
    /// feeds resolved, and returns their ids for the project Release to link.
    /// One Release per (app id, version), found again by its dedup key, so every
    /// build that resolves the same vendor version shares it - the way the
    /// Microsoft parent is shared. It is parented onto this build's Microsoft
    /// Release so the vendor's own references into Base App resolve. A package
    /// whose ingest fails is left out and the build carries on; one whose earlier
    /// ingest failed is not linked until someone retries it from its manage page.
    /// See <c>.design/object-explorer-project-builds.md</c> ("Ingest the resolved
    /// symbols").
    /// </summary>
    private async Task<IReadOnlyList<int>> EnsureVendorReleasesAsync(
        IReadOnlyList<ResolvedSymbolPackage> packages, string symbolsDir, int? parentReleaseId, int buildReleaseId,
        List<PendingLog> logs, CancellationToken ct)
    {
        var ids = new List<int>();
        var lines = new List<string>();
        foreach (var package in packages)
        {
            ct.ThrowIfCancellationRequested();
            var id = await EnsureVendorReleaseAsync(package, symbolsDir, parentReleaseId, buildReleaseId, lines, ct);
            if (id is { } found && !ids.Contains(found)) ids.Add(found);
        }
        if (lines.Count > 0) logs.Add(new PendingLog(null, "Symbols", string.Join("\n", lines)));
        return ids;
    }

    /// <summary>The dedup key a vendor symbols Release is found again by: one per (app id, version) per organisation.</summary>
    internal static string VendorDedupKey(string appId, string version) =>
        $"{OeRelease.SymbolFeedDedupPrefix}{NormalizeAppId(appId)}:{version.Trim()}";

    private async Task<int?> EnsureVendorReleaseAsync(
        ResolvedSymbolPackage package, string symbolsDir, int? parentReleaseId, int buildReleaseId, List<string> lines, CancellationToken ct)
    {
        var dedupKey = VendorDedupKey(package.AppId, package.Version);
        var label = $"{package.Name} {package.Version} (symbols)";
        var existing = await FindVendorReleaseAsync(dedupKey, ct);
        if (existing is not null) return await AdoptAsync(buildReleaseId, existing.Value, label, lines, ct);

        byte[] bytes;
        AppManifest? manifest;
        try
        {
            bytes = await File.ReadAllBytesAsync(Path.Combine(symbolsDir, Path.GetFileName(package.FileName)), ct);
            using var probe = new MemoryStream(bytes, writable: false);
            manifest = AppPackageReader.TryReadManifest(probe);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not read the resolved symbols package {File} for ingest.", package.FileName);
            lines.Add($"Could not add {label} to the Object Explorer: the package could not be read.");
            return null;
        }
        // A stored upload written after the feed could have replaced the file;
        // only ingest what the feed actually resolved.
        if (manifest is null
            || NormalizeAppId(manifest.AppId.ToString()) != NormalizeAppId(package.AppId)
            || !string.Equals(manifest.Version, package.Version, StringComparison.OrdinalIgnoreCase))
        {
            lines.Add($"Did not add {label} to the Object Explorer: the package in the build is not the one the feed supplied.");
            return null;
        }

        int? createdId = null;
        try
        {
            var metadata = new ReleaseImportMetadata(
                Label: label, Kind: "third_party", ParentReleaseId: parentReleaseId, ApplicationVersionId: null,
                Publisher: manifest.Publisher, DedupKey: dedupKey);
            var vendorId = await _importer.BeginReleaseAsync(metadata, ct);
            createdId = vendorId;
            using var stream = new MemoryStream(bytes, writable: false);
            await _importer.ProcessReleaseAsync(
                vendorId, [new AppFileUpload(Path.GetFileName(package.FileName), stream, SourceZipStream: null)],
                storeSymbolReference: false, ct);
            _logger.LogInformation("Ingested vendor symbols {Label} (release {ReleaseId}) for a project build.", label, vendorId);
            lines.Add($"Added {label} to the Object Explorer.");
            return vendorId;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The build was stopped part way through an import it started: fail it
            // rather than leave it importing for later builds to wait on (#1180).
            if (createdId is { } abandoned)
            {
                await MarkAbandonedImportFailedAsync(abandoned);
            }
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex)
        {
            // Same race as the parent (#431): another build may have won the
            // unique dedup-key insert. Adopt its Release if one now exists.
            _db.ChangeTracker.Clear();
            var adopted = await FindVendorReleaseAsync(dedupKey, ct);
            // Its own failed import is not waited on: nobody else is ingesting it.
            if (adopted is not null && adopted.Value.Id != createdId)
            {
                return await AdoptAsync(buildReleaseId, adopted.Value, label, lines, ct);
            }

            _logger.LogWarning(ex, "Failed to ingest vendor symbols {Label}; the build continues without them.", label);
            lines.Add($"Could not add {label} to the Object Explorer: {(ex is PlanValidationException { Errors.Count: > 0 } pve ? string.Join(" ", pve.Errors.Values) : ex.Message)}");
            return null;
        }
    }

    private async Task<(int Id, string Status)?> FindVendorReleaseAsync(string dedupKey, CancellationToken ct)
    {
        var row = await _db.OeReleases.AsNoTracking()
            .Where(r => r.DedupKey == dedupKey && r.DeletedAt == null)
            .Select(r => new { r.Id, r.Status })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Id, row.Status);
    }

    private async Task<int?> AdoptAsync(int buildReleaseId, (int Id, string Status) release, string label, List<string> lines, CancellationToken ct)
    {
        if (release.Status == "ingesting" && await AfterIngestAsync(buildReleaseId, release.Id, label, ct) is null)
        {
            release = (release.Id, "failed");
        }
        if (release.Status != "failed") return release.Id;
        lines.Add($"{label} is in the Object Explorer but its import failed; retry it there to link it to this build.");
        return null;
    }

    // ── Compile ─────────────────────────────────────────────────────────

    /// <summary>
    /// Compiles one extension with <c>alc</c> against <paramref name="symbolsDir"/>,
    /// returning the output <c>.app</c> path (null on failure) and the captured
    /// compiler output for the build log. The output lands in the symbol dir so
    /// apps later in the order can depend on it.
    /// </summary>
    private async Task<(string? OutFile, string Log)> CompileAsync(DiscoveredApp app, string symbolsDir, AlCompilerInfo compiler,
        IReadOnlyList<string> probingPaths, IReadOnlyList<string> notes, CancellationToken ct)
    {
        var outFile = Path.Combine(symbolsDir, SafeAppFileName(app.Manifest));
        // Windows ignores letter case in a layout path and the compiler here does not;
        // match it up in this build's copy so a repository that builds on a developer's
        // machine builds here too, and say so at the top of the compile log.
        var caseNotes = LayoutPathCaseRepair.Repair(app.ProjectDir);
        var args = new List<string>(compiler.LeadingArguments)
        {
            "/project:" + app.ProjectDir,
            "/packagecachepath:" + symbolsDir,
            "/out:" + outFile,
        };
        // A comma separates the folders, so a folder whose path holds one cannot be named.
        var probing = probingPaths.Where(p => !p.Contains(',')).ToList();
        if (probing.Count > 0) args.Add("/assemblyprobingpaths:" + string.Join(",", probing));
        var dropped = probingPaths.Where(p => p.Contains(',')).Select(p => Path.GetRelativePath(app.Repo.Dir, p)).ToList();
        if (dropped.Count > 0)
        {
            notes = [.. notes, $"Left out of the .NET assembly search because its path holds a comma: {string.Join(", ", dropped)}."];
        }
        // A compiler built for an older .NET needs roll-forward to run on this host.
        var env = compiler.NeedsRollForward
            ? new Dictionary<string, string> { ["DOTNET_ROLL_FORWARD"] = "LatestMajor" }
            : null;

        var result = await _processRunner.RunAsync(new ProcessRunRequest(compiler.FileName, args, app.ProjectDir, env, CompileTimeout()), ct);
        // alc writes diagnostics to stdout; keep both streams for the build log.
        var log = string.Join("\n", caseNotes.Concat(notes).Concat(new[] { result.StdOut, result.StdErr }).Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
        if (result.Succeeded && File.Exists(outFile))
        {
            return (outFile, log);
        }
        _logger.LogWarning("alc failed for {App} (exit {Exit}): {Err}", app.Manifest.Name, result.ExitCode,
            Truncate(string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr, 2000));
        return (null, log);
    }

    /// <summary>
    /// The solution's stored symbol packages, identified by their own manifests, for
    /// the missing-dependency report. Only read when a compile has already failed for
    /// want of a package, so a green build never pays for it. A stored file that
    /// cannot be read is skipped - it cannot be the version the build needed either.
    /// </summary>
    private async Task<List<StoredSymbolPackage>> ReadStoredSymbolPackagesAsync(int projectId, CancellationToken ct)
    {
        var rows = await _db.OeProjectSymbols.AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .Select(s => new { s.FileName, s.Content })
            .ToListAsync(ct);
        var packages = new List<StoredSymbolPackage>(rows.Count);
        foreach (var row in rows)
        {
            var manifest = await AppPackageReader.TryReadManifestAsync(row.Content, ct);
            if (manifest is null) continue;
            packages.Add(new StoredSymbolPackage(row.FileName, manifest.AppId, manifest.Publisher, manifest.Name, manifest.Version));
        }
        return packages;
    }

    /// <summary>
    /// What the solution's Business Central environments last reported installed, from
    /// the installed-apps mirror rather than the tenant: the build has no business
    /// holding the customer's credentials, and a mirror a day old still says which
    /// version of a vendor app the customer runs. Empty for a solution with no
    /// connection. See <c>.design/solution-customer-info.md</c>, "Modules".
    /// </summary>
    private async Task<List<InstalledAppFact>> ReadInstalledAppsAsync(int projectId, CancellationToken ct)
    {
        var environments = _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.MissingSince == null)
            .Where(Bc.EnvironmentQueries.NotSoftDeleted);
        var rows = await (
                from e in environments
                join a in _db.OeEnvironmentApps.AsNoTracking() on e.Id equals a.EnvironmentId
                select new { e.Name, e.Type, a.AppId, a.Version })
            .ToListAsync(ct);
        return rows
            .Select(r => new InstalledAppFact(r.Name, Bc.BcEnvironmentTypes.IsProduction(r.Type), r.AppId, r.Version))
            .ToList();
    }

    // ── Release finalisation ────────────────────────────────────────────

    /// <summary>
    /// Stamps the project Release's label and parent, and replaces its dependency
    /// links with the vendor Releases this build resolved, so a rebuild that no
    /// longer needs a vendor stops seeing it. Runs before the caller ingests the
    /// compiled apps, because the ingest's reference pass reads the chain.
    /// </summary>
    private async Task FinalizeReleaseAsync(
        int releaseId, string label, int? parentReleaseId, IReadOnlyList<int> dependencyReleaseIds, CancellationToken ct)
    {
        var release = await _db.OeReleases.FirstOrDefaultAsync(r => r.Id == releaseId, ct);
        if (release is null) return;
        release.Label = label;
        release.ParentReleaseId = parentReleaseId;
        release.UpdatedAt = _clock.GetUtcNow().UtcDateTime;

        var stale = await _db.OeReleaseDependencies.Where(d => d.ReleaseId == releaseId).ToListAsync(ct);
        _db.OeReleaseDependencies.RemoveRange(stale.Where(d => !dependencyReleaseIds.Contains(d.DependencyReleaseId)));
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var dependencyId in dependencyReleaseIds.Where(id => id != releaseId && stale.All(d => d.DependencyReleaseId != id)))
        {
            _db.OeReleaseDependencies.Add(new OeReleaseDependency
            {
                OrganizationId = release.OrganizationId,
                ReleaseId = releaseId,
                DependencyReleaseId = dependencyId,
                CreatedAt = now,
            });
        }
        await _db.SaveChangesAsync(ct);
    }

    // ── Pure helpers (unit-tested) ──────────────────────────────────────

    // The excluded-folder and test-folder rules now live in AppJsonManifestParser,
    // because repository discovery (#629) asks the same questions of a manifest it
    // read over the GitHub API rather than cloned. Kept as forwarders so the build
    // pipeline's own call sites and tests stay put.
    internal static bool IsTestSegment(string segment) => AppJsonManifestParser.IsTestSegment(segment);

    /// <summary>
    /// How every walk of a clone enumerates: never into a symbolic link, so a link
    /// that slipped past <c>core.symlinks=false</c> (see <see cref="GitAuthEnv"/>)
    /// still cannot lead the walk out of the clone (#1109).
    /// </summary>
    private static readonly EnumerationOptions NoLinks = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    private static readonly EnumerationOptions NoLinksRecursive = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
    };

    /// <summary>True for a file that exists and is not a symbolic link.</summary>
    private static bool IsRegularFile(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.LinkTarget is null;
    }

    /// <summary>
    /// Walks <paramref name="root"/> for folders containing an <c>app.json</c>,
    /// pruning excluded (<c>.alpackages</c>, <c>.git</c>, …) and test folders during
    /// descent, and never following a symbolic link. Returns the project directories
    /// (the folders holding app.json).
    /// </summary>
    internal static IReadOnlyList<string> DiscoverAppProjectDirs(string root)
    {
        var results = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            if (IsRegularFile(Path.Combine(dir, "app.json"))) results.Add(dir);
            string[] subs;
            try { subs = Directory.GetDirectories(dir, "*", NoLinks); }
            catch { continue; }
            foreach (var sub in subs)
            {
                var name = Path.GetFileName(sub);
                if (AppJsonManifestParser.IsExcludedSegment(name) || AppJsonManifestParser.IsTestSegment(name)) continue;
                stack.Push(sub);
            }
        }
        return results;
    }

    /// <summary>Parses an <c>app.json</c> body into a manifest, tolerant of trailing commas / comments. Null when unreadable.</summary>
    internal static AppJsonManifest? ParseManifest(string json) => AppJsonManifestParser.Parse(json);

    /// <summary>The Major.Minor <see cref="SelectBuildTarget"/> picks, or null when no extension declares one.</summary>
    internal static string? SelectTargetMajorMinor(IEnumerable<AppJsonManifest> manifests) =>
        SelectBuildTarget(manifests.ToList())?.MajorMinor;

    /// <summary>
    /// The Business Central Major.Minor to compile against: the highest
    /// <c>application</c> (else <c>platform</c>) any extension requires, raised to the
    /// minor of its highest dependency published by Microsoft on that major. Null when
    /// none declare a version.
    ///
    /// <para>A Microsoft app's version is the Business Central version it ships with,
    /// so a dependency on OIOUBL 28.4 needs the 28.4 symbols even when <c>application</c>
    /// says 28.0: the 28.0 artifact carries OIOUBL 28.0, and the feed's 28.4 package is
    /// passed over as built for a newer Business Central. Only the minor is raised,
    /// within the major the manifests ask for: a dependency naming another major is a
    /// manifest to fix, not a reason to compile against a different release. An
    /// extension the build compiles itself never raises it, whoever publishes it.</para>
    /// </summary>
    internal static BuildTarget? SelectBuildTarget(IReadOnlyList<AppJsonManifest> manifests)
    {
        Version? best = null;
        foreach (var m in manifests)
        {
            var raw = !string.IsNullOrWhiteSpace(m.Application) ? m.Application : m.Platform;
            if (Version.TryParse(raw, out var v) && (best is null || v > best)) best = v;
        }
        if (best is null) return null;
        var declared = $"{best.Major}.{best.Minor}";

        var siblings = manifests.Select(m => NormalizeAppId(m.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AppJsonDependency? raiser = null;
        Version? floor = null;
        foreach (var dep in manifests.SelectMany(m => m.Dependencies))
        {
            if (!string.Equals(dep.Publisher.Trim(), MicrosoftPublisher, StringComparison.OrdinalIgnoreCase)
                || siblings.Contains(NormalizeAppId(dep.Id))
                || !Version.TryParse(dep.Version, out var dv)
                || dv.Major != best.Major
                || dv.Minor <= best.Minor
                || (floor is not null && dv <= floor)) continue;
            floor = dv;
            raiser = dep;
        }
        return floor is null
            ? new BuildTarget(declared, declared, null)
            : new BuildTarget($"{floor.Major}.{floor.Minor}", declared, raiser);
    }

    private const string MicrosoftPublisher = "Microsoft";

    /// <summary>
    /// Orders extensions dependencies-first: an app comes after every app in the set
    /// it (transitively) depends on, so a sibling is compiled before its dependents.
    /// Cycle-safe (best-effort) and stable in input order.
    /// </summary>
    internal static IReadOnlyList<DiscoveredApp> TopologicalOrder(IReadOnlyList<DiscoveredApp> apps) =>
        DependencyOrder.Sort(apps, a => a.Manifest.Id, a => a.Manifest.Dependencies.Select(d => d.Id));

    /// <summary>The git <c>http.extraHeader</c> value carrying basic auth for the provider's PAT.</summary>
    internal static string BasicAuthHeaderValue(RepositoryProvider provider, string pat)
    {
        // Azure DevOps: empty username, PAT as password. GitHub: PAT as the
        // password behind the conventional x-access-token username.
        var raw = provider == RepositoryProvider.GitHub ? $"x-access-token:{pat}" : $":{pat}";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
        return $"Authorization: Basic {b64}";
    }

    /// <summary>
    /// Builds the environment for a git invocation that needs the PAT, carrying
    /// the basic-auth header via <c>GIT_CONFIG_COUNT</c>/<c>GIT_CONFIG_KEY_0</c>/
    /// <c>GIT_CONFIG_VALUE_0</c> rather than a <c>-c http.extraHeader=…</c> argv.
    /// The app process is multi-tenant; an argv is visible via the world-readable
    /// <c>/proc/&lt;pid&gt;/cmdline</c>, whereas the environment block isn't.
    /// Always sets <c>GIT_TERMINAL_PROMPT=0</c> so a bad token fails fast. See #430.
    ///
    /// <para>
    /// Also turns <c>core.symlinks</c> off, so a symbolic link committed to a
    /// repository is checked out as a small text file holding its target rather than
    /// as a link. Repository content is untrusted, and a link such as <c>x -&gt; /</c>
    /// would otherwise lead every walk of the clone out onto the server's own disk
    /// (#1109). AL projects have no use for links.
    /// </para>
    /// </summary>
    internal static Dictionary<string, string> GitAuthEnv(RepositoryProvider provider, string pat) => new()
    {
        // Never block on an interactive prompt or a credential helper — the PAT
        // travels in http.extraHeader. A configured helper (manager/cache/store) on
        // the host could otherwise stall the clone indefinitely; disabling it
        // (credential.helper="") plus a low-speed abort turns a hung/unreachable
        // remote into a fast, non-zero failure instead of a forever-hang.
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GCM_INTERACTIVE"] = "never",
        ["GIT_CONFIG_COUNT"] = "7",
        ["GIT_CONFIG_KEY_0"] = "http.extraHeader",
        ["GIT_CONFIG_VALUE_0"] = BasicAuthHeaderValue(provider, pat),
        ["GIT_CONFIG_KEY_1"] = "credential.helper",
        ["GIT_CONFIG_VALUE_1"] = "",
        ["GIT_CONFIG_KEY_2"] = "http.lowSpeedLimit",
        ["GIT_CONFIG_VALUE_2"] = "1000",
        ["GIT_CONFIG_KEY_3"] = "http.lowSpeedTime",
        ["GIT_CONFIG_VALUE_3"] = "60",
        ["GIT_CONFIG_KEY_4"] = "core.symlinks",
        ["GIT_CONFIG_VALUE_4"] = "false",
        // A clone lives for one build, so it never needs tidying, and git's background
        // repack could otherwise still be running while the build reads the clone (#1453).
        ["GIT_CONFIG_KEY_5"] = "maintenance.auto",
        ["GIT_CONFIG_VALUE_5"] = "false",
        ["GIT_CONFIG_KEY_6"] = "gc.auto",
        ["GIT_CONFIG_VALUE_6"] = "0",
        // Where git-lfs is configured on the host, a clone or checkout would download
        // Git LFS files with the header above sent to every host, the LFS storage
        // host included. They are left as pointers here instead; a build downloads
        // them afterwards with the header pinned to the repository's own host
        // (GitLfsPullEnv).
        ["GIT_LFS_SKIP_SMUDGE"] = "1",
    };

    /// <summary>
    /// The environment for <c>git lfs pull</c> in a build's clone: <see cref="GitAuthEnv"/>,
    /// with the credential header scoped to the repository's own scheme and host and
    /// the LFS server pinned to the one git-lfs would derive from the clone URL.
    ///
    /// <para>Both matter because the transfer leaves that host. GitHub's LFS API answers
    /// with download links on a storage host that carry their own authorisation, and an
    /// unscoped header would ride along to it as a second one. And a repository's
    /// <c>.lfsconfig</c> may name any LFS server: the pinned URL wins over it, so the
    /// token never goes to a server the repository chose.</para>
    /// </summary>
    internal static Dictionary<string, string> GitLfsPullEnv(RepositoryProvider provider, string pat, string repoUrl)
    {
        var env = GitAuthEnv(provider, pat);
        var uri = new Uri(repoUrl);
        env["GIT_CONFIG_KEY_0"] = $"http.{uri.Scheme}://{uri.Authority}/.extraHeader";
        AddGitConfig(env, "lfs.url", GitLfsUrl(repoUrl));
        // Without the filter configured, git lfs pull downloads the files, says
        // "Git LFS is not installed for this repository", leaves the pointers in
        // place and exits 0. The image does not run git lfs install, so it is set here.
        AddGitConfig(env, "filter.lfs.process", "git-lfs filter-process");
        AddGitConfig(env, "filter.lfs.smudge", "git-lfs smudge -- %f");
        AddGitConfig(env, "filter.lfs.clean", "git-lfs clean -- %f");
        AddGitConfig(env, "filter.lfs.required", "true");
        return env;
    }

    /// <summary>Appends one setting to an environment built by <see cref="GitAuthEnv"/>.</summary>
    private static void AddGitConfig(Dictionary<string, string> env, string key, string value)
    {
        var count = int.Parse(env["GIT_CONFIG_COUNT"], System.Globalization.CultureInfo.InvariantCulture);
        env[$"GIT_CONFIG_KEY_{count}"] = key;
        env[$"GIT_CONFIG_VALUE_{count}"] = value;
        env["GIT_CONFIG_COUNT"] = (count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The LFS server git-lfs derives from a clone URL when nothing overrides it:
    /// <c>&lt;url&gt;.git/info/lfs</c>, without any user name or password in the URL, since
    /// git-lfs prints this URL unredacted in its errors and the header carries the credential.
    /// </summary>
    internal static string GitLfsUrl(string repoUrl)
    {
        var uri = new Uri(repoUrl);
        var url = (uri.UserInfo.Length > 0
            ? new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.AbsoluteUri
            : repoUrl).TrimEnd('/');
        if (!url.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) url += ".git";
        return url + "/info/lfs";
    }

    /// <summary>
    /// Parses the build's stored selection (a JSON array of app-id strings) into a
    /// normalised set. Returns <c>null</c> for a null/blank/invalid value — meaning
    /// "build everything", the default and the back-compat behaviour for resumed or
    /// migration-synthesised builds.
    /// </summary>
    internal static IReadOnlySet<string>? ParseSelectedAppIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var ids = JsonSerializer.Deserialize<List<string>>(json);
            if (ids is null) return null;
            return ids.Select(NormalizeAppId).Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps only the discovered apps whose manifest id is in <paramref name="selectedIds"/>
    /// (compared on the normalised id). The pure core of the per-build extension
    /// selection, separated so it's unit-testable without a clone.
    /// </summary>
    internal static List<DiscoveredApp> FilterBySelection(IReadOnlyList<DiscoveredApp> discovered, IReadOnlySet<string> selectedIds) =>
        discovered.Where(d => selectedIds.Contains(NormalizeAppId(d.Manifest.Id))).ToList();

    /// <summary>
    /// Canonicalises an app-id GUID for comparison — trims, strips surrounding
    /// braces, and lower-cases — so a selection captured at discovery still matches
    /// the manifest read at build time regardless of brace/case formatting.
    /// </summary>
    internal static string NormalizeAppId(string? id) =>
        string.IsNullOrWhiteSpace(id) ? string.Empty : id.Trim().Trim('{', '}').ToLowerInvariant();

    /// <summary>
    /// The base symbols are always the project's own country — the base app is
    /// broadly the same across localisations, but some ship extra regulatory
    /// features, so which one to compile against is a per-project decision, not
    /// an org-wide fallback (the old chain fell back to the org's auto-import
    /// country, which is now a multi-country list and no longer names a single
    /// base). New/edited projects require the field; a legacy project that
    /// predates that rule gets a friendly failure telling the user where to set it.
    /// </summary>
    internal static string ResolveCountry(string? projectCountry)
    {
        if (string.IsNullOrWhiteSpace(projectCountry))
        {
            throw new InvalidOperationException(
                "This solution doesn't have a country code yet. Set one under the solution's " +
                "settings (e.g. 'dk', or 'w1' for the worldwide base) so the right Microsoft " +
                "symbols can be resolved, then rebuild.");
        }
        return projectCountry.Trim().ToLowerInvariant();
    }

    private static AppJsonManifest? TryReadManifest(string projectDir)
    {
        try { return ParseManifest(File.ReadAllText(Path.Combine(projectDir, "app.json"))); }
        catch { return null; }
    }

    private static string SafeAppFileName(AppJsonManifest m)
    {
        var stem = $"{m.Publisher}_{m.Name}_{m.Version}";
        foreach (var c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
        if (string.IsNullOrWhiteSpace(stem.Replace("_", ""))) stem = m.Id.Length > 0 ? m.Id : Guid.NewGuid().ToString("N");
        return stem + ".app";
    }

    /// <summary>
    /// Strips any accidental occurrence of the PAT from a tool's output before
    /// it's stored/logged. Redacts the raw PAT and the base64 basic-auth forms
    /// it's actually carried as in git config (GitHub <c>x-access-token:pat</c>,
    /// Azure <c>:pat</c>), in case a verbose git error echoes the header value.
    /// Defense-in-depth: the PAT lives in git config, not the URL, so it
    /// shouldn't reach these streams in the first place (#434). The compiler and
    /// commit-capture invocations never receive the PAT, so their output can't
    /// carry it — only git transport (clone / ls-remote) is routed through here.
    /// </summary>
    private static string Sanitize(string text, IReadOnlyList<CloneCredential> credentials)
    {
        foreach (var credential in credentials) text = Sanitize(text, credential.Secret);
        return text;
    }

    internal static string Sanitize(string text, string secret)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(secret)) return text;
        text = text.Replace(secret, "***");
        foreach (var form in new[] { $"x-access-token:{secret}", $":{secret}" })
        {
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(form));
            text = text.Replace(b64, "***");
        }
        return text;
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max);

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort */ }
    }

    private void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex)
        {
            // Best-effort, but observable: a failed cleanup leaves cloned
            // project source + downloaded symbols on the shared temp volume,
            // which should be visible rather than silently accumulating. #435
            _logger.LogWarning(ex,
                "Failed to clean up the project build directory {BuildRoot}; cloned source and downloaded symbols may remain on the temp volume.",
                path);
        }
    }

    /// <summary>A stored operator upload, read before the feeds run so its app id is never fetched over it.</summary>
    private sealed record SupplementalSymbol(string FileName, byte[] Content);

    /// <summary>
    /// The Business Central Major.Minor of the stored uploads when they carry Microsoft's
    /// System app and its Base Application (or the Application app that names it), enough
    /// to build without an artifact; null otherwise. The version is the Base Application's
    /// (else Application's). A stored file that is not a readable package does not count.
    /// </summary>
    private static string? StoredBaseSymbols(IReadOnlyList<SupplementalSymbol> stored)
    {
        var versions = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in stored)
        {
            using var stream = new MemoryStream(symbol.Content, writable: false);
            if (AppPackageReader.TryReadManifest(stream) is { } manifest
                && string.Equals(manifest.Publisher, MicrosoftPublisher, StringComparison.OrdinalIgnoreCase)
                && Version.TryParse(manifest.Version, out var v)
                && (!versions.TryGetValue(manifest.Name, out var seen) || v > seen))
            {
                versions[manifest.Name] = v;
            }
        }
        if (!versions.ContainsKey("System")) return null;
        var baseApp = versions.GetValueOrDefault("Base Application") ?? versions.GetValueOrDefault("Application");
        return baseApp is null ? null : $"{baseApp.Major}.{baseApp.Minor}";
    }

    /// <summary>True when <paramref name="majorMinor"/> is on the same major as <paramref name="declared"/> and not below it.</summary>
    private static bool IsSameMajorAtLeast(string majorMinor, string declared) =>
        Version.TryParse(majorMinor, out var have) && Version.TryParse(declared, out var want)
        && have.Major == want.Major && have >= want;

    /// <summary>A captured log section accumulated during a build, before it's persisted as a <see cref="OeProjectBuildLog"/>.</summary>
    internal sealed record PendingLog(int? RepoId, string Section, string Content);

    /// <summary>One app's folder as <see cref="SharedExtensionSource.Capture"/> zipped it, and where it came from.</summary>
    private sealed record PendingSource(string Folder, string RepositoryUrl, string CommitSha, byte[] Zip);

    /// <summary>A compiled deliverable held in memory, before it's persisted as a <see cref="OeProjectBuildArtifact"/>.</summary>
    private sealed record PendingArtifact(string FileName, string? AppId, string AppName, string AppVersion, string? Runtime, byte[] Content, int? CarriedFromBuildId = null);

    /// <summary>One parsed compiler diagnostic with its path already made repository-relative, before it becomes a row.</summary>
    private sealed record PendingDiagnostic(int? RepoId, string RelativePath, AlcDiagnostic Diagnostic);
}

/// <summary>
/// What makes a build something other than "clone every repository's default
/// branch as the person who pressed the button".
///
/// <para>Only the pull-request gate (#627) passes anything but
/// <see cref="Manual"/>: it names the repository under review, the commit to
/// check out, and the installation token to clone with, because a webhook build
/// has no user whose token could be used. Keeping it one record rather than
/// three more parameters means a future caller that needs one of them does not
/// widen the signature for everyone.</para>
/// </summary>
/// <param name="RepositoryId">The project repository the head commit belongs to; every other repository keeps its default branch.</param>
/// <param name="HeadSha">The commit to check that repository out at.</param>
/// <param name="InstallationToken">The GitHub installation token to clone with, in place of a per-user token.</param>
/// <param name="Target">Which Business Central version to compile against; <see cref="BcBuildTarget.Current"/> is the version the manifests ask for.</param>
/// <param name="PinnedCommits">
/// Repository id to the commit to check it out at, for a rerun of a build that has
/// already cloned once. <paramref name="HeadSha"/> wins for its own repository.
/// </param>
public sealed record ProjectBuildOptions(
    int? RepositoryId = null,
    string? HeadSha = null,
    string? InstallationToken = null,
    BcBuildTarget Target = BcBuildTarget.Current,
    IReadOnlyDictionary<int, string>? PinnedCommits = null)
{
    /// <summary>The ordinary build: default branches, the acting user's own repository tokens.</summary>
    public static readonly ProjectBuildOptions Manual = new();
}

/// <summary>A discovered extension: the folder holding its app.json, the parsed manifest, and the repo it came from.</summary>
public sealed record DiscoveredApp(string ProjectDir, AppJsonManifest Manifest, ClonedRepo Repo);

/// <summary>
/// The Business Central Major.Minor a build compiles against, the one the manifests
/// declare, and the Microsoft dependency that raised the first above the second (null
/// when nothing did). See <see cref="ProjectBuildService.SelectBuildTarget"/>.
/// </summary>
public sealed record BuildTarget(string MajorMinor, string DeclaredMajorMinor, AppJsonDependency? RaisedBy);

/// <summary>
/// One extension surfaced by the live discovery clone for the "New build" picker:
/// its app-id (the stable selector persisted on the build), display fields, and the
/// repository it came from. Carries no file paths or bytes — it's a UI choice list.
/// </summary>
public sealed record DiscoveredExtension(
    string AppId,
    string Name,
    string Publisher,
    string Version,
    string RepoUrl,
    string RepoDisplayName);

/// <summary>
/// A successfully cloned repository plus the commit it's pinned at — provenance
/// carried onto each built app and persisted as a <see cref="OeProjectBuildRepoCommit"/>.
/// <see cref="RepositoryId"/> / <see cref="DisplayName"/> identify the source
/// <see cref="OeProjectRepository"/> so the per-repo changelog and build record link back.
/// </summary>
public sealed record ClonedRepo(string Dir, string Url, string? CommitSha, DateTime? CommitDate, int? RepositoryId = null, string DisplayName = "", string? Branch = null);

/// <summary>One extension's outcome from a build, before it's persisted as a <see cref="OeProjectBuildResult"/> row. Carries the source provenance (repo + commit) when known.</summary>
public sealed record BuildAppResult(
    string AppName,
    string AppId,
    string Status,
    string? Message,
    string? RepoUrl = null,
    string? CommitSha = null,
    DateTime? CommitDate = null);

/// <summary>
/// The product of a project build: the compiled uploads ready for the shared
/// ingest seam, the per-app report, the resolved parent release (when known), the
/// finalised Release label, and the resolved BC Major.Minor the build compiled
/// against (stamped onto the <see cref="OeProjectBuild"/>).
/// </summary>
public sealed record ProjectBuildOutcome(
    IReadOnlyList<AppFileUpload> Uploads,
    IReadOnlyList<BuildAppResult> Results,
    int? ParentReleaseId,
    string? FinalLabel,
    string? BcVersion = null,
    bool IsPreview = false);

/// <summary>One parsed changelog commit (short hash, author, committer date, subject).</summary>
public sealed record ChangelogEntry(string ShortHash, string Author, DateTime? CommittedAt, string Subject, string? AuthorEmail = null);

/// <summary>What <see cref="ProjectBuildService.GetPullRequestBuildStandingAsync"/> found.</summary>
/// <param name="Closed">Something else already finished the build and answered its check run.</param>
/// <param name="Replaced">A newer build of the same pull request and commit exists, which owns the pull request's check now.</param>
/// <param name="FailureMessage">What the build says, when it failed.</param>
public sealed record PullRequestBuildStanding(bool Closed, bool Replaced, long? CheckRunId, string? FailureMessage);
