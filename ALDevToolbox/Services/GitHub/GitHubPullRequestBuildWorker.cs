using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Workers;
using Microsoft.EntityFrameworkCore;
using ALDevToolbox.Services.Operations;

using ALDevToolbox.Services.Templates;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// Turns a verified <c>pull_request</c> delivery into builds: works out which
/// organisation the installation belongs to, which of its solutions track the
/// repository, opens a check run per solution and queues a build behind each.
///
/// <para><strong>The organisation is found by looking, not by querying across
/// tenants.</strong> An installation id maps to exactly one organisation's
/// settings row, and a single cross-org read would answer it in one query - but
/// that read would be an <c>IgnoreQueryFilters()</c> call site inside code an
/// anonymous inbound request reaches, which is precisely the fence CLAUDE.md
/// asks about first. So this walks <c>organizations</c> (a table with no tenant
/// filter), enters an <see cref="AmbientOrganizationScope"/> per organisation and
/// asks each one, under its own filter, what installation it connected - the same
/// shape <c>EnvironmentRefreshScheduler</c> uses. It stops at the first match, and
/// deployments have tens of organisations rather than thousands.</para>
///
/// <para>The actual clone, compile and ingest is the ordinary project build,
/// entered through <see cref="ProjectBuildImporter.StartPullRequestBuildAsync"/>
/// and run by a <see cref="ObjectExplorer.Import.ProjectBuildWorker"/>. This worker's whole job is the
/// routing. See <c>.design/github-integration-phase2.md</c> (#627).</para>
///
/// <para>The same drain also records <c>push</c> deliveries and merged pull
/// requests (#963) through <see cref="GitHubBranchActivityService"/>, under the
/// same per-organisation resolution. They are what a pipeline's freshness is
/// compared against, and a push also builds the pipelines that build on push
/// (#1079, <see cref="PushBuildService"/>).</para>
/// </summary>
public sealed class GitHubPullRequestBuildWorker : QueueDrainWorker<GitHubWebhookJob>
{
    private readonly GitHubWebhookQueue _queue;
    private readonly IServiceProvider _services;
    private readonly MaintenanceModeState _maintenance;
    private readonly ILogger<GitHubPullRequestBuildWorker> _logger;

    public GitHubPullRequestBuildWorker(
        GitHubWebhookQueue queue,
        IServiceProvider services,
        MaintenanceModeState maintenance,
        ILogger<GitHubPullRequestBuildWorker> logger,
        WorkerHeartbeatRegistry heartbeats)
        // Routing only - the build itself is the release-import worker's active
        // duration, not this one's. Five minutes is generous for "ask a few orgs
        // what they connected, then open a check run".
        : base(queue.Reader, logger, heartbeats, nameof(GitHubPullRequestBuildWorker), TimeSpan.FromMinutes(5), maintenance)
    {
        _queue = queue;
        _services = services;
        _maintenance = maintenance;
        _logger = logger;
    }

    /// <summary>Runs one job as the drain loop would. Test seam.</summary>
    internal Task RunOneAsync(GitHubWebhookJob job, CancellationToken ct) => RunJobAsync(job, ct);

    protected override string Describe(GitHubWebhookJob job) => job switch
    {
        GitHubPullRequestJob pr => $"{pr.RepositoryFullName}#{pr.PullRequestNumber}@{pr.HeadSha}",
        GitHubPushJob push => $"{push.RepositoryFullName}:{push.Branch}@{push.HeadSha}",
        GitHubMergedPullRequestJob merged => $"{merged.RepositoryFullName}#{merged.Number} merged",
        GitHubClosedPullRequestJob closed => $"{closed.RepositoryFullName}#{closed.Number} closed",
        GitHubRerunRequestJob rerun => $"{rerun.RepositoryFullName}@{rerun.HeadSha} re-run",
    };

    /// <summary>
    /// This worker applies its own maintenance policy in <see cref="RunJobAsync"/>
    /// (#1321) without touching the database, so the base does not hold its jobs. A
    /// job it started while the site was open is counted, so a restore waits for it
    /// to finish; one it picks up during maintenance only defers and is not (#1538).
    /// </summary>
    protected override bool HoldsJobsDuringMaintenance => false;

