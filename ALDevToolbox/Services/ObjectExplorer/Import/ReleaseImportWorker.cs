using System.IO.Compression;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using ALDevToolbox.Services.Workers;
using Microsoft.Extensions.DependencyInjection;
using ALDevToolbox.Services.ObjectExplorer.Projects;

namespace ALDevToolbox.Services.ObjectExplorer.Import;

/// <summary>
/// Drains <see cref="ReleaseImportQueue"/> and runs each DVD-scale import
/// (folder-ZIP upload, URL download) off the request thread, so the admin is
/// returned to the releases list immediately and watches the row flip from
/// <c>ingesting</c> to <c>ready</c> / <c>failed</c>. Project and pull request
/// builds run the same job code on <see cref="ProjectBuildWorker"/>s instead (#1137).
///
/// <para>
/// One job at a time (the channel is single-reader): a full DVD import is
/// memory-heavy, and serialising keeps two of them from running at once. Each
/// job runs in its own DI scope under the submitting user's
/// <see cref="AmbientOrganizationScope"/> identity so EF query filters and the
/// importer's org guard behave exactly as they would in the original request.
/// </para>
/// </summary>
public class ReleaseImportWorker : QueueDrainWorker<ReleaseImportJob>
{
    private readonly IServiceProvider _services;
    private readonly ILogger<ReleaseImportWorker> _logger;
    private readonly ReleaseImportQueue? _queue;

    public ReleaseImportWorker(
        ReleaseImportQueue queue,
        IServiceProvider services,
        ILogger<ReleaseImportWorker> logger,
        WorkerHeartbeatRegistry heartbeats,
        // Optional so the tests that build it by hand keep compiling; production DI
        // always supplies the singleton, so the base holds jobs back during a restore.
        Operations.MaintenanceModeState? maintenance = null)
        : this(queue.Reader, services, logger, heartbeats, nameof(ReleaseImportWorker), maintenance)
    {
        _queue = queue;
    }

    /// <summary>For a worker that runs the same jobs from another queue.</summary>
    protected ReleaseImportWorker(
        System.Threading.Channels.ChannelReader<ReleaseImportJob> reader,
        IServiceProvider services,
        ILogger<ReleaseImportWorker> logger,
        WorkerHeartbeatRegistry heartbeats,
        string name,
        Operations.MaintenanceModeState? maintenance)
        // The active-duration ceiling is the longest legitimate single import — a fresh
        // BC base-app ingest can run 30+ minutes; 90 leaves margin while still catching
        // the hung-on-I/O case that prompted this in the first place.
        : base(reader, logger, heartbeats, name, TimeSpan.FromMinutes(90), maintenance)
    {
        _services = services;
        _logger = logger;
        _maintenance = maintenance;
    }

    private readonly Operations.MaintenanceModeState? _maintenance;

    protected override string Describe(ReleaseImportJob job) => $"ReleaseId={job.ReleaseId}";

    /// <summary>Frees the slot a paced bulk job held on the queue, so the feed can write the next one.</summary>
    protected override void OnJobStarting(ReleaseImportJob job) => _queue?.MarkPickedUp(job);

    /// <summary>A job held across a restore and then dropped never runs, so its staged upload is deleted here.</summary>
    protected override void OnJobDropped(ReleaseImportJob job) => ReleaseImportQueue.DeleteStagedUpload(job);