    protected override async Task RunJobAsync(GitHubWebhookJob job, CancellationToken ct)
    {
        // The base gives the database to a job it counted, one it started while the
        // site was open; the restore waits for that job, so it runs now.
        if (_maintenance.DatabaseAllowedHere)
        {
            await RunDeliveryAsync(job, ct).ConfigureAwait(false);
            return;
        }

        // Otherwise the base picked it up during maintenance and left it uncounted. A
        // restore is rewriting the database underneath us: the delivery was accepted
        // (the webhook route stays open through maintenance on purpose, because GitHub
        // disables a hook whose deliveries keep failing), but the build behind it reads
        // and writes tables that are being replaced. So the job waits here, uncounted so
        // the restore need not wait for it, until the site reopens, and is then counted
        // like any other. It used to go back on the queue, where it was lost once the
        // endpoint had filled the queue meanwhile, after GitHub had been told 202
        // (#1599). Counting it before it runs also closes the gap where a refused restore
        // reopened the site between the base's check and this one.
        if (!_maintenance.TryBeginJob(nameof(GitHubPullRequestBuildWorker)))
        {
            _logger.LogInformation(
                "Holding a webhook delivery for {Job}: maintenance mode is active ({Reason}).",
                Describe(job), _maintenance.Reason);
            // Waiting is not working: a restore can take longer than this worker's
            // longest job, and the hold must not read as a stalled worker.
            Heartbeat.EndActive();
            do
            {
                await WaitUntilOpenAsync(ct).ConfigureAwait(false);
            }
            while (!_maintenance.TryBeginJob(nameof(GitHubPullRequestBuildWorker)));
            Heartbeat.BeginActive();
        }
        try
        {
            using (_maintenance.AllowDatabase())
            {
                await RunDeliveryAsync(job, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _maintenance.EndJob(nameof(GitHubPullRequestBuildWorker));
        }
    }

    // An expression over the closed job hierarchy, so a new kind of delivery that is
    // routed nowhere fails the build (#1751).
    private Task RunDeliveryAsync(GitHubWebhookJob job, CancellationToken ct) => job switch
    {
        GitHubPullRequestJob pullRequest => BuildThenCountAsync(pullRequest, ct),
        GitHubPushJob or GitHubMergedPullRequestJob => RecordBranchActivityAsync(job, ct),
        GitHubClosedPullRequestJob closed => FollowClosedPullRequestAsync(closed, ct),
        GitHubRerunRequestJob rerun => RebuildRequestedAsync(rerun, ct),
    };

    /// <summary>
    /// Records a push or a merged pull request for the organisation that connected
    /// the installation (#963), then builds the pipelines that build on push
    /// (#1079). A repository no solution in that
    /// organisation tracks is dropped at Debug - pushes are frequent, and most
    /// repositories in a GitHub organisation are not a solution's.
    /// </summary>
    private async Task RecordBranchActivityAsync(GitHubWebhookJob job, CancellationToken ct)
    {
        var resolved = await ResolveOrganizationAsync(job.InstallationId, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            _logger.LogDebug(
                "Dropped a delivery for {Repository}: no organisation on this deployment has connected installation {InstallationId}.",
                job.RepositoryFullName, job.InstallationId);
            return;
        }

        var identity = resolved.Value.Identity;
        using var orgScope = AmbientOrganizationScope.Enter(identity);
        await using var scope = _services.CreateAsyncScope();
        var activity = scope.ServiceProvider.GetRequiredService<GitHubBranchActivityService>();

        // First, so the build slot is free before anything else is asked of GitHub.
        if (job is GitHubMergedPullRequestJob mergedNow)
        {
            await StopBuildsOfClosedPullRequestAsync(mergedNow, mergedNow.Number, mergedNow.MergedAt, merged: true, scope, ct).ConfigureAwait(false);
        }

        var matched = job switch
        {
            GitHubPushJob push => await activity.RecordPushAsync(push, ct).ConfigureAwait(false),
            GitHubMergedPullRequestJob merged => await activity.RecordMergedPullRequestAsync(merged, ct).ConfigureAwait(false),
            // RunDeliveryAsync sends an open pull request to the build, and a closed one
            // to the follow-up, never here.
            GitHubPullRequestJob or GitHubClosedPullRequestJob or GitHubRerunRequestJob => throw new System.Diagnostics.UnreachableException(
                "Only a push or a merged pull request is recorded as branch activity."),
        };
        if (matched == 0)
        {
            _logger.LogDebug(
                "No solution in organisation {OrganizationId} tracks {Repository}.",
                identity.OrganizationId, job.RepositoryFullName);
        }
        else if (job is GitHubPushJob buildable && PushBuildService.IsBuildable(buildable))
        {
            await StartPushBuildsAsync(buildable, identity, scope, ct).ConfigureAwait(false);
        }

        // Modules copied from the pushed branch take the new commit (#1415). After
        // the builds, which someone may be waiting on; and whether or not a
        // solution tracks the repository, since a module's repository usually is
        // not one. A forced push refreshes too: a module keeps no history to
        // protect. A deleted branch leaves the copy and records why.
        if (job is GitHubPushJob pushed)
        {
            await RefreshModulesAsync(pushed, ct).ConfigureAwait(false);
        }

        // A branch created or deleted changes the Repositories list's branch count (#1944).
        if (job is GitHubPushJob branchPush && (branchPush.Deleted || IsCreated(branchPush)))
        {
            await RecountAsync(branchPush, scope, ct).ConfigureAwait(false);
        }

        // A workbench pull request that merged stops showing as waiting on the
        // Repositories list (#1942). Whether or not a solution's row matched: the
        // list follows the repository, not the solution.
        if (job is GitHubMergedPullRequestJob landed)
        {
            await RefreshRepositoryAfterCloseAsync(landed.RepositoryFullName, landed.Number, landed, scope, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Somebody pressed Re-run on one of the workbench's checks on GitHub. Each pull
    /// request GitHub listed is read again and, when the commit the check was about is
    /// still its head, built at once as if it had just been pushed, stopping any build
    /// of it still running. A Re-run on an older commit builds nothing: the pull
    /// request's newest commit has its own check. See
    /// <see cref="PullRequestRebuildService"/>.
    /// </summary>
    private async Task RebuildRequestedAsync(GitHubRerunRequestJob rerun, CancellationToken ct)
    {
        await using var scope = _services.CreateAsyncScope();

        // GitHub sends a Re-run only to the App whose check it is, but the check
        // events of other apps reach this webhook too, so the owner is checked.
        var app = await scope.ServiceProvider.GetRequiredService<Operations.SystemSettingsService>()
            .ResolveGitHubAppAsync(ct).ConfigureAwait(false);
        if (app is null || app.AppId != rerun.AppId)
        {
            _logger.LogDebug("Ignored a re-run request for {Job}: the check belongs to another GitHub App.", Describe(rerun));
            return;
        }

        var rebuilds = scope.ServiceProvider.GetRequiredService<PullRequestRebuildService>();
        foreach (var number in rerun.PullRequestNumbers)
        {
            PullRequestRebuildService.PullRequestRead read;
            try
            {
                read = await rebuilds.ReadAsync(rerun.InstallationId, rerun.RepositoryFullName, number, rerun.DeliveryId, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException
                                           or System.Text.Json.JsonException)
            {
                _logger.LogWarning(ex, "Could not read {Repository}#{Number} again for a re-run.", rerun.RepositoryFullName, number);
                continue;
            }
            if (read.Job is not { } job)
            {
                _logger.LogInformation("Did not re-run {Repository}#{Number}: {Reason}", rerun.RepositoryFullName, number, read.Refusal);
                continue;
            }
            if (!string.Equals(job.HeadSha, rerun.HeadSha, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "Did not re-run {Repository}#{Number} at {HeadSha}: the pull request has moved on to {CurrentSha}, which has its own check.",
                    rerun.RepositoryFullName, number, rerun.HeadSha, job.HeadSha);
                continue;
            }
            if (!_queue.AnnounceRebuild(job.Key, job.HeadSha, job.UpdatedAt)) continue;

            _logger.LogInformation("Building {Job} again: somebody pressed Re-run on GitHub.", Describe(job));
            await BuildPullRequestAsync(job, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A pull request closed without merging: nothing landed, so nothing is recorded
    /// about the branch, but its builds stop (#1973) and one the workbench opened stops
    /// showing as waiting (#1942).
    /// </summary>
    private async Task FollowClosedPullRequestAsync(GitHubClosedPullRequestJob closed, CancellationToken ct)
    {
        var resolved = await ResolveOrganizationAsync(closed.InstallationId, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            _logger.LogDebug(
                "Dropped a delivery for {Repository}: no organisation on this deployment has connected installation {InstallationId}.",
                closed.RepositoryFullName, closed.InstallationId);
            return;
        }

        using var orgScope = AmbientOrganizationScope.Enter(resolved.Value.Identity);
        await using var scope = _services.CreateAsyncScope();
        await StopBuildsOfClosedPullRequestAsync(closed, closed.Number, closed.ClosedAt, merged: false, scope, ct).ConfigureAwait(false);
        await RefreshRepositoryAfterCloseAsync(closed.RepositoryFullName, closed.Number, closed, scope, ct).ConfigureAwait(false);
    }

    /// <summary>What a build stopped because its pull request was merged says, on the build and on its check run.</summary>
    internal const string MergedMessage = "Stopped because the pull request was merged.";

    /// <summary>What a build stopped because its pull request was closed says, on the build and on its check run.</summary>
    internal const string ClosedMessage = "Stopped because the pull request was closed. Reopen it to build it again.";

    /// <summary>
    /// Stops the builds of a pull request that was merged or closed (#1973): nobody is
    /// waiting for them, and each would hold a build slot ahead of the builds of the
    /// branch it merged into. The waiting and running builds of that pull request on
    /// that repository are failed with the reason, a running one is stopped through the
    /// token a newer commit stops it with, and each check run is completed as
    /// <c>cancelled</c>. Closed first, stopped second, like the stuck-build sweep: the
    /// run finds its build closed and leaves the row and the check as they are here, and
    /// a build still waiting steps aside the moment a worker takes it. A reopened pull
    /// request is a new delivery and builds as any other; only builds started before
    /// <paramref name="closedAt"/>, GitHub's time for the close, are stopped, so a
    /// <c>closed</c> delivery that arrives late or is resent after the reopen leaves the
    /// new build alone. Best-effort: a failure is logged, and the builds run to their
    /// end as they did before.
    /// </summary>
    private async Task StopBuildsOfClosedPullRequestAsync(
        GitHubWebhookJob job, int number, DateTime? closedAt, bool merged, AsyncServiceScope orgScope, CancellationToken ct)
    {
        // A close GitHub put no time on cannot be told from a stale one.
        if (closedAt is not { } at) return;
        try
        {
            var db = orgScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var repositoryIds = await GitHubRepositoryMatch.TrackingRepositoryIdsAsync(db, job.CloneUrl, ct).ConfigureAwait(false);
            var message = merged ? MergedMessage : ClosedMessage;
            var closed = await orgScope.ServiceProvider.GetRequiredService<ProjectBuildImporter>()
                .ClosePullRequestBuildsAsync(repositoryIds, number, at, message, ct).ConfigureAwait(false);
            if (closed.Count == 0) return;

            foreach (var build in closed)
            {
                if (build.ReleaseId is int releaseId) _queue.CancelBuild(releaseId);
            }

            var checks = orgScope.ServiceProvider.GetRequiredService<GitHubCheckRunService>();
            foreach (var build in closed)
            {
                if (build.CheckRunId is not long checkRunId) continue;
                await checks.AbandonAsync(
                    job.InstallationId, job.RepositoryFullName, checkRunId, message, ct,
                    title: merged ? "Stopped: the pull request was merged" : "Stopped: the pull request was closed",
                    conclusion: GitHubCheckConclusion.Cancelled).ConfigureAwait(false);
            }
            _logger.LogInformation("Stopped {Count} build(s) for {Job}.", closed.Count, Describe(job));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not stop the builds for {Job}.", Describe(job));
        }
    }

    /// <summary>
    /// Brings the Repositories list's row for the repository up to date after one of
    /// the workbench's own pull requests merged or closed. A failure is logged and goes
    /// no further: the row keeps what it had, and the nightly check reads it again.
    /// </summary>
    private async Task RefreshRepositoryAfterCloseAsync(
        string repository, int number, GitHubWebhookJob job, AsyncServiceScope orgScope, CancellationToken ct)
    {
        try
        {
            var files = orgScope.ServiceProvider.GetRequiredService<RepositoryFilesService>();
            await files.RefreshAfterPullRequestClosedAsync(repository, number, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not check {Job} again on the Repositories list.", Describe(job));
        }

        // Anyone's pull request closing changes the open count (#1944). Counted even
        // after the follow-up above, which may have stepped aside or failed: it is
        // two calls.
        await RecountAsync(job, orgScope, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds an open pull request, then, when the delivery opened or reopened it,
    /// updates the Repositories list's open pull request count (#1944).
    /// </summary>
    private async Task BuildThenCountAsync(GitHubPullRequestJob job, CancellationToken ct)
    {
        try
        {
            await BuildPullRequestAsync(job, ct).ConfigureAwait(false);
        }
        finally
        {
            // Counted whether or not the build could start: the pull request is open either way.
            if (job.IsOpened && !ct.IsCancellationRequested)
            {
                await CountOpenedAsync(job, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Runs in the build's <c>finally</c>, so it never throws: a failure here must not
    /// hide the build's own.
    /// </summary>
    private async Task CountOpenedAsync(GitHubPullRequestJob job, CancellationToken ct)
    {
        try
        {
            var resolved = await ResolveOrganizationAsync(job.InstallationId, ct).ConfigureAwait(false);
            if (resolved is null) return;
            using var orgScope = AmbientOrganizationScope.Enter(resolved.Value.Identity);
            await using var scope = _services.CreateAsyncScope();
            await RecountAsync(job, scope, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not count the pull requests after {Job}.", Describe(job));
        }
    }

    /// <summary>
    /// Reads the repository's open pull request and branch counts again for the
    /// Repositories list. Best-effort: a failure is logged, and the next check counts.
    /// </summary>
    private async Task RecountAsync(GitHubWebhookJob job, AsyncServiceScope orgScope, CancellationToken ct)
    {
        try
        {
            var files = orgScope.ServiceProvider.GetRequiredService<RepositoryFilesService>();
            await files.RecountAsync(job.RepositoryFullName, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not count the pull requests and branches after {Job}.", Describe(job));
        }
    }

    /// <summary>A push that created its branch: GitHub sends an all-zero "before".</summary>
    private static bool IsCreated(GitHubPushJob push) =>
        push.BeforeSha.Length > 0 && push.BeforeSha.All(c => c == '0');

    /// <summary>
    /// Refreshes the organisation's modules copied from the pushed branch, in a
    /// scope of their own. A failure is logged and goes no further: the module
    /// records its own error, and the daily pass tries again.
    /// </summary>
    private async Task RefreshModulesAsync(GitHubPushJob push, CancellationToken ct)
    {
        try
        {
            await using var scope = _services.CreateAsyncScope();
            var sources = scope.ServiceProvider.GetRequiredService<ModuleSourceService>();
            var updated = await sources.RefreshForPushAsync(push.RepositoryFullName, push.Branch, push.DefaultBranch, push.HeadSha, ct)
                .ConfigureAwait(false);
            if (updated > 0)
            {
                _logger.LogInformation("Updated {Count} module(s) from the push {Job}.", updated, Describe(push));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not refresh the modules copied from {Job}.", Describe(push));
        }
    }

    /// <summary>
    /// Queues a build of every pipeline that builds on push and watches the pushed
    /// branch (#1079), each as the person who turned that on, the way
    /// <c>PreviewCheckScheduler</c> starts a nightly check as its person. A refusal
    /// pauses building on push for that pipeline with the reason on the page; a
    /// started build lifts an earlier pause. One pipeline's trouble is not the others'.
    /// </summary>
    private async Task StartPushBuildsAsync(
        GitHubPushJob push, AmbientOrganizationScope.OrganizationIdentity identity, AsyncServiceScope orgScope, CancellationToken ct)
    {
        var pushBuilds = orgScope.ServiceProvider.GetRequiredService<PushBuildService>();
        var changes = orgScope.ServiceProvider.GetRequiredService<ExtensionChangeDetector>();
        var dueBuilds = await pushBuilds.ListDueAsync(push, ct, c => changes.PushChangesExtensionsAsync(
            push.InstallationId, push.RepositoryFullName, push.HeadSha, push.ChangedPaths, c),
            (builtSha, c) => changes.ChangesExtensionsSinceAsync(
                push.InstallationId, push.RepositoryFullName, builtSha, push.HeadSha, c)).ConfigureAwait(false);
        foreach (var due in dueBuilds)
        {
            var (settled, blocked) = (true, due.Blocked);
            if (due.UserId is { } userId)
            {
                (settled, blocked) = await StartPushBuildAsync(push, identity, due, userId, ct).ConfigureAwait(false);
            }
            else
            {
                _logger.LogInformation(
                    "Did not build pipeline {PipelineId} for {Job}: {Reason}", due.PipelineId, Describe(push), due.Blocked);
            }
            if (settled)
            {
                await pushBuilds.SetBlockedAsync(due.PipelineId, blocked, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Starts one build on push as <paramref name="userId"/>. Returns whether the
    /// attempt settles the pipeline's pause, and the pause to show: null when it
    /// queued, the reason when it was refused. An unexpected failure settles nothing.
    /// </summary>
    private async Task<(bool Settled, string? Blocked)> StartPushBuildAsync(
        GitHubPushJob push, AmbientOrganizationScope.OrganizationIdentity identity, PushBuildDue due, int userId, CancellationToken ct)
    {
        var outcome = await AutomatedBuilds.StartAsAsync(
            _services, identity.OrganizationId, identity.IsSystemOrganization, userId,
            importer => importer.StartPushBuildAsync(due.PipelineId, due.RepositoryId, push.HeadSha, ct),
            "the build could not start.").ConfigureAwait(false);
        if (outcome.Error is { } error)
        {
            // Not something the pipeline can be told to fix: log it and leave any
            // pause as it is. The next push tries again.
            _logger.LogError(error, "Could not start a build on push of pipeline {PipelineId} for {Job}.", due.PipelineId, Describe(push));
            return (false, null);
        }
        if (outcome.Refusal is { } reason)
        {
            _logger.LogInformation(
                "Paused building on push for pipeline {PipelineId} ({Job}) as user {UserId}: {Reason}", due.PipelineId, Describe(push), userId, reason);
        }
        return (true, outcome.Refusal);
    }

    private async Task BuildPullRequestAsync(GitHubPullRequestJob job, CancellationToken ct)
    {
        // Superseded before we even reached it: a newer push to the same pull
        // request arrived while this one waited. Building it would spend a
        // compile on a commit no reviewer is looking at, and would then complete
        // the check run for the wrong head.
        if (!_queue.IsLatest(job.Key, job.HeadSha))
        {
            _logger.LogInformation(
                "Skipping a pull-request build for {Job}: a newer commit was pushed before it started.", Describe(job));
            return;
        }

        var resolved = await ResolveOrganizationAsync(job.InstallationId, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            // Ordinary rather than alarming: a GitHub organisation can have the
            // app installed without any workbench organisation having connected it,
            // and a disconnected one keeps its webhook until somebody removes the
            // installation on GitHub.
            _logger.LogInformation(
                "Dropped a pull-request delivery for {Repository}: no organisation on this deployment has connected installation {InstallationId}.",
                job.RepositoryFullName, job.InstallationId);
            return;
        }

        var (identity, orgLogin) = resolved.Value;
        using var orgScope = AmbientOrganizationScope.Enter(identity);
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // A pull request from a member's own fork is built, and this is where
        // "member" stops being GitHub's word from the delivery and becomes an
        // answer we asked for ourselves. The delivery's author_association is
        // stamped when the pull request is opened and re-used by every later
        // push, so somebody who has left the organisation in the meantime still
        // arrives labelled MEMBER. Nothing is cloned until GitHub confirms the
        // membership now, on the installation token.
        if (job.IsMemberFork && !await AuthorIsStillAMemberAsync(job, orgLogin, scope, ct).ConfigureAwait(false))
        {
            // Dropped before any check run is opened: there is nothing to leave
            // spinning, and a pull request whose author we cannot vouch for is
            // one the workbench says nothing about at all.
            return;
        }

        // Which solutions track this repository, under the organisation's own
        // query filter. Matching is on the normalised clone URL, because the same
        // repository is entered by hand with and without the .git suffix and with
        // either case.
        var matches = (await GitHubRepositoryMatch.TrackingRepositoriesAsync(db, job.CloneUrl, ct).ConfigureAwait(false))
            // One solution, one build, even when it lists the repository twice.
            .GroupBy(r => r.ProjectId)
            .Select(g => g.First())
            // Oldest solution first: it is the one whose run carries the fixed
            // check name (#1940), so it must not depend on row order.
            .OrderBy(r => r.ProjectId)
            .ToList();

        if (matches.Count == 0)
        {
            _logger.LogInformation(
                "Dropped a pull-request delivery for {Repository}: no solution in organisation {OrganizationId} tracks it.",
                job.RepositoryFullName, identity.OrganizationId);
            return;
        }

        var checks = scope.ServiceProvider.GetRequiredService<GitHubCheckRunService>();
        // Asked for one solution ("Build a pull request again"): only that one builds.
        // matches stays whole, since the oldest solution's run carries the fixed name.
        var mine = job.OnlyProjectId is int only ? matches.Where(m => m.ProjectId == only).ToList() : matches;
        if (mine.Count == 0) return;
        var toBuild = mine;
        if (await NotBuiltBecauseAsync(job, scope, ct).ConfigureAwait(false) is { } notBuilt)
        {
            // Reported across every match, so the oldest solution keeps the fixed check
            // name; those already said "Not built" when the pull request was opened.
            toBuild = (await ReportNotBuiltAsync(job, matches, notBuilt, checks, ct).ConfigureAwait(false))
                .Where(m => mine.Contains(m)).ToList();
            if (toBuild.Count == 0) return;
        }
        else if (job.IsRetarget)
        {
            // A build compiles the head, not a merge with the base, so moving the pull
            // request changes nothing a build of this commit already answered. Only a
            // solution with no such build (or a failed one) is built.
            var built = await db.OeProjectBuilds.AsNoTracking()
                .Where(b => b.Trigger == ProjectBuildTrigger.PullRequest
                            && b.PullRequestNumber == job.PullRequestNumber
                            && b.HeadSha == job.HeadSha
                            && b.Status != ProjectBuildStatus.Failed)
                .Select(b => b.ProjectId)
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false);
            toBuild = matches.Where(m => !built.Contains(m.ProjectId)).ToList();
            if (toBuild.Count == 0)
            {
                _logger.LogInformation("Did not build {Job} again: it moved onto {BaseRef}, and this commit is already built.", Describe(job), job.BaseRef);
                _queue.Settle(job.Key, job.HeadSha);
                return;
            }
        }

        var importer = scope.ServiceProvider.GetRequiredService<ProjectBuildImporter>();

        foreach (var match in toBuild)
        {
            var primary = match.ProjectId == matches[0].ProjectId;
            long? checkRunId = null;
            try
            {
                checkRunId = await checks.OpenAsync(
                    job.InstallationId, job.RepositoryFullName, match.ProjectName, job.HeadSha, match.ProjectId, primary, ct)
                    .ConfigureAwait(false);

                await importer.StartPullRequestBuildAsync(
                    projectId: match.ProjectId,
                    repositoryId: match.RepositoryId,
                    repositoryFullName: job.RepositoryFullName,
                    installationId: job.InstallationId,
                    headSha: job.HeadSha,
                    headRef: job.HeadRef,
                    pullRequestNumber: job.PullRequestNumber,
                    checkRunId: checkRunId,
                    forkAuthor: job.IsMemberFork ? job.AuthorLogin : null,
                    ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // One solution's failure is not the others'. The pull request
                // simply gets one fewer answer, and the reason is here.
                _logger.LogError(ex,
                    "Could not start a pull-request build of solution {ProjectId} for {Job}.", match.ProjectId, Describe(job));

                // The run was opened before the build was queued, so a failure
                // between the two would leave it spinning on the pull request
                // until somebody pushed again. Close it instead, saying why.
                if (checkRunId is long openRun)
                {
                    await checks.AbandonAsync(
                        job.InstallationId, job.RepositoryFullName, openRun,
                        "The workbench could not start this build. Push again, or look at the solution in the workbench.",
                        ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Why a pull request is answered without a build: the check's conclusion, title and summary.</summary>
    private sealed record NotBuilt(string Conclusion, string Title, string Summary);

    /// <summary>
    /// Why <paramref name="job"/> is not built, or null when it is. It may fail one of the
    /// organisation's checks (<see cref="PullRequestRuleService"/>); the organisation
    /// may build only pull requests into some branches; and one that changes nothing a
    /// build compiles (<see cref="ExtensionChangeDetector"/>) would only compile the same
    /// apps as its base branch again. The branch is asked before the files.
    /// </summary>
    private async Task<NotBuilt?> NotBuiltBecauseAsync(GitHubPullRequestJob job, AsyncServiceScope scope, CancellationToken ct)
    {
        var policy = await scope.ServiceProvider.GetRequiredService<PullRequestBuildPolicyService>()
            .GetSettingsAsync(ct).ConfigureAwait(false);
        var ruleService = scope.ServiceProvider.GetRequiredService<PullRequestRuleService>();
        var rules = (await ruleService.ListAsync(ct).ConfigureAwait(false))
            .Where(r => r.Enabled && Domain.ValueObjects.PullRequestRuleKinds.RunsBeforeBuild(r.Kind))
            .ToList();
        var baseRef = policy.Branches == Domain.ValueObjects.PullRequestBuildBranches.All && rules.Count == 0
            ? job.BaseRef
            : await CurrentBaseAsync(job, scope, ct).ConfigureAwait(false);

        // The organisation's before-build checks come first, and apply whether or not
        // the pull request would be built: a failed one is what keeps it from being
        // merged. The after-build ones are read as the build's check is completed.
        if (rules.Count > 0
            && await ruleService.FindViolationAsync(
                rules, job.InstallationId, job.RepositoryFullName, baseRef,
                await DefaultBranchForRulesAsync(job, rules, scope, ct).ConfigureAwait(false),
                job.HeadSha, job.HeadRef, ct).ConfigureAwait(false) is { } violation)
        {
            return new NotBuilt(GitHubCheckConclusion.Failure, violation.Title, violation.Summary);
        }

        if (!policy.Builds(baseRef, job.DefaultBranch))
        {
            var which = policy.Branches == Domain.ValueObjects.PullRequestBuildBranches.DefaultBranch
                ? $"into the default branch ({job.DefaultBranch})"
                : $"into {string.Join(", ", policy.ListedBranches)}";
            return new NotBuilt(
                GitHubCheckConclusion.Neutral,
                $"Not built: pull requests into {baseRef} are not built",
                $"Your organisation builds only pull requests {which}. An admin can change this in AL Workbench, "
                + "under Administration \u2192 Repositories.");
        }

        var changes = scope.ServiceProvider.GetRequiredService<ExtensionChangeDetector>();
        if (!await changes.PullRequestChangesExtensionsAsync(
                job.InstallationId, job.RepositoryFullName, job.PullRequestNumber, job.HeadSha, ct).ConfigureAwait(false))
        {
            return new NotBuilt(
                GitHubCheckConclusion.Success,
                "No extension changes",
                "This pull request changes nothing inside an extension, only files such as workspace settings, "
                + "workflows or documentation. The extensions are the same as on the branch it goes into, so it was not built.");
        }
        return null;
    }

    /// <summary>
    /// The repository's default branch, for rules that name it rather than a branch: the
    /// delivery's, or GitHub's when the delivery did not say. Empty when neither can, and
    /// then those rules do not apply.
    /// </summary>
    private async Task<string> DefaultBranchForRulesAsync(
        GitHubPullRequestJob job, IReadOnlyList<PullRequestRuleInput> rules, AsyncServiceScope scope, CancellationToken ct)
    {
        if (job.DefaultBranch.Length > 0 || rules.All(r => r.BaseBranch is not null)) return job.DefaultBranch;
        if (job.RepositoryFullName.Split('/') is not [var owner, var repo]) return string.Empty;
        try
        {
            var github = scope.ServiceProvider.GetRequiredService<GitHubAppClient>();
            var token = await github.GetInstallationTokenAsync(job.InstallationId, ct).ConfigureAwait(false);
            return (await github.GetMergeMethodsAsync(token, owner, repo, ct).ConfigureAwait(false)).DefaultBranch;
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex, "Could not read the default branch of {Job}; checks on the default branch are skipped.", Describe(job));
            return string.Empty;
        }
    }

    /// <summary>
    /// The branch the pull request goes into now, read from GitHub: a delivery that waited
    /// in the queue, or was resent, may carry a base it has since been moved off. The
    /// delivery's own base when GitHub cannot say.
    /// </summary>
    private async Task<string> CurrentBaseAsync(GitHubPullRequestJob job, AsyncServiceScope scope, CancellationToken ct)
    {
        if (job.RepositoryFullName.Split('/') is not [var owner, var repo]) return job.BaseRef;
        try
        {
            var github = scope.ServiceProvider.GetRequiredService<GitHubAppClient>();
            var token = await github.GetInstallationTokenAsync(job.InstallationId, ct).ConfigureAwait(false);
            var now = await github.GetPullRequestHeadAsync(token, owner, repo, job.PullRequestNumber, ct).ConfigureAwait(false);
            return now is { BaseRef.Length: > 0 } ? now.BaseRef : job.BaseRef;
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex, "Could not read the current base branch of {Job}; using the one the delivery named.", Describe(job));
            return job.BaseRef;
        }
    }

    /// <summary>
    /// Completes a check run per solution for a pull request that is not built and frees
    /// its place in the queue's head bookkeeping. Returns the solutions to build after
    /// all: where a "no extension changes" pass could not be reported, the build is what
    /// gives the pull request its check. A workbench pull request answered with a pass
    /// is merged by <see cref="WorkbenchPullRequestMergeScheduler"/>, not here, so the
    /// repository's own workflows have time to register their checks first.
    /// </summary>
    private async Task<List<(int RepositoryId, int ProjectId, string ProjectName)>> ReportNotBuiltAsync(
        GitHubPullRequestJob job,
        IReadOnlyList<(int RepositoryId, int ProjectId, string ProjectName)> matches,
        NotBuilt notBuilt,
        GitHubCheckRunService checks,
        CancellationToken ct)
    {
        _logger.LogInformation("Did not build {Job}: {Reason}", Describe(job), notBuilt.Title);
        var unreported = new List<(int RepositoryId, int ProjectId, string ProjectName)>();
        foreach (var match in matches)
        {
            var reported = await checks.ReportNotBuiltAsync(
                job.InstallationId, job.RepositoryFullName, match.ProjectName, job.HeadSha, match.ProjectId,
                primary: match.ProjectId == matches[0].ProjectId,
                notBuilt.Conclusion, notBuilt.Title, notBuilt.Summary, ct).ConfigureAwait(false);
            if (!reported) unreported.Add(match);
        }
        if (notBuilt.Conclusion == GitHubCheckConclusion.Success && unreported.Count > 0)
        {
            _logger.LogWarning("Building {Job} after all for {Count} solution(s): the check saying it needs no build could not be reported.",
                Describe(job), unreported.Count);
            return unreported;
        }
        _queue.Settle(job.Key, job.HeadSha);
        return [];
    }

    /// <summary>
    /// Whether GitHub still calls <paramref name="job"/>'s author a member of
    /// <paramref name="orgLogin"/>, asked on the installation token.
    ///
    /// <para><strong>An answer we could not get is a refusal.</strong> GitHub
    /// being unreachable, the app being unconfigured, the organisation login not
    /// recorded - none of those are a yes, and the cost of guessing wrong is a
    /// stranger's code compiled on the customer's own installation. So every
    /// unhappy path here returns false, and the reason is in the log.</para>
    /// </summary>
    private async Task<bool> AuthorIsStillAMemberAsync(
        GitHubPullRequestJob job, string orgLogin, AsyncServiceScope scope, CancellationToken ct)
    {
        if (orgLogin.Length == 0 || job.AuthorLogin.Length == 0)
        {
            _logger.LogInformation(
                "Dropped a fork pull-request delivery for {Job}: there is no organisation login or author to check membership for.",
                Describe(job));
            return false;
        }

        try
        {
            var github = scope.ServiceProvider.GetRequiredService<GitHubAppClient>();
            var token = await github.GetInstallationTokenAsync(job.InstallationId, ct).ConfigureAwait(false);
            if (await github.InstallationSeesOrgMemberAsync(token, orgLogin, job.AuthorLogin, ct).ConfigureAwait(false))
            {
                _logger.LogInformation(
                    "Building {Job} from the author's own fork: GitHub confirms {Author} is a member of {Org}.",
                    Describe(job), job.AuthorLogin, orgLogin);
                return true;
            }

            _logger.LogInformation(
                "Dropped a fork pull-request delivery for {Job}: GitHub does not report {Author} as a member of {Org}.",
                Describe(job), job.AuthorLogin, orgLogin);
            return false;
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex,
                "Dropped a fork pull-request delivery for {Job}: could not ask GitHub whether {Author} is a member of {Org}.",
                Describe(job), job.AuthorLogin, orgLogin);
            return false;
        }
    }

    /// <summary>
    /// The organisation that connected <paramref name="installationId"/>, or null
    /// when none did. Internal so a test can drive the routing without the hosted
    /// loop.
    ///
    /// <para>Each organisation is asked under its own ambient scope and its own DI
    /// scope, so <see cref="GitHubConnectionService"/> reads that organisation's
    /// settings through the ordinary tenant filter - there is no
    /// <c>IgnoreQueryFilters()</c> anywhere in this path.</para>
    /// </summary>
    internal async Task<(AmbientOrganizationScope.OrganizationIdentity Identity, string OrgLogin)?>
        ResolveOrganizationAsync(long installationId, CancellationToken ct)
    {
        List<(int Id, bool IsSystem)> orgs;
        await using (var scope = _services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // The one cross-org read the schedulers already make: which
            // organisations exist. organizations carries no tenant filter, so this
            // needs no bypass.
            var rows = await db.Organizations.AsNoTracking()
                .Where(o => !o.IsPending)
                .Select(o => new { o.Id, o.IsSystem })
                .ToListAsync(ct).ConfigureAwait(false);
            orgs = rows.Select(o => (o.Id, o.IsSystem)).ToList();
        }

        foreach (var (orgId, isSystem) in orgs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var identity = AmbientOrganizationScope.OrganizationIdentity.ForOrganization(orgId, isSystem);
                using var ambient = AmbientOrganizationScope.Enter(identity);
                await using var scope = _services.CreateAsyncScope();
                var connection = scope.ServiceProvider.GetRequiredService<GitHubConnectionService>();
                var status = await connection.GetStatusAsync(ct).ConfigureAwait(false);
                if (status.InstallationId == installationId)
                {
                    return (identity, status.OrgLogin ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not read organisation {OrgId}'s GitHub connection while routing a webhook delivery.", orgId);
            }
        }
        return null;
    }

    /// <summary>
    /// A repository URL reduced to what identifies it: lower-cased host and path,
    /// no scheme, no credentials, no <c>.git</c> suffix, no trailing slash. Two
    /// spellings of the same repository - what an admin typed into a solution and
    /// what GitHub sent us - have to compare equal, or a tracked repository looks
    /// untracked.
    /// </summary>
    internal static string NormaliseRepositoryUrl(string? url)
    {
        var trimmed = (url ?? string.Empty).Trim();
        if (trimmed.Length == 0) return string.Empty;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            trimmed = uri.Host + uri.AbsolutePath;
        }
        else
        {
            // A scp-style remote (git@github.com:cronus/app.git) is not a URI.
            var at = trimmed.IndexOf('@');
            if (at >= 0) trimmed = trimmed[(at + 1)..];
            trimmed = trimmed.Replace(':', '/');
        }

        trimmed = trimmed.TrimEnd('/');
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }
        return trimmed.ToLowerInvariant();
    }
}