    /// <summary>
    /// Publishes the finished build as a GitHub Release when its pipeline names a
    /// repository to publish to. Runs inside the job's own DI scope and organisation
    /// identity, and swallows everything: the <c>.app</c> files are already built and
    /// downloadable, so nothing GitHub says is allowed to turn a successful build into
    /// a failed one. The reason lands on the build row and in its log instead. See
    /// <c>.design/github-integration-phase2.md</c> (#632).
    /// </summary>
    private async Task PublishReleaseAsync(IServiceProvider services, int releaseId, CancellationToken ct)
    {
        try
        {
            var db = services.GetRequiredService<AppDbContext>();
            var buildId = await db.OeProjectBuilds.AsNoTracking()
                .Where(b => b.ReleaseId == releaseId)
                .Select(b => (int?)b.Id)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (buildId is not { } id) return;

            var releases = services.GetRequiredService<ALDevToolbox.Services.GitHub.GitHubReleaseService>();
            await releases.PublishBuildAsync(id, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Shutdown, not a publish failure.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Publishing release {ReleaseId}'s build to GitHub failed.", releaseId);
        }
    }

    /// <summary>
    /// Emails the people behind a pipeline when this build changed whether it
    /// works (#1035). The notifier never throws, so the build's outcome stands.
    /// </summary>
    private static Task NotifyBuildFinishedAsync(IServiceProvider services, int releaseId, CancellationToken ct) =>
        services.GetRequiredService<Notifications.BuildNotifier>().BuildFinishedAsync(releaseId, ct);

    /// <summary>
    /// Prepares a release of the finished build through every release pipeline that has
    /// "Prepare a release when a new build succeeds" on (#934). Nothing is sent: the
    /// release waits for a person to approve it. A pipeline set to deploy to a sandbox
    /// without approval (#1096) deploys it instead, as the person who turned that on;
    /// when it can't, the build is prepared for approval with the reason in its log.
    /// Swallows everything for the same reason <see cref="PublishReleaseAsync"/> does -
    /// the build has already succeeded, and nothing about deploying it may turn it into a
    /// failed one.
    /// </summary>
    private async Task PrepareReleasesAsync(IServiceProvider services, int releaseId, CancellationToken ct)
    {
        try
        {
            var db = services.GetRequiredService<AppDbContext>();
            var buildId = await db.OeProjectBuilds.AsNoTracking()
                .Where(b => b.ReleaseId == releaseId)
                .Select(b => (int?)b.Id)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (buildId is not { } id) return;

            var deliveries = services.GetRequiredService<Delivery.DeliveryService>();
            var deployed = new HashSet<int>();
            var notDeployed = new Dictionary<int, string>();
            foreach (var due in await deliveries.ListDeploymentsWithoutApprovalAsync(id, ct).ConfigureAwait(false))
            {
                var identity = AmbientOrganizationScope.Current
                    ?? throw new InvalidOperationException("No organization in scope when deploying a finished build.");
                var reason = await DeployWithoutApprovalAsync(identity, due, id, ct).ConfigureAwait(false);
                if (reason is null) deployed.Add(due.ReleasePipelineId);
                else notDeployed[due.ReleasePipelineId] = reason;
            }

            var prepared = await deliveries.ProposeReleasesForBuildAsync(id, deployed, notDeployed, ct).ConfigureAwait(false);
            // Someone has to approve them before anything is sent (#1036).
            await services.GetRequiredService<Notifications.DeploymentNotifier>()
                .ProposedAsync(prepared, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Shutdown, not a failure.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Preparing releases of release {ReleaseId}'s build failed.", releaseId);
        }
    }

    /// <summary>
    /// Deploys the build through one pipeline set to deploy without approval, in a scope
    /// of its own under the identity of the person who turned that on, the way a build on
    /// push runs as its person. Returns null when it deployed (or this build already had
    /// a deployment there), else why not, for the prepared deployment that takes its place.
    /// </summary>
    internal async Task<string?> DeployWithoutApprovalAsync(
        AmbientOrganizationScope.OrganizationIdentity identity, Delivery.DeploymentWithoutApproval due, int buildId, CancellationToken ct)
    {
        if (due.UserId is not { } userId)
        {
            return NoLongerHasAccount;
        }
        using var ambient = AmbientOrganizationScope.Enter(
            AmbientOrganizationScope.OrganizationIdentity.ForOrganization(identity.OrganizationId, identity.IsSystemOrganization, userId));
        await using var scope = _services.CreateAsyncScope();
        var deliveries = scope.ServiceProvider.GetRequiredService<Delivery.DeliveryService>();
        try
        {
            await deliveries.DeployWithoutApprovalAsync(due.ReleasePipelineId, buildId, ct).ConfigureAwait(false);
            return null;
        }
        catch (ProjectAccessDeniedException)
        {
            _logger.LogInformation(
                "Did not deploy build {BuildId} through deployment pipeline {ReleasePipelineId} without approval: user {UserId} can no longer deploy it.",
                buildId, due.ReleasePipelineId, userId);
            return NoAccess;
        }
        catch (PlanValidationException ex)
        {
            var reason = ex.Errors.Values.FirstOrDefault() ?? "the deployment could not start.";
            _logger.LogInformation(
                "Did not deploy build {BuildId} through deployment pipeline {ReleasePipelineId} without approval: {Reason}",
                buildId, due.ReleasePipelineId, reason);
            return reason;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // One pipeline's trouble is not the others': this build is prepared for
            // approval here, and every other pipeline still gets its deployment.
            _logger.LogError(ex, "Deploying build {BuildId} through deployment pipeline {ReleasePipelineId} without approval failed.",
                buildId, due.ReleasePipelineId);
            return "Something went wrong starting it.";
        }
    }

    internal const string NoLongerHasAccount =
        "The person it runs as no longer has an active account. Save the deployment pipeline to run it as you.";

    internal const string NoAccess =
        "The person it runs as can no longer deploy to this solution. Save the deployment pipeline to run it as you.";

    /// <summary>
    /// Runs one pull-request build end to end and completes its check run.
    ///
    /// <para>The build's own failures are captured on the build row exactly as a
    /// manual build's are - <see cref="GitHubCheckRunService.CompleteAsync"/> then
    /// reads that row and says <c>failure</c> or <c>cancelled</c> accordingly - so
    /// this method swallows them rather than letting them reach the base class's
    /// last-resort net, which would leave the check run stuck <c>in_progress</c>
    /// forever.</para>
    /// </summary>
    private async Task RunPullRequestBuildAsync(
        AsyncServiceScope scope,
        ReleaseImportService importer,
        ReleaseImportJob job,
        ReleaseImportSource.PullRequestBuild source,
        List<Stream> openedStreams,
        CancellationToken ct)
    {
        var buildService = scope.ServiceProvider.GetRequiredService<ProjectBuildService>();
        var checks = scope.ServiceProvider.GetRequiredService<GitHub.GitHubCheckRunService>();
        var github = scope.ServiceProvider.GetRequiredService<GitHub.GitHubAppClient>();
        var webhookQueue = scope.ServiceProvider.GetRequiredService<GitHub.GitHubWebhookQueue>();

        var key = new GitHub.GitHubPullRequestJob(
            source.InstallationId, source.RepositoryFullName, string.Empty,
            source.PullRequestNumber, source.HeadSha, string.Empty, string.Empty, string.Empty).Key;

        // Linked, not replacing: shutdown still cancels the build, and so now does
        // a newer head for the same pull request.
        using var superseded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        webhookQueue.BeginBuild(key, superseded, job.ReleaseId);
        var buildCt = superseded.Token;
        try
        {
            // A newer head can be announced between the job being queued and this
            // registration being made, and its cancellation would then have found
            // nothing to cancel. So the question is asked once more now that the
            // token is registered: from here on Announce reaches us.
            if (!webhookQueue.IsLatest(key, source.HeadSha))
            {
                const string Message = "Superseded by a newer commit on the same pull request.";
                _logger.LogInformation(
                    "Pull-request build for release {ReleaseId} was superseded before it started.", job.ReleaseId);
                await importer.MarkFailedAsync(job.ReleaseId, Message, CancellationToken.None).ConfigureAwait(false);
                await buildService.MarkBuildFailedAsync(job.ReleaseId, Message, CancellationToken.None).ConfigureAwait(false);
                // Nothing is said on GitHub: the newer job owns its own check run,
                // and this stale head's run is completed by whichever build the
                // reviewer is actually waiting on.
                return;
            }

            // Asked for again while it waited (a Re-run on GitHub, or "Build again"), or
            // closed as stuck: the newer build or the sweep owns the check run now.
            if (await StepAsideAsync(job, source, buildService, importer, checks, whenStopped: false).ConfigureAwait(false))
            {
                return;
            }

            // False once the build turns out to have been closed elsewhere while it ran
            // (the stuck-build sweep): that answer, and the check run it gave, stand.
            var finished = true;
            try
            {
                // Inside the try: a stop that lands while the token is fetched is
                // settled by the same handlers as one that lands mid-build.
                string? installationToken = null;
                try
                {
                    installationToken = await github.GetInstallationTokenAsync(source.InstallationId, buildCt).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is GitHub.GitHubApiException or GitHub.GitHubAppNotConfiguredException or HttpRequestException)
                {
                    // Without a token nothing can be cloned, and saying so on the build
                    // is more useful than a clone failure per repository.
                    const string Message = "The workbench could not get permission from GitHub to read the repository.";
                    _logger.LogWarning(ex, "Pull-request build for release {ReleaseId}: no installation token.", job.ReleaseId);
                    await importer.MarkFailedAsync(job.ReleaseId, Message, ct).ConfigureAwait(false);
                    await buildService.MarkBuildFailedAsync(job.ReleaseId, Message, ct).ConfigureAwait(false);
                    // Still complete the run: a check left in_progress forever is worse
                    // than one that says the build could not be started. It will most
                    // likely fail too - the same credential writes both - but the
                    // attempt costs nothing and its refusal is logged, not thrown.
                    await checks.CompleteAsync(
                        source.InstallationId, source.RepositoryFullName, job.ReleaseId, source.ForkAuthor, ct)
                        .ConfigureAwait(false);
                    return;
                }

                var options = new ProjectBuildOptions(
                    RepositoryId: source.RepositoryId,
                    HeadSha: source.HeadSha,
                    InstallationToken: installationToken);
                var outcome = await buildService.BuildAsync(source.ProjectId, job.ReleaseId, options, buildCt).ConfigureAwait(false);
                foreach (var upload in outcome.Uploads) openedStreams.Add(upload.AppStream);
                await buildService.PersistResultsAsync(job.ReleaseId, outcome.Results, ct).ConfigureAwait(false);

                if (outcome.Uploads.Count == 0)
                {
                    const string Message = "No extensions compiled successfully. See the build report on the release.";
                    await importer.MarkFailedAsync(job.ReleaseId, Message, ct).ConfigureAwait(false);
                    finished = await buildService.MarkBuildFailedAsync(job.ReleaseId, Message, ct).ConfigureAwait(false);
                }
                else
                {
                    // A pull-request build is compile-only, like a preview check (#1140):
                    // the check run is written from its results and diagnostics, and the
                    // commit it would index is indexed by the pipeline build once it
                    // merges. So the Object Explorer index is skipped (#1972), and with it
                    // the licence check, which reads indexed objects and is not shown on
                    // GitHub; the pipeline build after the merge runs it.
                    await importer.MarkReadyWithoutIngestAsync(job.ReleaseId, ct).ConfigureAwait(false);
                    finished = await buildService.MarkBuildReadyAsync(job.ReleaseId, outcome.BcVersion, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (superseded.IsCancellationRequested && !ct.IsCancellationRequested
                                                       && webhookQueue.IsLatest(key, source.HeadSha))
            {
                // Stopped with its commit still the newest: somebody asked for the pull
                // request to be built again, or the build ran far past its time.
                await StepAsideAsync(job, source, buildService, importer, checks, whenStopped: true).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (superseded.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // A newer commit landed on the same pull request. The build we were
                // running is about a commit nobody is reviewing now, and the newer
                // job carries its own check run, so this one is recorded as
                // superseded rather than as a failure.
                const string Message = "Superseded by a newer commit on the same pull request.";
                _logger.LogInformation("Pull-request build for release {ReleaseId} was superseded.", job.ReleaseId);
                await importer.MarkFailedAsync(job.ReleaseId, Message, CancellationToken.None).ConfigureAwait(false);
                await buildService.MarkBuildFailedAsync(job.ReleaseId, Message, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // Shutdown, not a failure — see #483.
            }
            catch (ProjectBuildClosedException)
            {
                // Closed between this worker taking it and claiming it: settled below.
                finished = false;
            }
            catch (Exception ex)
            {
                var message = FriendlyMessage(ex);
                _logger.LogError(ex, "Release {ReleaseId} pull-request build failed.", job.ReleaseId);
                await importer.MarkFailedAsync(job.ReleaseId, message, ct).ConfigureAwait(false);
                finished = await buildService.MarkBuildFailedAsync(job.ReleaseId, message, ct).ConfigureAwait(false);
            }

            // Closed while it ran, in a stretch the stop did not reach: no check run,
            // and no merge.
            if (!finished
                && await StepAsideAsync(job, source, buildService, importer, checks, whenStopped: false).ConfigureAwait(false))
            {
                return;
            }

            var conclusion = await checks.CompleteAsync(
                    source.InstallationId, source.RepositoryFullName, job.ReleaseId, source.ForkAuthor, ct)
                .ConfigureAwait(false);

            // A green build of a pull request the workbench opened itself may be merged
            // now, when the organisation said so (#1938). A fork's never is.
            if (conclusion == GitHub.GitHubCheckConclusion.Success && source.ForkAuthor is null)
            {
                try
                {
                    var merges = scope.ServiceProvider.GetRequiredService<GitHub.WorkbenchPullRequestMergeService>();
                    await merges.TryMergeAsync(
                            source.InstallationId, source.RepositoryFullName, source.PullRequestNumber, source.HeadSha, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // The build and its check run are done; a merge that fell over only
                    // leaves the pull request open for a person.
                    _logger.LogError(ex, "Could not merge pull request #{PullRequestNumber} on {Repository} after its build.",
                        source.PullRequestNumber, source.RepositoryFullName);
                }
            }
        }
        finally
        {
            webhookQueue.EndBuild(key, superseded, source.HeadSha, job.ReleaseId);
        }
    }

    /// <summary>What the release of a pull-request build says when the build was closed elsewhere without a message.</summary>
    internal const string ClosedElsewhereMessage = "The build was closed before it finished.";

    /// <summary>What a pull-request build replaced by a newer build of the same commit says, on the build and on its check run.</summary>
    internal const string ReplacedMessage = "Stopped because somebody asked for this commit to be built again.";

    /// <summary>
    /// Ends a pull-request build that should not run on, or answers false when it
    /// should. One that something else already closed (the restart clean-up, or the
    /// sweep that stops builds running far past their time) is left as that left it,
    /// check run included. One a newer build of the same commit replaced is failed as
    /// replaced and its check run closed as cancelled, so it does not spin beside the new
    /// one. <paramref name="whenStopped"/> says the build's run was stopped, in which
    /// case it is ended as replaced even when the newer build has no row yet.
    /// </summary>
    private async Task<bool> StepAsideAsync(
        ReleaseImportJob job,
        ReleaseImportSource.PullRequestBuild source,
        ProjectBuildService buildService,
        ReleaseImportService importer,
        GitHub.GitHubCheckRunService checks,
        bool whenStopped)
    {
        // Not cancellable: whatever stopped the build, its row and check must still be settled.
        var standing = await buildService.GetPullRequestBuildStandingAsync(job.ReleaseId, CancellationToken.None).ConfigureAwait(false);
        if (standing is null) return false;
        if (standing.Closed)
        {
            _logger.LogInformation(
                "Pull-request build for release {ReleaseId} was closed while it waited or ran; not building it.", job.ReleaseId);
            // The build and its check run stay as the closer left them; the release
            // follows the build, or it would read as importing for good.
            await importer.MarkFailedAsync(job.ReleaseId, standing.FailureMessage ?? ClosedElsewhereMessage, CancellationToken.None)
                .ConfigureAwait(false);
            return true;
        }
        if (!standing.Replaced && !whenStopped) return false;

        _logger.LogInformation("Pull-request build for release {ReleaseId} was replaced by a new build of the same commit.", job.ReleaseId);
        await importer.MarkFailedAsync(job.ReleaseId, ReplacedMessage, CancellationToken.None).ConfigureAwait(false);
        await buildService.MarkBuildFailedAsync(job.ReleaseId, ReplacedMessage, CancellationToken.None).ConfigureAwait(false);
        if (standing.CheckRunId is long checkRunId)
        {
            await checks.AbandonAsync(
                source.InstallationId, source.RepositoryFullName, checkRunId, ReplacedMessage, CancellationToken.None,
                title: "Stopped to build again").ConfigureAwait(false);
        }
        return true;
    }

    protected override async Task RunJobAsync(ReleaseImportJob job, CancellationToken ct)
    {
        using var orgScope = AmbientOrganizationScope.Enter(job.Identity);
        await using var scope = _services.CreateAsyncScope();
        var importer = scope.ServiceProvider.GetRequiredService<ReleaseImportService>();
        var persistedJobs = scope.ServiceProvider.GetRequiredService<PersistedImportJobs>();

        // Stamp the durable row as running so the admin "Background workers"
        // page reflects current state and the startup reconciler skips this
        // row's re-enqueue on a restart that lands mid-job (the reconciler
        // resets it to queued before re-enqueuing, idempotent). JobRowId of 0
        // means a legacy in-flight job (no DB row) — skip the update.
        if (job.JobRowId != 0)
        {
            try { await persistedJobs.MarkRunningAsync(job.JobRowId, ct).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to mark job row {JobRowId} as running.", job.JobRowId); }
        }

        var openedStreams = new List<Stream>();
        ZipArchive? archive = null;
        string? tempToDelete = null;
        // BC artifact imports stage two zips (application + platform); the
        // second slots carry the platform archive/temp file for cleanup.
        ZipArchive? archive2 = null;
        string? tempToDelete2 = null;
        var jobSucceeded = false;
        // Set when the job put its own row back to queued (a backfill stopped for a restore).
        var leaveRowAsIs = false;
        // What a finished Add modules job says about itself on its page (#1549).
        string? completedNote = null;
        string? jobFailureMessage = null;
        try
        {
            if (job.Resumed && !await ClearResumedReleaseAsync(scope.ServiceProvider, importer, job, ct).ConfigureAwait(false))
            {
                jobFailureMessage = ResumeClearFailedMessage;
                return;
            }

            // Legacy C/AL TXT has no .app uploads — parse the staged text file
            // directly through CalImportService and finalise via the shared
            // finally block below.
            if (job.Source is ReleaseImportSource.CalTxt calTxt)
            {
                tempToDelete = calTxt.TempPath;
                var calImporter = scope.ServiceProvider.GetRequiredService<CalImportService>();
                try
                {
                    using (await importer.Ingests.EnterHeavyAsync(ct).ConfigureAwait(false))
                    {
                        await calImporter.ProcessReleaseAsync(job.ReleaseId, calTxt.TempPath, calTxt.EncodingName, ct).ConfigureAwait(false);
                    }
                    jobSucceeded = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Graceful shutdown mid-job, not a real failure — don't stamp
                    // the release/job row "failed". Rethrow so the finally leaves
                    // the job row running for the startup reconciler. See #483.
                    throw;
                }
                catch (Exception ex)
                {
                    // ProcessReleaseAsync already flipped the row to failed.
                    jobFailureMessage = FriendlyMessage(ex);
                    _logger.LogError(ex, "Release {ReleaseId} C/AL import failed during processing.", job.ReleaseId);
                }
                return;
            }

            // Maintenance backfill: re-extract system references over
            // already-stored source, no upload (#291). Route to the AL or C/AL
            // path by the source flavour — C/AL stores its slices under CAL/.
            if (job.Source is ReleaseImportSource.Backfill)
            {
                // A restore stops a backfill rather than wait hours for a bulk run to
                // reach a gap (#1578, OEI2-4). Read before the work starts, so only a
                // restore that begins during it cancels it; the epoch is the one this
                // job was queued under, since none moves while a counted job runs.
                var epoch = _queue?.Epoch;
                using var forRestore = _maintenance is null
                    ? null
                    : CancellationTokenSource.CreateLinkedTokenSource(ct, _maintenance.EnteringToken);
                // A restore that turned the flag on between this job counting itself in and
                // reading the token handed it the next, uncancelled token: Enter turns the
                // flag on before it swaps the token, so the flag says so.
                if (_maintenance?.IsActive == true) forRestore?.Cancel();
                var token = forRestore?.Token ?? ct;
                try
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var isCal = await db.OeModuleFiles.AsNoTracking()
                        .Where(f => f.Module!.ReleaseId == job.ReleaseId)
                        .AnyAsync(f => f.Path.StartsWith("CAL/"), token).ConfigureAwait(false);
                    using (await importer.Ingests.EnterHeavyAsync(token).ConfigureAwait(false))
                    {
                        if (isCal)
                        {
                            var calImporter = scope.ServiceProvider.GetRequiredService<CalImportService>();
                            await calImporter.BackfillSystemReferencesAsync(job.ReleaseId, token).ConfigureAwait(false);
                        }
                        else
                        {
                            await importer.BackfillSystemReferencesAsync(job.ReleaseId, token).ConfigureAwait(false);
                        }
                    }
                    jobSucceeded = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw; // Shutdown, not a failure — see #483 (leave for reconciler).
                }
                catch (OperationCanceledException) when (forRestore?.IsCancellationRequested == true)
                {
                    // Stopped for a restore. The backfill deletes before it emits, so
                    // running it again is safe: the row goes back to queued, not failed,
                    // and the job back on the queue under its own epoch. A restore that
                    // replaces the database drops it there; one that stops short runs it.
                    _logger.LogInformation("Stopped the system-reference backfill of release {ReleaseId} for a restore; it will run again.", job.ReleaseId);
                    leaveRowAsIs = true;
                    if (job.JobRowId != 0)
                    {
                        try { await persistedJobs.MarkQueuedAgainAsync(job.JobRowId).ConfigureAwait(false); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Could not put job row {JobRowId} back to queued.", job.JobRowId); }
                    }
                    if (_queue is not null)
                    {
                        // Detached, so it must not carry this job's database allowance
                        // (MaintenanceModeState.AllowDatabase) past the job's end.
                        using (ExecutionContext.SuppressFlow())
                        {
                            _ = ResumedImportJobs.EnqueueAllAsync(_queue, [job], _logger,
                                "a backfill stopped for a restore", ct, paced: true, epoch: epoch);
                        }
                    }
                }
                catch (Exception ex)
                {
                    jobFailureMessage = FriendlyMessage(ex);
                    _logger.LogError(ex, "Release {ReleaseId} system-reference backfill failed.", job.ReleaseId);
                }
                return;
            }

            // Add modules (#216): more .apps for a release that is already imported.
            // Inside the heavy gate, so it never bulk-writes beside a DVD import or a
            // system-reference backfill of the same release (#1549, #1602). The amend
            // hands the release back ready itself, whether it succeeds or not.
            if (job.Source is ReleaseImportSource.AddModules add)
            {
                tempToDelete = add.TempPath;
                try
                {
                    (var addUploads, archive) = ReleaseZipStaging.OpenStagedZip(add.TempPath, isDvd: false, openedStreams);
                    ReleaseImportSummary summary;
                    using (await importer.Ingests.EnterHeavyAsync(ct).ConfigureAwait(false))
                    {
                        summary = await importer.RunAmendAsync(job.ReleaseId, addUploads, ct).ConfigureAwait(false);
                    }
                    completedNote = AddModulesNote(summary);
                    jobSucceeded = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Shutdown: the amend rolled back, or never started, and the staged
                    // upload goes with this process. Closed here, so the next start does
                    // not take a running row with a ready release for a finished one.
                    await importer.RestoreAmendedReleaseAsync(job.ReleaseId).ConfigureAwait(false);
                    if (job.JobRowId != 0)
                    {
                        await persistedJobs.MarkFailedAsync(job.JobRowId, PersistedImportJobs.AddModulesLostMessage, CancellationToken.None).ConfigureAwait(false);
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    // A refusal says what to fix; anything else gets plain words, not
                    // an exception's text.
                    jobFailureMessage = ex switch
                    {
                        PlanValidationException => FriendlyMessage(ex),
                        InvalidDataException => "One of the files is not a valid .app or ZIP file, so nothing was added.",
                        _ => "Something went wrong while adding the modules, so nothing was added. Try again.",
                    };
                    if (ex is PlanValidationException)
                        _logger.LogWarning("Adding modules to release {ReleaseId} was refused: {Reason}", job.ReleaseId, jobFailureMessage);
                    else
                        _logger.LogError(ex, "Adding modules to release {ReleaseId} failed.", job.ReleaseId);
                    // A failure before the amend started (an unreadable ZIP) left the
                    // release importing; this hands it back. Harmless after one that ran.
                    await importer.RestoreAmendedReleaseAsync(job.ReleaseId).ConfigureAwait(false);
                }
                return;
            }

            // Project build: clone → compile → ingest. Unlike the upload paths
            // there's no archive to open — ProjectBuildService produces the
            // uploads in memory and the per-app build report. Partial success
            // (≥1 app compiled) still flips the release to ready; a build that
            // compiled nothing is a failure with the report explaining why.
            // A pull-request build (#627) is the same clone and compile, without the
            // ingest (#1972) and with three differences, all of which come from there
            // being no user behind it: the repository under review is checked out at
            // the head commit GitHub named, every clone authenticates as the app's
            // installation, and the outcome is reported back as a check run. It also
            // honours supersession - a newer
            // push to the same pull request cancels this build through a linked token,
            // because compiling a commit nobody is looking at any more is work spent
            // on the wrong answer.
            if (job.Source is ReleaseImportSource.PullRequestBuild pullRequest)
            {
                await RunPullRequestBuildAsync(scope, importer, job, pullRequest, openedStreams, ct).ConfigureAwait(false);
                jobSucceeded = true;
                return;
            }

            if (job.Source is ReleaseImportSource.ProjectBuild projectBuild)
            {
                var buildService = scope.ServiceProvider.GetRequiredService<ProjectBuildService>();
                try
                {
                    var outcome = await buildService.BuildAsync(projectBuild.ProjectId, job.ReleaseId, ct: ct).ConfigureAwait(false);
                    foreach (var upload in outcome.Uploads) openedStreams.Add(upload.AppStream);
                    await buildService.PersistResultsAsync(job.ReleaseId, outcome.Results, ct).ConfigureAwait(false);

                    if (outcome.Uploads.Count == 0)
                    {
                        jobFailureMessage = "No extensions compiled successfully. See the build report on the release.";
                        await importer.MarkFailedAsync(job.ReleaseId, jobFailureMessage, ct).ConfigureAwait(false);
                        await buildService.MarkBuildFailedAsync(job.ReleaseId, jobFailureMessage, ct).ConfigureAwait(false);
                        await NotifyBuildFinishedAsync(scope.ServiceProvider, job.ReleaseId, ct).ConfigureAwait(false);
                        return;
                    }

                    if (outcome.IsPreview)
                    {
                        // A preview check is compile-only: its results and diagnostics
                        // are the answer, so the Object Explorer index is skipped (#1140).
                        await importer.MarkReadyWithoutIngestAsync(job.ReleaseId, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await importer.ProcessReleaseAsync(job.ReleaseId, outcome.Uploads, job.StoreSymbolReference, ct).ConfigureAwait(false);
                        await buildService.MarkCompiledResultsIngestedAsync(job.ReleaseId, ct).ConfigureAwait(false);
                    }
                    // Flip the first-class build row ready alongside the Release.
                    await buildService.MarkBuildReadyAsync(job.ReleaseId, outcome.BcVersion, ct).ConfigureAwait(false);
                    // An on-premises Solution's build is compared with the customer's licence
                    // once its objects are indexed (#1370). A preview check is skipped inside.
                    await buildService.RecordLicenceCheckAsync(job.ReleaseId, ct).ConfigureAwait(false);
                    await NotifyBuildFinishedAsync(scope.ServiceProvider, job.ReleaseId, ct).ConfigureAwait(false);
                    // The build is final at this point, so publishing it to GitHub can
                    // only ever add to it: a pipeline that names a repository gets a
                    // Release, and every refusal is recorded on the build rather than
                    // failing it (issue #632).
                    await PublishReleaseAsync(scope.ServiceProvider, job.ReleaseId, ct).ConfigureAwait(false);
                    // Release pipelines that ask for it get a release prepared from this
                    // build, waiting for a person to approve it (#934).
                    await PrepareReleasesAsync(scope.ServiceProvider, job.ReleaseId, ct).ConfigureAwait(false);
                    jobSucceeded = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw; // Shutdown, not a failure — see #483 (leave for reconciler).
                }
                catch (Exception ex)
                {
                    jobFailureMessage = FriendlyMessage(ex);
                    // A refusal (the pipeline no longer asks for this build, #1112) is
                    // expected, not a fault worth a stack trace.
                    if (ex is PlanValidationException)
                        _logger.LogWarning("Release {ReleaseId} project build was refused: {Reason}", job.ReleaseId, jobFailureMessage);
                    else
                        _logger.LogError(ex, "Release {ReleaseId} project build failed.", job.ReleaseId);
                    await importer.MarkFailedAsync(job.ReleaseId, jobFailureMessage, ct).ConfigureAwait(false);
                    await buildService.MarkBuildFailedAsync(job.ReleaseId, jobFailureMessage, ct).ConfigureAwait(false);
                    await NotifyBuildFinishedAsync(scope.ServiceProvider, job.ReleaseId, ct).ConfigureAwait(false);
                }
                return;
            }

            List<AppFileUpload> uploads;
            try
            {
                switch (job.Source)
                {
                    case ReleaseImportSource.Url url:
                        var downloader = scope.ServiceProvider.GetRequiredService<DvdDownloadService>();
                        tempToDelete = await downloader.DownloadToTempAsync(url.DownloadUrl, ct).ConfigureAwait(false);
                        (uploads, archive) = ReleaseZipStaging.OpenStagedZip(tempToDelete, isDvd: true, openedStreams);
                        break;
                    case ReleaseImportSource.StagedZip staged:
                        tempToDelete = staged.TempPath;
                        (uploads, archive) = ReleaseZipStaging.OpenStagedZip(staged.TempPath, staged.IsDvd, openedStreams);
                        break;
                    case ReleaseImportSource.BcArtifact artifact:
                        var artifacts = scope.ServiceProvider.GetRequiredService<BcArtifactService>();
                        var download = await artifacts.DownloadArtifactSetAsync(artifact.ApplicationUrl, ct).ConfigureAwait(false);
                        tempToDelete = download.ApplicationZipPath;
                        tempToDelete2 = download.PlatformZipPath;
                        // The application (country) artifact carries the localized
                        // apps (Applications.<country>/ + Extensions/); the platform
                        // artifact contributes ONLY System.app — its W1 apps would
                        // collide (same AppId+Version, different bytes) with the
                        // localized ones. See FolderZipWalker's artifact notes.
                        (uploads, archive) = ReleaseZipStaging.OpenBcArtifactZip(download.ApplicationZipPath, isPlatform: false, openedStreams);
                        if (download.PlatformZipPath is not null)
                        {
                            var (platformUploads, platformArchive) =
                                ReleaseZipStaging.OpenBcArtifactZip(download.PlatformZipPath, isPlatform: true, openedStreams);
                            archive2 = platformArchive;
                            uploads = uploads.Concat(platformUploads).ToList();
                        }
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown import source {job.Source.GetType().Name}.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Shutdown interrupted the download/open — this is the URL /
                // BcArtifact path the reconciler is designed to resume, so don't
                // mark the release failed. Rethrow and let the finally leave the
                // job row running for re-enqueue. See #483.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Release {ReleaseId} import failed while fetching/opening the archive.", job.ReleaseId);
                jobFailureMessage = FriendlyMessage(ex);
                await importer.MarkFailedAsync(job.ReleaseId, jobFailureMessage, ct).ConfigureAwait(false);
                return;
            }

            if (uploads.Count == 0)
            {
                var diagnostic = archive is not null
                    ? " (" + ReleaseZipStaging.DescribeAppLocations(archive) + ")"
                    : string.Empty;
                jobFailureMessage = "No application .app files were found in the archive. For a DVD we keep everything under "
                    + "its Applications (or Extensions) folder plus System.app — check the URL points to a "
                    + "Business Central DVD." + diagnostic;
                await importer.MarkFailedAsync(job.ReleaseId, jobFailureMessage, ct).ConfigureAwait(false);
                return;
            }

            // Workspace uploads: surface any app folder that declares an
            // app.json but shipped no compiled .app (not built yet). Those are
            // absent from the release by design — the importer only ingests
            // build output — but the admin should know which apps were skipped
            // so they can build and amend them in. Log-only for now.
            if (archive is not null
                && job.Source is ReleaseImportSource.StagedZip { IsDvd: false }
                && FolderZipWalker.LooksLikeWorkspace(archive))
            {
                var uncompiled = FolderZipWalker.DescribeUncompiledAppRoots(archive);
                if (uncompiled.Count > 0)
                {
                    _logger.LogWarning(
                        "Release {ReleaseId}: workspace import skipped {Count} app folder(s) with no compiled .app: {Folders}. Build them and amend the release to include them.",
                        job.ReleaseId, uncompiled.Count, string.Join(", ", uncompiled));
                }
            }

            try
            {
                // One whole-release import at a time, shared with the builds' inline
                // parent imports, so they never bulk-insert side by side (#1180).
                using (await importer.Ingests.EnterHeavyAsync(ct).ConfigureAwait(false))
                {
                    await importer.ProcessReleaseAsync(job.ReleaseId, uploads, job.StoreSymbolReference, ct).ConfigureAwait(false);
                }
                jobSucceeded = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // Shutdown, not a failure — see #483 (leave for reconciler).
            }
            catch (Exception ex)
            {
                // ProcessReleaseAsync already flips the row to failed with the
                // message; nothing to add here but a log line + the failure
                // message for the job-row update below.
                jobFailureMessage = FriendlyMessage(ex);
                _logger.LogError(ex, "Release {ReleaseId} import failed during processing.", job.ReleaseId);
            }
        }
        finally
        {
            foreach (var s in openedStreams)
            {
                try { s.Dispose(); } catch { /* swallow */ }
            }
            archive?.Dispose();
            archive2?.Dispose();
            if (tempToDelete is not null && File.Exists(tempToDelete))
            {
                try { File.Delete(tempToDelete); } catch { /* swallow */ }
            }
            if (tempToDelete2 is not null && File.Exists(tempToDelete2))
            {
                try { File.Delete(tempToDelete2); } catch { /* swallow */ }
            }
            if (job.JobRowId != 0 && !leaveRowAsIs && ShouldFinaliseJobRow(jobSucceeded, ct.IsCancellationRequested))
            {
                try
                {
                    // Finalise with CancellationToken.None: on shutdown the
                    // ambient ct is already cancelled, and persisting with it
                    // would throw before the write lands — stranding the job
                    // row in "running" forever. The status write must complete
                    // regardless of why we're unwinding.
                    if (jobSucceeded)
                        await persistedJobs.MarkCompletedAsync(job.JobRowId, CancellationToken.None, completedNote).ConfigureAwait(false);
                    else
                        await persistedJobs.MarkFailedAsync(job.JobRowId, jobFailureMessage ?? "Import failed.", CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to finalise job row {JobRowId}.", job.JobRowId);
                }
            }
        }
    }

    private const string ResumeClearFailedMessage =
        "The import was interrupted by a restart and what it had saved could not be removed. Try again.";

    /// <summary>
    /// Wipes what the interrupted run of a resumed job had already saved, before the
    /// job runs again (#1209). An import saves each module row first, then its files
    /// and objects in chunks, then the release's references in chunks, so a restart
    /// can leave a half-written module behind. Without the wipe, the re-run skips that
    /// module as an identical re-upload (same hash) and stores every reference the
    /// first run had already emitted a second time. Retry and rebuild clear the same
    /// way. Returns false, with the release (and build) failed, when the wipe fails.
    /// </summary>
    private async Task<bool> ClearResumedReleaseAsync(
        IServiceProvider services, ReleaseImportService importer, ReleaseImportJob job, CancellationToken ct)
    {
        try
        {
            await services.GetRequiredService<ReleaseManagementService>()
                .ClearIngestedDataAsync(job.ReleaseId, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Shutdown again; the row stays running and the next start resumes it.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Release {ReleaseId}: clearing the interrupted run's rows before resuming failed.", job.ReleaseId);
            await importer.MarkFailedAsync(job.ReleaseId, ResumeClearFailedMessage, ct).ConfigureAwait(false);
            if (job.Source is ReleaseImportSource.ProjectBuild)
            {
                await services.GetRequiredService<ProjectBuildService>()
                    .MarkBuildFailedAsync(job.ReleaseId, ResumeClearFailedMessage, ct).ConfigureAwait(false);
                await NotifyBuildFinishedAsync(services, job.ReleaseId, ct).ConfigureAwait(false);
            }
            return false;
        }
    }

    /// <summary>
    /// Whether the durable <c>oe_import_jobs</c> row should be finalised
    /// (stamped completed/failed) as <see cref="RunJobAsync"/> unwinds.
    ///
    /// <para>
    /// A job interrupted by graceful shutdown — the stopping token cancelled and
    /// the job hadn't already succeeded — is deliberately left <c>running</c> so
    /// <see cref="PersistedImportJobs.ReconcileOnStartupAsync"/> resumes it
    /// (URL / BcArtifact / project-build) or fails it with a source-specific
    /// message (a lost staged-zip), instead of a bogus "operation canceled"
    /// failure that falls outside the reconciler's queued/running sweep and would
    /// never be re-enqueued. A job that genuinely succeeded still persists its
    /// success even mid-shutdown. See #483.
    /// </para>
    /// </summary>
    internal static bool ShouldFinaliseJobRow(bool jobSucceeded, bool cancellationRequested) =>
        jobSucceeded || !cancellationRequested;

    /// <summary>What the Add modules page says about a finished upload, as the old redirect did.</summary>
    internal static string AddModulesNote(ReleaseImportSummary summary) =>
        $"Added {summary.ModulesImported} {(summary.ModulesImported == 1 ? "module" : "modules")}."
        + summary.ModulesSkipped switch
        {
            0 => string.Empty,
            1 => " 1 was already in the release and was skipped.",
            var n => $" {n} were already in the release and were skipped.",
        }
        + (summary.Unreadable?.Count ?? 0) switch
        {
            0 => string.Empty,
            1 => " 1 app couldn't be read and was left out; the release's manage page names it.",
            var n => $" {n} apps couldn't be read and were left out; the release's manage page names them.",
        };

    private static string FriendlyMessage(Exception ex) =>
        ex is PlanValidationException pve && pve.Errors.Count > 0
            ? pve.Errors.First().Value
            : ex.Message;
}
