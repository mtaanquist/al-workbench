using System.Globalization;
using System.Text.Json.Serialization;
using System.Text;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Domain.ValueObjects.ObjectExplorer;
using ALDevToolbox.Services.Gateways;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.Notifications;
using ALDevToolbox.Services.ObjectExplorer.Bc;
using ALWorkbench.Gateway.Contracts;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.ObjectExplorer.Delivery;

/// <summary>
/// Creates and runs <see cref="OeProjectDelivery"/> runs — the publish side of SaaS
/// delivery. A deployment of a successful build to a deployment pipeline's target is created
/// here (access-gated, target snapshotted) and enqueued to <see cref="DeliveryQueue"/>;
/// <see cref="DeliveryWorker"/> then calls <see cref="RunDeliveryAsync"/>, which claims
/// the row and drives the per-app upload → install → poll flow through the
/// <see cref="IDeliveryTarget"/> seam, which <see cref="DeliveryTargetFactory"/> picks per
/// environment (#1374). Every failure is captured onto the row (never thrown out of the
/// worker). The BC secret never passes through here. See
/// <c>.design/saas-delivery.md</c> ("Publish flow", "Services &amp; seams") and
/// <c>.design/on-prem-gateway.md</c> ("Deploying to on-premises").
/// </summary>
public sealed class DeliveryService
{
    /// <summary>Why a deployment through a disabled deployment pipeline is refused (#1131).</summary>
    public const string DisabledRefusal = "This deployment pipeline is disabled. Enable it to deploy.";

    /// <summary>Why a build is not deployed without approval once the pipeline that built it is disabled or deleted (#1335).</summary>
    public const string BuildPipelineStoppedRefusal =
        "The pipeline that built it was disabled or deleted while it ran.";

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ProjectAccess _access;
    private readonly DeliveryTargetFactory _targets;
    private readonly DeliveryQueue _queue;
    private readonly Bc.BcPanelCache _panelCache;
    private readonly ILogger<DeliveryService> _logger;
    private readonly ALDevToolbox.Services.Tools.ToolEnablement _tools;
    private readonly TimeProvider _clock;

    public DeliveryService(
        AppDbContext db,
        IOrganizationContext orgContext,
        ProjectAccess access,
        DeliveryTargetFactory targets,
        DeliveryQueue queue,
        Bc.BcPanelCache panelCache,
        ALDevToolbox.Services.Tools.ToolEnablement tools,
        TimeProvider clock,
        ILogger<DeliveryService> logger)
    {
        _tools = tools;
        _clock = clock;
        _db = db;
        _orgContext = orgContext;
        _access = access;
        _targets = targets;
        _queue = queue;
        _panelCache = panelCache;
        _logger = logger;
    }

    /// <summary>How long to wait between install-operation polls. Shortened by tests.</summary>
    internal TimeSpan PollDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long to wait for one app's install before giving up. Shortened by tests.</summary>
    internal TimeSpan PollTimeoutPerApp { get; set; } = TimeSpan.FromMinutes(10);

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organization in scope; delivery called outside an authenticated request.");

    // ── Create + enqueue ──────────────────────────────────────────────────────

    /// <summary>
    /// Creates a delivery of <paramref name="projectBuildId"/> through
    /// <paramref name="releasePipelineId"/> to run immediately (the "Deploy now" path).
    /// Thin wrapper over <see cref="ScheduleDeliveryAsync"/> with <c>scheduledFor = now</c>.
    /// </summary>
    public Task<int> ReleaseBuildNowAsync(int releasePipelineId, int projectBuildId, CancellationToken ct = default)
        => ScheduleDeliveryAsync(releasePipelineId, projectBuildId, _clock.GetUtcNow().UtcDateTime, ct);

    /// <summary>
    /// Creates a delivery of <paramref name="projectBuildId"/> through
    /// <paramref name="releasePipelineId"/>, scheduled for <paramref name="scheduledForUtc"/>.
    /// Validates access (the project owner / org Admin), that the build is a successful
    /// build of the deployment pipeline's build pipeline with deliverables, that the target
    /// environment can take an install, and that the pipeline's install timing is one
    /// Business Central still accepts. Snapshots the target so later edits don't
    /// rewrite history, and records whether the chosen time is <em>outside</em> the
    /// environment's update window (the audited override). A delivery due now/in the past
    /// is enqueued immediately; a future one is left for <see cref="DeliveryScheduler"/> to
    /// enqueue when due. Returns the new delivery id. Throws
    /// <see cref="PlanValidationException"/> on a bad request,
    /// <see cref="ProjectAccessDeniedException"/> when not permitted.
    /// <para>
    /// <paramref name="installRightAway"/> is the per-deployment way out of a pipeline that
    /// hands installs to Business Central's next update (#1471): the apps install as soon
    /// as they arrive, which is also what a first install and a build with several apps
    /// need. It changes nothing for a pipeline that already installs on arrival.
    /// </para>
    /// </summary>
    public Task<int> ScheduleDeliveryAsync(int releasePipelineId, int projectBuildId, DateTime scheduledForUtc, CancellationToken ct = default,
        bool installRightAway = false)
        => CreateDeliveryAsync(releasePipelineId, projectBuildId, scheduledForUtc, forceSyncOnce: false, ct, installRightAway: installRightAway);

    /// <summary>
    /// <see cref="ReleaseBuildNowAsync"/> for an agent (the <c>deploy_build</c> MCP tool).
    /// A production deployment asks a person to confirm it on the deployment pipeline's
    /// page, and an agent has no such step, so a non-sandbox environment is refused here
    /// unless the organisation has switched on
    /// <see cref="OrganizationSettings.AgentsMayDeployToProduction"/>; then it deploys
    /// immediately, unconfirmed (#1122).
    /// </summary>
    public Task<int> DeployNowForAgentAsync(int releasePipelineId, int projectBuildId, CancellationToken ct = default)
        => CreateDeliveryAsync(releasePipelineId, projectBuildId, _clock.GetUtcNow().UtcDateTime, forceSyncOnce: false, ct, forAgent: true);

    internal static string ProductionRefusedForAgents(string environmentName) =>
        $"{environmentName} is not a sandbox, and this organisation does not let AI assistants deploy to production. Deploy to it from the deployment pipeline's page, which asks you to confirm first.";

    /// <summary>
    /// Why an AI assistant may not deploy to an on-premises production tier, whatever the
    /// organisation's setting for production says (#1367).
    /// </summary>
    internal static string OnPremisesProductionRefusedForAgents(string environmentName) =>
        $"{environmentName} is an on-premises production service tier. AI assistants can't deploy to on-premises production, because a deployment there can restart the customer's service tiers. Deploy to it from the deployment pipeline's page, which asks you to confirm first.";

    /// <summary>
    /// Deploys a failed delivery's build again, now, through the same deployment pipeline
    /// (#931). With <paramref name="forceSyncOnce"/> the new delivery snapshots
    /// <see cref="BcSyncMode.ForceSync"/> as its own schema sync mode; the pipeline's
    /// setting is not touched, so the deployment after this one is back on the pipeline's
    /// mode. Everything else - access, the environment gate, the build and timing checks -
    /// is the ordinary deployment's. Apps the environment already has at the build's version
    /// are skipped by the run, which is what makes a retry after a partial failure safe.
    /// The Production acknowledgement is the dialog's, as it is for every deployment. Throws
    /// <see cref="PlanValidationException"/> when the delivery is missing or did not fail.
    /// </summary>
    public async Task<int> ReleaseAgainAsync(int deliveryId, bool forceSyncOnce, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var failed = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { d.ReleasePipelineId, d.ProjectBuildId, d.Status })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("Delivery", "That deployment no longer exists.");
        if (failed.Status != ProjectDeliveryStatus.Failed)
        {
            throw Validation("Delivery", "Only a failed deployment can be deployed again.");
        }
        return await CreateDeliveryAsync(failed.ReleasePipelineId, failed.ProjectBuildId, _clock.GetUtcNow().UtcDateTime, forceSyncOnce, ct);
    }

    /// <summary>
    /// Asks Business Central who is signed in to the deployment pipeline's target
    /// environment, for the "are you sure" a person sees before a build that installs
    /// right away. Gated like deploying itself (owner or org Admin), since only someone who
    /// may deploy is asked. Read live, never cached and never stored.
    /// <para>
    /// Business Central failing to answer is not a reason to stop somebody deploying, so
    /// it comes back as <see cref="OpenSessionsCheck.Failure"/> for the page to show rather
    /// than as an exception. A pipeline that no longer exists throws
    /// <see cref="PlanValidationException"/>; not being allowed to deploy throws
    /// <see cref="ProjectAccessDeniedException"/>.
    /// </para>
    /// </summary>
    public async Task<OpenSessionsCheck> CheckOpenSessionsAsync(int releasePipelineId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var rp = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId && r.DeletedAt == null)
            .Select(r => new
            {
                r.ProjectId,
                OwnerId = r.Project!.CreatedByUserId,
                EnvName = r.ProjectEnvironment!.Name,
                r.ProjectEnvironmentId,
                r.ProjectEnvironment.Kind,
                r.ProjectEnvironment.ApplicationFamily,
            })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("ReleasePipeline", "This deployment pipeline no longer exists.");
        return await CheckOpenSessionsOnAsync(rp.OwnerId,
            new DeliveryTargetEnvironment(rp.ProjectId, rp.EnvName, rp.Kind, rp.ProjectEnvironmentId, rp.ApplicationFamily),
            releasePipelineId, ct);
    }

    /// <summary>
    /// The service tiers a deployment through <paramref name="releasePipelineId"/> restarts
    /// after its apps are installed, with the customer's scripts, for the Deploy dialog to
    /// warn with (#1368). Null for Business Central online, and for an on-premises
    /// environment that is no longer linked.
    /// </summary>
    public async Task<RestartGroupPlan?> GetRestartPlanAsync(int releasePipelineId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var environmentId = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId && r.DeletedAt == null
                        && r.ProjectEnvironment!.Kind == OeEnvironmentKind.OnPremises)
            .Select(r => (int?)r.ProjectEnvironmentId)
            .FirstOrDefaultAsync(ct);
        return environmentId is { } id ? await RestartGroupPlan.LoadAsync(_db, id, ct) : null;
    }

    /// <summary>
    /// The build's objects against the licence of the deployment pipeline's target (#1370),
    /// for the Deploy dialog to refuse with before the person commits. Null for Business
    /// Central online, which never checks. Deploying checks again whatever this said.
    /// </summary>
    public async Task<LicenceCheck?> CheckLicenceAsync(int releasePipelineId, int buildId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var rp = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId && r.DeletedAt == null
                        && r.ProjectEnvironment!.Kind == OeEnvironmentKind.OnPremises)
            .Select(r => new { r.ProjectId, r.ProjectEnvironmentId })
            .FirstOrDefaultAsync(ct);
        if (rp is null) return null;
        await _access.EnsureCanViewAsync(rp.ProjectId, ct);
        if (!await _db.OeProjectBuilds.AsNoTracking().AnyAsync(b => b.Id == buildId && b.ProjectId == rp.ProjectId, ct)) return null;
        return await LicenceRangeCheck.ForDeploymentAsync(_db, rp.ProjectEnvironmentId, buildId, _clock.GetUtcNow().UtcDateTime, ct);
    }

    /// <summary>
    /// <see cref="CheckOpenSessionsAsync"/> for a deployment already made, asked about the
    /// environment that deployment installs to (its own snapshot), not whatever its
    /// pipeline has been pointed at since. Used when a waiting deployment is moved to now.
    /// </summary>
    public async Task<OpenSessionsCheck> CheckOpenSessionsForDeliveryAsync(int deliveryId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var d = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new
            {
                d.ProjectId,
                d.ReleasePipelineId,
                OwnerId = d.ReleasePipeline!.Project!.CreatedByUserId,
                d.EnvironmentName,
                PipelineEnvironmentId = d.ReleasePipeline.ProjectEnvironmentId,
            })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("Delivery", "That deployment no longer exists.");
        // The same environment the run resolves: the snapshot name, preferring the
        // pipeline's own environment when two share it.
        var env = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.ProjectId == d.ProjectId && e.Name == d.EnvironmentName)
            .Where(EnvironmentQueries.HoldsName)
            .OrderBy(e => e.Id == d.PipelineEnvironmentId ? 0 : 1)
            .Select(e => new { e.Id, e.Kind, e.ApplicationFamily })
            .FirstOrDefaultAsync(ct);
        return await CheckOpenSessionsOnAsync(d.OwnerId,
            new DeliveryTargetEnvironment(d.ProjectId, d.EnvironmentName, env?.Kind ?? OeEnvironmentKind.Online, env?.Id, env?.ApplicationFamily),
            d.ReleasePipelineId, ct);
    }

    private async Task<OpenSessionsCheck> CheckOpenSessionsOnAsync(
        int? ownerId, DeliveryTargetEnvironment environment, int releasePipelineId, CancellationToken ct)
    {
        var envName = environment.Name;
        await _access.EnsureCanManageAsync(environment.ProjectId, ownerId, ct);
        if (_targets.Unavailable(environment.Kind, envName) is { } unavailable)
        {
            return OpenSessionsCheck.Unknown(envName, unavailable);
        }
        var target = _targets.Create(environment);

        // The person is waiting in a dialog for this answer, so it gets a short leash rather
        // than the HTTP client's own timeout.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OpenSessionsTimeout);

        try
        {
            await target.ConnectAsync(timeout.Token);
        }
        catch (DeliveryTargetException ex)
        {
            // The connection's own sentence (not set up, secret expired, the gateway is
            // offline) says what to fix.
            _logger.LogWarning("Couldn't sign in to check the sessions on {Env} before deploying through pipeline {ReleasePipelineId}: {Message}",
                envName, releasePipelineId, ex.Message);
            return OpenSessionsCheck.Unknown(envName, ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TookTooLong();
        }

        try
        {
            return await target.CheckOpenSessionsAsync(timeout.Token);
        }
        catch (DeliveryTargetException ex)
        {
            _logger.LogWarning("Couldn't read the sessions on {Env} before deploying through pipeline {ReleasePipelineId}: {Message}",
                envName, releasePipelineId, ex.Message);
            return OpenSessionsCheck.Unknown(envName, "Business Central didn't answer.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TookTooLong();
        }

        OpenSessionsCheck TookTooLong()
        {
            _logger.LogWarning("Reading the sessions on {Env} before deploying through pipeline {ReleasePipelineId} timed out.",
                envName, releasePipelineId);
            return OpenSessionsCheck.Unknown(envName, "Business Central took too long to answer.");
        }
    }

    /// <summary>How long <see cref="CheckOpenSessionsAsync"/> waits for Business Central. Shortened by tests.</summary>
    internal TimeSpan OpenSessionsTimeout { get; set; } = TimeSpan.FromSeconds(15);

    private async Task<int> CreateDeliveryAsync(int releasePipelineId, int projectBuildId, DateTime scheduledForUtc, bool forceSyncOnce, CancellationToken ct,
        string? parkedLog = null, bool forAgent = false, bool installRightAway = false)
    {
        var orgId = RequireOrganizationId();
        // Deploying spends the customer's Business Central credential, and it
        // can be started from the build pipeline's page as well as the
        // deployment pipeline's, so the step-up rule for Deployment pipelines
        // is checked here rather than trusted to the route gate.
        await _tools.EnsureStepUpAsync(Domain.Tools.ToolKey.Releases, ct);
        scheduledForUtc = DateTime.SpecifyKind(scheduledForUtc, DateTimeKind.Utc);

        var plan = await ResolveReleaseAsync(releasePipelineId, projectBuildId, checkAccess: true, ct, installRightAway: installRightAway);
        var sandbox = BcEnvironmentTypes.IsSandbox(plan.EnvType);
        // The organisation's "let AI assistants deploy to production" covers Business
        // Central online only. A deployment to an on-premises production tier also
        // restarts the customer's service tiers, and that starts as a person's decision on
        // the deployment pipeline's page. See .design/on-prem-gateway.md, "MCP parity".
        if (forAgent && !sandbox && plan.OnPremises)
        {
            throw Validation("ProjectEnvironment", OnPremisesProductionRefusedForAgents(plan.EnvName));
        }
        // A one-time Force sync is checked here, beside the pipeline's own in
        // ResolveReleaseAsync: on-premises, the customer's gateway settings decide.
        if (forceSyncOnce && plan.OnPremises && !await OnPremisesDeployFacts.AllowsForceSyncAsync(_db, plan.EnvironmentId, ct))
        {
            throw Validation("SchemaSyncMode", OnPremisesDeployFacts.ForceSyncRefusal(plan.EnvName));
        }
        if (forAgent && !sandbox
            && !await _db.OrganizationSettings.AsNoTracking()
                .Where(s => s.OrganizationId == orgId)
                .Select(s => s.AgentsMayDeployToProduction)
                .FirstOrDefaultAsync(ct))
        {
            throw Validation("ProjectEnvironment", ProductionRefusedForAgents(plan.EnvName));
        }
        // A parked delivery (the replacement a move writes before Business Central's copy is
        // cancelled) waits for approval, so nothing runs it if the move never finishes.
        var parked = parkedLog is not null;
        var openingLog = forAgent ? LogLine(DeliveryProposalLog.StartedByAgent(await CurrentUserNameAsync(ct), sandbox)) : parkedLog;
        var delivery = await WriteDeliveryAsync(orgId, plan, scheduledForUtc, forceSyncOnce, proposed: parked, ct,
            openingLog: openingLog, startedByAgent: forAgent);

        // Due now (or in the past) → enqueue immediately so "Deploy now" is snappy;
        // a future delivery is left for the DeliveryScheduler to enqueue when due.
        if (!parked && scheduledForUtc <= delivery.CreatedAt)
        {
            Enqueue(new DeliveryJob(delivery.Id, AmbientOrganizationScope.OrganizationIdentity.FromContext(_orgContext, "capturing identity for a delivery")));
        }

        _logger.LogInformation(
            "Created delivery {DeliveryId}: build {BuildId} → deployment pipeline {ReleasePipelineId} ({Env}) for {ScheduledFor:o}, {AppCount} app(s){Override}{ForceOnce}.",
            delivery.Id, plan.BuildId, plan.Id, plan.EnvName, scheduledForUtc, plan.Artifacts.Count,
            delivery.ScheduledOutsideWindow ? " (outside the update window)" : "",
            forceSyncOnce ? " (Force sync, this deployment only)" : "");
        return delivery.Id;
    }

    /// <summary>
    /// Writes one delivery of a resolved deployment, with a pending row per app. A proposed
    /// one (#934) has nobody behind it yet - the person who approves it becomes its
    /// triggering user - and opens its log with the line that says where it came from.
    /// </summary>
    private async Task<OeProjectDelivery> WriteDeliveryAsync(
        int orgId, ReleasePlan plan, DateTime scheduledForUtc, bool forceSyncOnce, bool proposed, CancellationToken ct,
        string? openingLog = null, bool withoutApproval = false, bool startedByAgent = false)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var delivery = new OeProjectDelivery
        {
            OrganizationId = orgId,
            ProjectId = plan.ProjectId,
            ReleasePipelineId = plan.Id,
            ProjectBuildId = plan.BuildId,
            TriggeredByUserId = proposed ? null : _orgContext.CurrentUserId,
            EnvironmentName = plan.EnvName,
            DeploymentSchedule = plan.WireSchedule,
            ScheduledByDeliveryWindow = plan.ByDeliveryWindow,
            // A one-time Force sync lives on this delivery only; the pipeline keeps its mode.
            SchemaSyncMode = forceSyncOnce ? BcSyncMode.ForceSync : plan.SchemaSyncMode,
            ScheduledFor = scheduledForUtc,
            // Audit the override: a window exists and the chosen time falls outside it.
            ScheduledOutsideWindow = plan.IsOutsideWindow(scheduledForUtc),
            Status = proposed ? ProjectDeliveryStatus.Proposed : ProjectDeliveryStatus.Scheduled,
            DiagnosticsLog = openingLog ?? (proposed ? LogLine(DeliveryProposalLog.Prepared(plan.BuildId)) : null),
            DeployedWithoutApproval = withoutApproval,
            StartedByAgent = startedByAgent,
            CreatedAt = now,
            UpdatedAt = now,
        };
        foreach (var result in NewResults(plan.Artifacts, orgId, now)) delivery.Results.Add(result);

        _db.OeProjectDeliveries.Add(delivery);
        await _db.SaveChangesAsync(ct);
        return delivery;
    }

    /// <summary>
    /// The status gate: throws when the environment's stored status refuses an install and
    /// Business Central, asked again, still does (see <see cref="RecheckEnvironmentStatusAsync"/>).
    /// </summary>
    private async Task ThrowIfEnvironmentRefusesAsync(
        int projectId, int environmentId, string envName, string? applicationFamily, string? storedStatus, CancellationToken ct)
    {
        if (BcEnvironmentStatus.RefusalMessage(envName, storedStatus) is { } storedRefusal
            && await RecheckEnvironmentStatusAsync(projectId, environmentId, envName, applicationFamily, storedRefusal, ct) is { } stillRefused)
        {
            throw Validation("ProjectEnvironment", stillRefused);
        }
    }

    /// <summary>How long a deployment waits for Business Central to re-read a refusing environment status. Shortened by tests.</summary>
    internal TimeSpan StatusRecheckTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Asks Business Central for the environment's status when the stored one refuses a
    /// deployment, writes the answer back to the environment row, and returns the refusal
    /// that still stands, or null when the environment can take the install after all.
    /// Without this, an environment that was Preparing when last read kept refusing every
    /// deployment until the next refresh, however long ago it came up.
    /// <para>
    /// Only a refusing status is re-read, so an ordinary deployment costs Business Central
    /// nothing extra. When the re-read fails the stored refusal stands, said to be the last
    /// one read, since deploying on a guess is worse than asking the person to try again.
    /// </para>
    /// </summary>
    private async Task<string?> RecheckEnvironmentStatusAsync(
        int projectId, int environmentId, string envName, string? applicationFamily, string storedRefusal, CancellationToken ct)
    {
        // A person is usually waiting in a dialog for this, so it gets a short leash.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StatusRecheckTimeout);

        BcDeliveryContext bc;
        try
        {
            bc = await _targets.OnlineTokens.AcquireDeliveryContextAsync(projectId, timeout.Token);
        }
        catch (BcApiException ex)
        {
            // The connection's own sentence (not set up, secret expired) says what to fix;
            // waiting would not help, so it must not read as "try again".
            _logger.LogWarning(ex, "Couldn't sign in to re-read environment {Env} (project {ProjectId}) before deploying.",
                envName, projectId);
            return ex.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CouldNotAsk();
        }

        BcEnvironment? live;
        try
        {
            live = await _targets.OnlineAdmin.GetEnvironmentAsync(bc.AccessToken, applicationFamily, envName, timeout.Token);
        }
        catch (Exception ex) when (ex is BcApiException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Couldn't re-read environment {Env} (project {ProjectId}) before deploying.", envName, projectId);
            return CouldNotAsk();
        }

        if (live is null)
        {
            return $"Business Central no longer has an environment called '{envName}'. Refresh the environments on the solution's Business Central page.";
        }

        await _db.OeProjectEnvironments.Where(e => e.Id == environmentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, live.Status)
                .SetProperty(e => e.StatusFetchedAt, _clock.GetUtcNow().UtcDateTime), ct);
        _panelCache.Invalidate(projectId, environmentId);

        var refusal = BcEnvironmentStatus.RefusalMessage(envName, live.Status);
        _logger.LogInformation("Re-read environment {Env} (project {ProjectId}) before deploying: {Status}, {Outcome}.",
            envName, projectId, live.Status, refusal is null ? "deploying" : "still refused");
        return refusal;

        string CouldNotAsk() =>
            storedRefusal + " Business Central couldn't be asked again just now, so this is the last status read. Try again in a moment.";
    }

    /// <summary>
    /// Everything a deployment of <paramref name="projectBuildId"/> through
    /// <paramref name="releasePipelineId"/> needs, checked the way every release is: the
    /// pipeline and its target still exist and can take an install, the build is a
    /// successful build of this pipeline's source with apps in it, and the pipeline's
    /// timing and schema sync are values Business Central still accepts. Shared by a
    /// hand-made deployment, an approval of a prepared one, and the preparing itself, so the
    /// three can never disagree about what is releasable. Throws
    /// <see cref="PlanValidationException"/>; with <paramref name="checkAccess"/> also
    /// <see cref="ProjectAccessDeniedException"/>.
    /// </summary>
    private async Task<ReleasePlan> ResolveReleaseAsync(int releasePipelineId, int projectBuildId, bool checkAccess, CancellationToken ct, bool checkEnvironmentStatus = true,
        bool installRightAway = false)
    {
        var rp = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId && r.DeletedAt == null)
            .Select(r => new
            {
                r.Id,
                r.ProjectId,
                r.BuildPipelineId,
                r.ArtifactSource,
                r.GithubReleaseRepositoryId,
                GithubReleaseRepositoryUrl = r.GithubReleaseRepository!.Url,
                r.DeploymentSchedule,
                r.SchemaSyncMode,
                r.RestrictBranch,
                r.AllowedBranch,
                r.ProjectEnvironmentId,
                r.DisabledAt,
                r.InstallSharedExtensions,
                OwnerId = r.Project!.CreatedByUserId,
                TimeZone = r.Project.BcTimeZone,
                EnvName = r.ProjectEnvironment!.Name,
                EnvMissing = r.ProjectEnvironment.MissingSince != null
                    || (r.ProjectEnvironment.Kind == OeEnvironmentKind.OnPremises && r.ProjectEnvironment.GatewayInstanceId == null),
                EnvKind = r.ProjectEnvironment.Kind,
                EnvStatus = r.ProjectEnvironment.Status,
                EnvFamily = r.ProjectEnvironment.ApplicationFamily,
                EnvType = r.ProjectEnvironment.Type,
                WindowStart = r.ProjectEnvironment.UpdateWindowStart,
                WindowEnd = r.ProjectEnvironment.UpdateWindowEnd,
                WindowDays = r.ProjectEnvironment.UpdateWindowDays,
            })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("ReleasePipeline", "This deployment pipeline no longer exists.");

        if (checkAccess)
        {
            await _access.EnsureCanManageAsync(rp.ProjectId, rp.OwnerId, ct);
        }

        // A disabled pipeline deploys nothing: not by hand, not by approval, not on its own (#1131).
        if (rp.DisabledAt is not null)
        {
            throw Validation("ReleasePipeline", DisabledRefusal);
        }

        if (rp.EnvMissing)
        {
            throw Validation("ProjectEnvironment", rp.EnvKind == OeEnvironmentKind.OnPremises
                ? "This deployment pipeline's target service tier is no longer linked to the solution. An administrator can link it again on the solution's Environments tab."
                : "This deployment pipeline's target environment is no longer present in Business Central. Refresh the environments and try again.");
        }
        // Only a kind of environment with a target can be deployed to. Online and a linked
        // on-premises tier both have one (#1367). See .design/on-prem-gateway.md,
        // "Deploying to on-premises".
        if (_targets.Unavailable(rp.EnvKind, rp.EnvName) is { } unavailable)
        {
            throw Validation("ProjectEnvironment", unavailable);
        }
        // The cached status catches the obvious cases at the point the user is looking
        // at the screen. The live re-read before the upload (see PublishAsync) is the
        // one that catches an update that lands between scheduling and running.
        // Preparing a deployment skips it: an environment busy with an update when a build
        // lands is ready again long before anyone approves, and the approval checks again.
        // A cached status that refuses may be stale - a new environment reads as Preparing
        // until the next refresh, long after it is up - so it is asked again before it
        // turns anyone away.
        if (checkEnvironmentStatus)
        {
            await ThrowIfEnvironmentRefusesAsync(rp.ProjectId, rp.ProjectEnvironmentId, rp.EnvName, rp.EnvFamily, rp.EnvStatus, ct);
        }

        var build = await _db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.Id == projectBuildId)
            .Select(b => new { b.Id, b.ProjectId, b.PipelineId, b.Status, b.GithubReleaseTag, b.StagedFromRepositoryId, StagedFromRepositoryUrl = b.StagedFromRepository!.Url, b.BcTarget, b.Branch, b.DefaultBranch })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("Build", "That build no longer exists.");

        // A preview build is a check: compiled against a Business Central version the
        // customers don't run yet, from manifests that still name the current one, so
        // it would install on today's environment while built for tomorrow's. Refused
        // here, the one place every deployment passes through - the dialog, an
        // approval, a prepared deployment and the agent's deploy_build alike. See
        // .design/object-explorer-project-builds.md, "Building against the next version".
        if (ProjectBuildTarget.IsPreview(build.BcTarget))
        {
            throw Validation("Build",
                "That is a preview build. It was compiled against an upcoming Business Central version to check for breaking changes, so it can't be deployed.");
        }

        // Which builds this pipeline may publish depends on where it draws its apps
        // from. A build pipeline's own runs, or - for a Release-sourced pipeline - a
        // build staged from one of the repository's GitHub releases: no pipeline of its
        // own, the tag it came from recorded on it, and staged from this pipeline's
        // repository, not another of the solution's (#1118) - the same row, or another
        // row naming the same GitHub repository (#1178). See
        // .design/github-integration-phase2.md (#632).
        var acceptable = build.ProjectId == rp.ProjectId
            && (rp.ArtifactSource == ReleaseArtifactSource.GithubRelease
                ? build.PipelineId is null && build.GithubReleaseTag is not null
                  && rp.GithubReleaseRepositoryId is not null
                  && (build.StagedFromRepositoryId == rp.GithubReleaseRepositoryId
                      || GitHubReleaseService.IsSameRepository(build.StagedFromRepositoryUrl, rp.GithubReleaseRepositoryUrl))
                : build.PipelineId == rp.BuildPipelineId);
        if (!acceptable)
        {
            throw Validation("Build", rp.ArtifactSource == ReleaseArtifactSource.GithubRelease
                ? "That build didn't come from one of this deployment pipeline's GitHub releases."
                : "That build isn't from this deployment pipeline's build pipeline.");
        }
        if (build.Status != ProjectBuildStatus.Ready)
        {
            throw Validation("Build", "Only a successful build can be deployed.");
        }

        // The branch rule: a test branch's build can't reach the environment by way of a
        // build pipeline whose branch was changed. Only a build pipeline's builds carry a
        // branch; a pipeline that installs GitHub releases has none to compare. See
        // .design/saas-delivery.md, "Which branch may reach an environment".
        var recordedDefaults = DeploymentBranchRule.SplitRecorded(build.DefaultBranch);
        if (rp.ArtifactSource == ReleaseArtifactSource.Build
            && rp.RestrictBranch
            && !DeploymentBranchRule.Allows(rp.AllowedBranch, build.Branch)
            && !DeploymentBranchRule.Allows(rp.AllowedBranch, build.Branch,
                recordedDefaults, await SolutionDefaultBranchesAsync(rp.ProjectId, ct)))
        {
            var built = DeploymentBranchRule.DescribeBuild(build.Branch, recordedDefaults);
            throw Validation("Build",
                $"Build #{build.Id} was built from {built}, but this deployment pipeline only deploys builds from "
                + $"{DeploymentBranchRule.Describe(rp.AllowedBranch)}. Deploy a build made from that branch, or edit this deployment pipeline to allow {DeploymentBranchRule.Describe(build.Branch)}.");
        }

        var artifacts = await _db.OeProjectBuildArtifacts.AsNoTracking()
            .Where(a => a.ProjectBuildId == build.Id)
            .OrderBy(a => a.Id)
            .Select(a => new ReleaseApp(a.AppName, a.AppVersion, a.AppId, a.CarriedFromBuildId != null))
            .ToListAsync(ct);
        if (artifacts.Count == 0)
        {
            throw Validation("Build", "That build has no deliverable apps to publish.");
        }
        // The build's own apps, before any shared extension goes in front of them: the
        // deferred-schedule rule below is about how many apps the build itself has.
        var ownCount = artifacts.Count;
        if (rp.InstallSharedExtensions && rp.ArtifactSource == ReleaseArtifactSource.Build)
        {
            artifacts.InsertRange(0, await SharedExtensionsToInstallAsync(build.Id, rp.ProjectEnvironmentId, ct));
        }

        // Business Central never installs an older version of an app over a newer one.
        // The environment's app list as last read says whether that would happen, so the
        // refusal comes now, in words, rather than from the upload hours later. The run
        // checks again against the live list before anything is sent.
        if (await OlderThanInstalledAsync(rp.ProjectEnvironmentId, artifacts, ct) is { } older)
        {
            throw Validation("Build",
                $"{older.App.AppName} {older.App.AppVersion} in build #{build.Id} is older than {older.Installed}, which is already installed in {rp.EnvName}. "
                + "Business Central won't replace an app with an older version. " + RaiseVersionAdvice
                + (rp.EnvKind == OeEnvironmentKind.OnPremises
                    ? $" If {rp.EnvName} has changed recently, wait for the gateway to read it again (it does every 15 minutes) and try again."
                    : $" If {rp.EnvName} has changed recently, refresh the environments on the solution's Business Central page and try again."));
        }

        // A deployment pipeline saved before the move to the App Management API stores the
        // old wording ("Current Version", "Force Sync"), which that API rejects outright.
        // Refuse here with something the user can act on rather than letting the upload
        // fail hours later inside the worker.
        // A pipeline set to the environment's delivery window sends Immediate: the
        // window decided the time, and Business Central installs on arrival.
        var wireSchedule = BcDeploymentSchedule.ToWire(rp.DeploymentSchedule);
        if (wireSchedule is null)
        {
            throw Validation("DeploymentSchedule",
                "This deployment pipeline's install timing is no longer a valid option. Open the deployment pipeline, choose when installs should run, and save it.");
        }
        // The person deploying chose to install this one right away rather than wait for
        // the update the pipeline names; the pipeline itself is unchanged.
        if (installRightAway && BcDeploymentSchedule.IsDeferred(wireSchedule))
        {
            wireSchedule = BcDeploymentSchedule.Immediate;
        }
        if (!BcSyncMode.IsValid(rp.SchemaSyncMode))
        {
            throw Validation("SchemaSyncMode",
                "This deployment pipeline's schema sync setting is no longer a valid option. Open the deployment pipeline, choose a schema sync setting, and save it.");
        }
        // On-premises, Force sync is the customer's to allow, in the gateway's settings, and
        // they can take it back after the pipeline was saved. Refused here so it is said
        // when the deployment is made; the gateway refuses it again whatever is sent.
        var onPremises = rp.EnvKind == OeEnvironmentKind.OnPremises;
        if (onPremises && BcSyncMode.Normalize(rp.SchemaSyncMode) == BcSyncMode.ForceSync
            && !await OnPremisesDeployFacts.AllowsForceSyncAsync(_db, rp.ProjectEnvironmentId, ct))
        {
            throw Validation("SchemaSyncMode", OnPremisesDeployFacts.ForceSyncRefusal(rp.EnvName)
                + " Open the deployment pipeline and choose Add.");
        }
        // The restart after an on-premises install reaches every tier of the database's
        // restart group; when other solutions' environments run there too, the customer's
        // settings must say that is allowed (#1368). Checked again before anything is sent.
        if (onPremises && await RestartGroupPlan.LoadAsync(_db, rp.ProjectEnvironmentId, ct) is { Refusal: { } sharedRefusal })
        {
            throw Validation("ProjectEnvironment", sharedRefusal);
        }
        // Every on-premises Business Central refuses an extension whose objects its licence
        // does not cover (#1370). Refused here, before anything is made or sent, naming each
        // object; checked again when the run claims it. A licence that could not be read is
        // not a refusal: the run's log says it was not checked.
        if (onPremises && await LicenceRangeCheck.ForDeploymentAsync(_db, rp.ProjectEnvironmentId, build.Id, _clock.GetUtcNow().UtcDateTime, ct,
                [.. artifacts.Where(a => a.SharedArtifactId is not null).Select(a => a.SharedArtifactId!.Value)])
                is { IsOutside: true } outsideLicence)
        {
            throw Validation("Build", outsideLicence.RefusalFor(build.Id));
        }
        // Only an environment that can hold an install for a later update takes those
        // timings; on-premises has only now and the delivery window.
        if (BcDeploymentSchedule.IsDeferred(wireSchedule) && !_targets.CapabilitiesFor(rp.EnvKind).DeferredSchedules)
        {
            throw Validation("DeploymentSchedule", WaitsForUpdateRefusal(rp.EnvName));
        }
        // Business Central decides the order it installs a window's queue in; our order
        // only decides the order things were uploaded. With one app that's harmless, with
        // several it can install a dependent before its dependency.
        if (ownCount > 1 && BcDeploymentSchedule.IsDeferred(wireSchedule))
        {
            throw Validation("DeploymentSchedule",
                $"This build has {ownCount} apps, and Business Central chooses the order it installs them in when they wait for a later update. "
                + "Choose to install it right away when you deploy it, or deploy the apps one at a time.");
        }
        // A shared extension the environment lacks has to go in before the build's apps,
        // and a later update can't promise that order, nor take an app it has never seen.
        if (artifacts.Count > ownCount && BcDeploymentSchedule.IsDeferred(wireSchedule))
        {
            var needed = string.Join(", ", artifacts.Take(artifacts.Count - ownCount).Select(a => $"{a.AppName} {a.AppVersion}"));
            throw Validation("DeploymentSchedule",
                $"{rp.EnvName} needs the shared extension {needed} installed first, which can't wait for a later update. "
                + "Choose to install it right away when you deploy it.");
        }

        return new ReleasePlan(
            rp.Id, rp.ProjectId, rp.EnvName, rp.EnvType, wireSchedule,
            BcDeploymentSchedule.IsOurDeliveryWindow(rp.DeploymentSchedule) && !installRightAway, rp.SchemaSyncMode,
            UpdateWindow.ResolveTimeZone(rp.TimeZone), rp.WindowStart, rp.WindowEnd, rp.WindowDays, build.Id, artifacts)
        {
            EnvironmentId = rp.ProjectEnvironmentId,
            OnPremises = onPremises,
        };
    }

    /// <summary>The log line, and the page's note, for an on-premises deployment whose service tiers were not restarted.</summary>
    public const string TiersNotRestartedLine =
        "Service tiers were not restarted. People who stay signed in keep running the previous version until each service tier is restarted.";

    /// <summary>
    /// The end of the delivery window a deployment runs in, when the window chose its
    /// time and it is running inside it: a gateway command queued now must not start
    /// after it. Null otherwise.
    /// </summary>
    private async Task<DateTime?> DeliveryWindowEndAsync(OeProjectDelivery delivery, CancellationToken ct)
    {
        if (!delivery.ScheduledByDeliveryWindow || delivery.ScheduledOutsideWindow) return null;
        var w = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == delivery.ReleasePipelineId)
            .Select(r => new
            {
                TimeZone = r.Project!.BcTimeZone,
                r.ProjectEnvironment!.UpdateWindowStart,
                r.ProjectEnvironment.UpdateWindowEnd,
            })
            .FirstOrDefaultAsync(ct);
        return w is null
            ? null
            : UpdateWindow.ClosingUtc(w.UpdateWindowStart, w.UpdateWindowEnd, UpdateWindow.ResolveTimeZone(w.TimeZone), _clock.GetUtcNow().UtcDateTime);
    }

    /// <summary>Why a deployment can't wait for a later update on an environment that can't hold one.</summary>
    internal static string WaitsForUpdateRefusal(string environmentName) =>
        $"{environmentName} can't hold an install for a later update. Set this deployment pipeline to install right away or in the delivery window.";

    /// <summary>What to do about an app older than the installed one, for both refusals.</summary>
    private const string RaiseVersionAdvice =
        "Raise the version in app.json, or turn on \"Add the build number to each app's version\" on the build pipeline, then deploy a new build.";

    /// <summary>
    /// A delivery's pending result rows, one per app in publish order. A shared extension's
    /// row records its app id up front, so the run can still match it against the
    /// environment if its build is deleted before then (#1871).
    /// </summary>
    private static IEnumerable<OeProjectDeliveryResult> NewResults(IReadOnlyList<ReleaseApp> apps, int orgId, DateTime now) =>
        apps.Select((a, i) => new OeProjectDeliveryResult
        {
            OrganizationId = orgId,
            Ordering = i,
            AppName = a.AppName,
            AppVersion = a.AppVersion,
            AppId = a.SharedArtifactId is not null ? a.AppId : null,
            SharedArtifactId = a.SharedArtifactId,
            IsSharedExtension = a.SharedArtifactId is not null,
            Status = ProjectDeliveryResultStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
        });

    /// <summary>
    /// Brings an approved proposal's rows in line with the plan worked out at approval. The
    /// shared extensions it installs first depend on the environment and the pipeline
    /// setting, and either may have changed since it was prepared (#1871). Nothing has run,
    /// so every row is still pending and is simply written again.
    /// </summary>
    private async Task RefreshProposalResultsAsync(int deliveryId, IReadOnlyList<ReleaseApp> apps, DateTime now, CancellationToken ct)
    {
        var rows = await _db.OeProjectDeliveryResults.AsNoTracking()
            .Where(r => r.ProjectDeliveryId == deliveryId)
            .OrderBy(r => r.Ordering)
            .Select(r => new { r.AppName, r.AppVersion, r.SharedArtifactId, r.Status })
            .ToListAsync(ct);
        var same = rows.Count == apps.Count
            && rows.Zip(apps).All(p => p.First.AppName == p.Second.AppName
                && p.First.AppVersion == p.Second.AppVersion
                && p.First.SharedArtifactId == p.Second.SharedArtifactId);
        if (same || rows.Any(r => r.Status != ProjectDeliveryResultStatus.Pending)) return;

        await _db.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == deliveryId).ExecuteDeleteAsync(ct);
        foreach (var result in NewResults(apps, RequireOrganizationId(), now))
        {
            result.ProjectDeliveryId = deliveryId;
            _db.OeProjectDeliveryResults.Add(result);
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>One app a deployment will install, in the build's order.</summary>
    /// <param name="Carried">Carried over unchanged from an earlier build (#1094): an installed newer version is left alone rather than refused.</param>
    /// <param name="SharedArtifactId">Set on a shared extension the build was compiled against (#1871): the artifact of its own build that is installed.</param>
    private sealed record ReleaseApp(string AppName, string AppVersion, string? AppId = null, bool Carried = false, int? SharedArtifactId = null);

    /// <summary>
    /// The shared extensions build <paramref name="buildId"/> was compiled against that the
    /// environment needs (#1871): those its app list, as last read, doesn't have at that
    /// version or newer. In the order the build took them, ahead of the build's own apps.
    /// One whose build has since been removed can't be sent and is left out; the run then
    /// fails on the build's own app the way it always has. Never anything newer than the
    /// build used: rolling a shared extension forward is its own job (#1874).
    /// </summary>
    private async Task<List<ReleaseApp>> SharedExtensionsToInstallAsync(int buildId, int environmentId, CancellationToken ct)
    {
        // Only what came from a shared extension: an app taken from another customer's
        // solution was never delivered with this one, and is not now.
        var used = await _db.OeProjectBuildDependencies.AsNoTracking()
            .Where(d => d.ProjectBuildId == buildId && d.SourceProject!.Kind == ProjectKind.SharedExtension)
            .OrderBy(d => d.Id)
            .Select(d => new
            {
                d.SourceArtifactId,
                d.AppId,
                d.AppName,
                d.AppVersion,
                // Deleted or made Private since the build: its package is no longer handed
                // to other solutions, the same rule the build itself applies.
                Withdrawn = d.SourceProject!.DeletedAt != null || d.SourceProject.Visibility == ProjectVisibility.Private,
            })
            .ToListAsync(ct);
        if (used.Count == 0) return [];

        var installed = await _db.OeEnvironmentApps.AsNoTracking()
            .Where(a => a.EnvironmentId == environmentId)
            .Select(a => new { a.AppId, a.Version })
            .ToListAsync(ct);
        var needed = new List<ReleaseApp>();
        foreach (var dependency in used)
        {
            var on = Guid.TryParse(dependency.AppId, out var id) ? installed.FirstOrDefault(a => a.AppId == id)?.Version : null;
            if (!string.IsNullOrWhiteSpace(on) && ProjectConnectionService.CompareVersions(on, dependency.AppVersion) >= 0) continue;
            // Needed, and there is nothing to install: say so now rather than let Business
            // Central refuse the build for a missing dependency later.
            if (dependency.Withdrawn)
            {
                throw Validation("Build",
                    $"This build needs the shared extension {dependency.AppName} {dependency.AppVersion}, and its solution has been deleted or made private, so it can't be installed from here. "
                    + "Install it on the environment another way, or ask the shared extension's owner, then deploy again.");
            }
            if (dependency.SourceArtifactId is not { } artifactId)
            {
                throw Validation("Build",
                    $"This build needs the shared extension {dependency.AppName} {dependency.AppVersion}, and the build it came from has been removed. "
                    + "Build the shared extension and this solution again, then deploy the new build.");
            }
            // Carried: like an app the build kept from an earlier one, it is left alone when
            // the environment turns out to have it at that version or newer by the time it runs.
            needed.Add(new ReleaseApp(dependency.AppName, dependency.AppVersion, dependency.AppId, Carried: true, artifactId));
        }
        return needed;
    }

    /// <summary>
    /// The first app of <paramref name="apps"/> that the environment's mirrored app list
    /// says is installed at a higher version, with that version; null when none is.
    /// An app with no id (an artifact retained before ids were stamped) can't be matched
    /// and is left to the run's live check.
    /// </summary>
    private async Task<(ReleaseApp App, string Installed)?> OlderThanInstalledAsync(
        int environmentId, IReadOnlyList<ReleaseApp> apps, CancellationToken ct)
    {
        var installed = await _db.OeEnvironmentApps.AsNoTracking()
            .Where(a => a.EnvironmentId == environmentId)
            .Select(a => new { a.AppId, a.Version })
            .ToListAsync(ct);
        foreach (var app in apps)
        {
            if (app.Carried || !Guid.TryParse(app.AppId, out var id)) continue;
            var on = installed.FirstOrDefault(a => a.AppId == id)?.Version;
            if (!string.IsNullOrWhiteSpace(on) && ProjectConnectionService.CompareVersions(on, app.AppVersion) > 0)
            {
                return (app, on);
            }
        }
        return null;
    }

    /// <summary>
    /// Each of the solution's repositories' default branch, as GitHub last reported it on a
    /// push. Empty unless every repository has reported exactly one, which leaves the branch
    /// rule comparing names as written: a repository that never reported could have another.
    /// </summary>
    private async Task<List<string>> SolutionDefaultBranchesAsync(int projectId, CancellationToken ct)
    {
        var repositories = await _db.OeProjectRepositories.AsNoTracking()
            .CountAsync(r => r.ProjectId == projectId, ct);
        var defaults = await _db.OeRepositoryBranchHeads.AsNoTracking()
            .Where(h => h.ProjectRepository!.ProjectId == projectId && h.IsDefaultBranch && h.DeletedAt == null)
            .Select(h => new { h.ProjectRepositoryId, h.Branch })
            .ToListAsync(ct);
        var perRepository = defaults.GroupBy(h => h.ProjectRepositoryId).ToList();
        if (repositories == 0 || perRepository.Count != repositories || perRepository.Any(g => g.Count() != 1))
        {
            return [];
        }
        return defaults.Select(h => h.Branch).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>A deployment checked and ready to be written: see <see cref="ResolveReleaseAsync"/>.</summary>
    private sealed record ReleasePlan(
        int Id, int ProjectId, string EnvName, string? EnvType, string WireSchedule, bool ByDeliveryWindow, string SchemaSyncMode,
        TimeZoneInfo Tz, TimeOnly? WindowStart, TimeOnly? WindowEnd, DeliveryDays WindowDays, int BuildId, List<ReleaseApp> Artifacts)
    {
        /// <summary>The target environment row.</summary>
        public int EnvironmentId { get; init; }

        /// <summary>The target is a linked on-premises service tier.</summary>
        public bool OnPremises { get; init; }

        /// <summary>True when a window is set and <paramref name="utc"/> falls outside it: the audited override.</summary>
        public bool IsOutsideWindow(DateTime utc) =>
            UpdateWindow.IsConfigured(WindowStart, WindowEnd) && !UpdateWindow.IsWithin(WindowStart, WindowEnd, Tz, utc, WindowDays);

        /// <summary>
        /// When the pipeline's own rule puts a deployment made at <paramref name="fromUtc"/>:
        /// the next opening of the delivery window for a pipeline set to it, else right
        /// away. This is what a prepared deployment is scheduled for, and what an approval
        /// schedules it for, so it runs the way the deploy dialog's prefill would have.
        /// </summary>
        public DateTime RuleTime(DateTime fromUtc) => ByDeliveryWindow
            ? UpdateWindow.NextOpeningUtc(WindowStart, WindowEnd, Tz, fromUtc, WindowDays)
            : fromUtc;
    }

    // ── Prepared deployments (#934) ──────────────────────────────────────────────

    /// <summary>The longest reason a person can give for dismissing a prepared deployment.</summary>
    public const int DismissReasonMaxLength = 500;

    /// <summary>
    /// Prepares a deployment of <paramref name="projectBuildId"/> through every deployment
    /// pipeline that draws from its build pipeline and has "Prepare a deployment when a new
    /// build succeeds" on: a <see cref="ProjectDeliveryStatus.Proposed"/> delivery with
    /// the build's apps and the time the pipeline's rule gives, and nothing sent. A
    /// proposal still waiting on an older build is replaced (dismissed, with the newer
    /// build recorded on it), so a pipeline never holds a queue of them. A pipeline
    /// the build can't be deployed through - its environment gone, its settings no longer
    /// valid - is skipped with a warning in the log, never an error: the build is fine.
    /// Called by the build worker under the build's own organisation once it is ready;
    /// needs no access check, because preparing sends nothing and approving checks.
    /// Pull-request builds and preview builds are never prepared. Returns the ids of the
    /// deployments it prepared, so the people who approve them can be told (#1036).
    /// </summary>
    /// <param name="deployedWithoutApproval">
    /// Pipelines that already deployed this build without approval
    /// (<see cref="DeployWithoutApprovalAsync"/>), so there is nothing left to prepare.
    /// </param>
    /// <param name="notDeployedReasons">
    /// Pipelines set to deploy without approval that could not, with why: their prepared
    /// deployment says so in its log, so the person approving it knows.
    /// </param>
    public async Task<List<int>> ProposeReleasesForBuildAsync(
        int projectBuildId,
        IReadOnlySet<int>? deployedWithoutApproval = null,
        IReadOnlyDictionary<int, string>? notDeployedReasons = null,
        CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        if (await PreparableBuildPipelineAsync(projectBuildId, ct) is not { } buildPipelineId)
        {
            return [];
        }
        // A pipeline disabled or deleted while this build compiled means stop: the build
        // stays ready, but nothing is offered for approval either (#1335).
        if (await BuildPipelineStoppedAsync(projectBuildId, ct))
        {
            _logger.LogInformation(
                "Not preparing deployments of build {BuildId}: build pipeline {PipelineId} was disabled or deleted while it ran.",
                projectBuildId, buildPipelineId);
            return [];
        }

        var pipelineIds = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.DeletedAt == null
                        && r.DisabledAt == null
                        && r.PrepareReleaseOnNewBuild
                        && r.ArtifactSource == ReleaseArtifactSource.Build
                        && r.BuildPipelineId == buildPipelineId)
            .OrderBy(r => r.Id)
            .Select(r => r.Id)
            .ToListAsync(ct);

        var prepared = new List<int>();
        foreach (var releasePipelineId in pipelineIds)
        {
            if (deployedWithoutApproval?.Contains(releasePipelineId) == true) continue;

            var waiting = await _db.OeProjectDeliveries.AsNoTracking()
                .Where(d => d.ReleasePipelineId == releasePipelineId && d.Status == ProjectDeliveryStatus.Proposed)
                .Select(d => new { d.Id, d.ProjectBuildId })
                .ToListAsync(ct);
            // The same build twice, or a newer one already waiting: nothing to do.
            if (waiting.Any(w => w.ProjectBuildId >= projectBuildId)) continue;

            ReleasePlan plan;
            try
            {
                plan = await ResolveReleaseAsync(releasePipelineId, projectBuildId, checkAccess: false, ct, checkEnvironmentStatus: false);
            }
            catch (PlanValidationException ex)
            {
                _logger.LogWarning(
                    "Not preparing a deployment of build {BuildId} through deployment pipeline {ReleasePipelineId}: {Reason}",
                    projectBuildId, releasePipelineId, string.Join(" ", ex.Errors.Values));
                continue;
            }

            await ReplaceWaitingProposalsAsync(waiting.Select(w => w.Id).ToList(), projectBuildId, ct);

            var opening = LogLine(DeliveryProposalLog.Prepared(projectBuildId));
            if (notDeployedReasons?.TryGetValue(releasePipelineId, out var why) == true)
            {
                opening += LogLine(DeliveryProposalLog.NotDeployedWithoutApproval(why));
            }
            var delivery = await WriteDeliveryAsync(orgId, plan, plan.RuleTime(_clock.GetUtcNow().UtcDateTime), forceSyncOnce: false, proposed: true, ct, opening);
            prepared.Add(delivery.Id);
            _logger.LogInformation(
                "Prepared delivery {DeliveryId}: build {BuildId} → deployment pipeline {ReleasePipelineId} ({Env}), waiting for approval; replaced {Replaced} older.",
                delivery.Id, projectBuildId, releasePipelineId, plan.EnvName, waiting.Count);
        }
        return prepared;
    }

    /// <summary>
    /// The build pipeline of <paramref name="projectBuildId"/> when the build is one a
    /// new-build deployment follows: a successful build of a build pipeline, not a
    /// pull-request or preview build. Null otherwise.
    /// </summary>
    /// <summary>True when the pipeline that built <paramref name="projectBuildId"/> is now disabled or deleted (#1335).</summary>
    private Task<bool> BuildPipelineStoppedAsync(int projectBuildId, CancellationToken ct) =>
        _db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.Id == projectBuildId)
            .AnyAsync(b => b.Pipeline == null || b.Pipeline.DeletedAt != null || b.Pipeline.DisabledAt != null, ct);

    private async Task<int?> PreparableBuildPipelineAsync(int projectBuildId, CancellationToken ct)
    {
        var build = await _db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.Id == projectBuildId)
            .Select(b => new { b.PipelineId, b.Status, b.Trigger, b.BcTarget })
            .FirstOrDefaultAsync(ct);
        return build is null
               || build.Status != ProjectBuildStatus.Ready
               || build.Trigger == ProjectBuildTrigger.PullRequest
               || ProjectBuildTarget.IsPreview(build.BcTarget)
            ? null
            : build.PipelineId;
    }

    /// <summary>
    /// Sets aside prepared deployments still waiting on an older build: dismissed, with
    /// the newer build recorded on them, and their approval requests settled.
    /// </summary>
    private async Task ReplaceWaitingProposalsAsync(IReadOnlyList<int> waitingIds, int newerBuildId, CancellationToken ct)
    {
        if (waitingIds.Count == 0) return;
        var replacedLine = LogLine(DeliveryProposalLog.Replaced(newerBuildId));
        var replacedReason = DeliveryProposalLog.ReplacedReason(newerBuildId);
        foreach (var id in waitingIds)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            await _db.OeProjectDeliveries
                .Where(d => d.Id == id && d.Status == ProjectDeliveryStatus.Proposed)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(d => d.Status, ProjectDeliveryStatus.Dismissed)
                    .SetProperty(d => d.DismissReason, replacedReason)
                    .SetProperty(d => d.ReplacedByProjectBuildId, newerBuildId)
                    .SetProperty(d => d.FinishedAt, now)
                    .SetProperty(d => d.DiagnosticsLog, d => (d.DiagnosticsLog ?? string.Empty) + replacedLine)
                    .SetProperty(d => d.UpdatedAt, now), ct);
            await MarkAppsNotSentAsync(id, $"Not sent: build #{newerBuildId} replaced this deployment.", ct);
        }
        // The newer build's request replaces theirs; the old one has nothing left to approve.
        await NotificationSubject.MarkDoneAsync(
            _db, waitingIds.Select(NotificationSubject.Delivery).ToList(), _clock.GetUtcNow().UtcDateTime, _logger, ct);
    }

    // ── Deploying to a sandbox without approval (#1096) ─────────────────────────────

    /// <summary>
    /// Sets aside this pipeline's deployments without approval of older builds that are
    /// still waiting for their time: <c>scheduled → dismissed</c> by compare-and-set, so
    /// one a worker already claimed runs on. Recorded as replaced by the newer build, the
    /// way a waiting proposal is.
    /// </summary>
    private async Task ReplaceWaitingDeploymentsWithoutApprovalAsync(int releasePipelineId, int newerBuildId, CancellationToken ct)
    {
        var ids = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ReleasePipelineId == releasePipelineId
                        && d.DeployedWithoutApproval
                        && d.Status == ProjectDeliveryStatus.Scheduled
                        && d.ProjectBuildId < newerBuildId)
            .Select(d => d.Id)
            .ToListAsync(ct);
        if (ids.Count == 0) return;
        var line = LogLine($"Replaced by build #{newerBuildId} before its time came.");
        var reason = DeliveryProposalLog.ReplacedReason(newerBuildId);
        foreach (var id in ids)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            var changed = await _db.OeProjectDeliveries
                .Where(d => d.Id == id && d.Status == ProjectDeliveryStatus.Scheduled)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(d => d.Status, ProjectDeliveryStatus.Dismissed)
                    .SetProperty(d => d.DismissReason, reason)
                    .SetProperty(d => d.ReplacedByProjectBuildId, newerBuildId)
                    .SetProperty(d => d.FinishedAt, now)
                    .SetProperty(d => d.DiagnosticsLog, d => (d.DiagnosticsLog ?? string.Empty) + line)
                    .SetProperty(d => d.UpdatedAt, now), ct);
            if (changed > 0)
            {
                await MarkAppsNotSentAsync(id, $"Not sent: build #{newerBuildId} replaced this deployment.", ct);
            }
        }
    }

    /// <summary>
    /// The deployment pipelines that deploy <paramref name="projectBuildId"/> without
    /// waiting for approval, each with the person it runs as (null once that account is
    /// gone). Same build rules as <see cref="ProposeReleasesForBuildAsync"/>. Whether the
    /// target is still a sandbox, and whether that person may still deploy, is decided by
    /// <see cref="DeployWithoutApprovalAsync"/> under their identity.
    /// </summary>
    public async Task<List<DeploymentWithoutApproval>> ListDeploymentsWithoutApprovalAsync(int projectBuildId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        if (await PreparableBuildPipelineAsync(projectBuildId, ct) is not { } buildPipelineId)
        {
            return [];
        }
        return await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.DeletedAt == null
                        && r.DisabledAt == null
                        && r.PrepareReleaseOnNewBuild
                        && r.DeployWithoutApproval
                        && r.ArtifactSource == ReleaseArtifactSource.Build
                        && r.BuildPipelineId == buildPipelineId)
            .OrderBy(r => r.Id)
            // A disabled account runs nothing, as with building on push: the build is
            // prepared for approval instead.
            .Select(r => new DeploymentWithoutApproval(r.Id,
                r.DeployWithoutApprovalByUser != null && r.DeployWithoutApprovalByUser.Status == UserStatus.Active
                    ? r.DeployWithoutApprovalByUserId
                    : null))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Deploys <paramref name="projectBuildId"/> through <paramref name="releasePipelineId"/>
    /// without waiting for approval, as the current user, who must be the person that
    /// turned the option on (the caller runs it under their identity). Refused unless the
    /// target environment is a sandbox right now, and with every check an approval makes:
    /// their access, the environment's state, the build and the pipeline's settings. Any
    /// waiting prepared deployment of an older build is replaced. Scheduled by the
    /// pipeline's rule, like an approval. Returns the new delivery's id, or null when this
    /// build already has one here. Throws <see cref="PlanValidationException"/> with the
    /// reason when it can't deploy, <see cref="ProjectAccessDeniedException"/> when the
    /// person may no longer deploy; the caller then prepares it for approval instead.
    /// </summary>
    public async Task<int?> DeployWithoutApprovalAsync(int releasePipelineId, int projectBuildId, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var rp = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId && r.DeletedAt == null)
            .Select(r => new
            {
                r.PrepareReleaseOnNewBuild,
                r.DeployWithoutApproval,
                r.DeployWithoutApprovalByUserId,
                r.DisabledAt,
                EnvName = r.ProjectEnvironment!.Name,
                EnvType = r.ProjectEnvironment.Type,
            })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("ReleasePipeline", "This deployment pipeline no longer exists.");
        // Once per build, and never behind a newer one: a build processed again, or an
        // older build finishing after a newer one, changes nothing. Checked before
        // anything that can refuse, so a refusal never turns into a second deployment
        // waiting for approval beside the one already made.
        if (await _db.OeProjectDeliveries.AsNoTracking()
                .AnyAsync(d => d.ReleasePipelineId == releasePipelineId
                               && d.ProjectBuildId >= projectBuildId
                               && d.Status != ProjectDeliveryStatus.Dismissed, ct))
        {
            return null;
        }

        if (rp.DisabledAt is not null)
        {
            throw Validation("ReleasePipeline", DisabledRefusal);
        }
        // The build pipeline too: disabling it is how a person stops a bad build going
        // out, and it may have happened while this build compiled (#1335). Nor is it
        // prepared for approval: ProposeReleasesForBuildAsync skips it for the same reason.
        if (await BuildPipelineStoppedAsync(projectBuildId, ct))
        {
            throw Validation("Build", BuildPipelineStoppedRefusal);
        }
        if (!rp.PrepareReleaseOnNewBuild || !rp.DeployWithoutApproval)
        {
            throw Validation("DeployWithoutApproval", "This deployment pipeline no longer deploys without approval.");
        }
        if (rp.DeployWithoutApprovalByUserId is null || rp.DeployWithoutApprovalByUserId != _orgContext.CurrentUserId)
        {
            throw new InvalidOperationException(
                $"Deployment pipeline {releasePipelineId} deploys without approval as user {rp.DeployWithoutApprovalByUserId}, not {_orgContext.CurrentUserId}.");
        }
        // Checked now, not only when the option was saved: an environment can change type.
        if (!BcEnvironmentTypes.IsSandbox(rp.EnvType))
        {
            throw Validation("DeployWithoutApproval",
                $"{rp.EnvName} is no longer a sandbox, so its deployments have to be approved.");
        }

        var plan = await ResolveReleaseAsync(releasePipelineId, projectBuildId, checkAccess: true, ct);

        var waiting = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ReleasePipelineId == releasePipelineId
                        && d.Status == ProjectDeliveryStatus.Proposed
                        && d.ProjectBuildId < projectBuildId)
            .Select(d => d.Id)
            .ToListAsync(ct);
        await ReplaceWaitingProposalsAsync(waiting, projectBuildId, ct);
        // An older build's unapproved deployment still waiting for its time (a delivery
        // window) is replaced too, so a day's builds don't all install when it opens.
        await ReplaceWaitingDeploymentsWithoutApprovalAsync(releasePipelineId, projectBuildId, ct);

        var now = _clock.GetUtcNow().UtcDateTime;
        var when = plan.RuleTime(now);
        var opening = LogLine(DeliveryProposalLog.DeployedWithoutApproval(projectBuildId, await CurrentUserNameAsync(ct)));
        var delivery = await WriteDeliveryAsync(orgId, plan, when, forceSyncOnce: false, proposed: false, ct, opening, withoutApproval: true);
        if (when <= delivery.CreatedAt)
        {
            Enqueue(new DeliveryJob(delivery.Id, AmbientOrganizationScope.OrganizationIdentity.FromContext(_orgContext, "capturing identity for a delivery")));
        }
        _logger.LogInformation(
            "Deploying build {BuildId} through deployment pipeline {ReleasePipelineId} ({Env}) without approval as delivery {DeliveryId}, for {ScheduledFor:o}.",
            projectBuildId, releasePipelineId, plan.EnvName, delivery.Id, when);
        return delivery.Id;
    }

    /// <summary>
    /// Approves a prepared deployment (atomic <c>proposed → scheduled</c>). From here it is
    /// an ordinary deployment: every check a hand-made one has is made again now, the
    /// pipeline's settings are snapshotted as they are now, the approver becomes the
    /// person it runs as, and it is scheduled by the pipeline's rule from now - the next
    /// opening of the delivery window, or right away. The Production acknowledgement is
    /// the page's, as it is for every deployment. Throws <see cref="PlanValidationException"/>
    /// when it is no longer waiting (replaced by a newer build, or dismissed) or can't be
    /// deployed, <see cref="ProjectAccessDeniedException"/> when not permitted.
    /// </summary>
    public async Task ApproveProposalAsync(int deliveryId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var proposal = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { d.ReleasePipelineId, d.ProjectBuildId, d.Status })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("Delivery", "That deployment no longer exists.");

        // Access first, so somebody who may not approve learns that rather than the state.
        // The environment's status waits until the step-up and the state have passed: when
        // the stored one refuses it is asked of Business Central, which spends the
        // customer's credential and writes the answer back.
        var plan = await ResolveReleaseAsync(proposal.ReleasePipelineId, proposal.ProjectBuildId, checkAccess: true, ct,
            checkEnvironmentStatus: false);
        // Approving spends the customer's Business Central credential as deploying does,
        // so it takes the same step-up rule rather than trusting the page's gate (#1127).
        await _tools.EnsureStepUpAsync(Domain.Tools.ToolKey.Releases, ct);
        if (proposal.Status != ProjectDeliveryStatus.Proposed)
        {
            throw Validation("Delivery", NoLongerWaiting);
        }
        var env = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == proposal.ReleasePipelineId)
            .Select(r => new { r.ProjectId, r.ProjectEnvironmentId, r.ProjectEnvironment!.Name, r.ProjectEnvironment.ApplicationFamily, r.ProjectEnvironment.Status })
            .FirstAsync(ct);
        await ThrowIfEnvironmentRefusesAsync(env.ProjectId, env.ProjectEnvironmentId, env.Name, env.ApplicationFamily, env.Status, ct);

        var now = _clock.GetUtcNow().UtcDateTime;
        var when = plan.RuleTime(now);
        var outsideWindow = plan.IsOutsideWindow(when);
        var line = LogLine(DeliveryProposalLog.Approved(await CurrentUserNameAsync(ct)));
        var userId = _orgContext.CurrentUserId;

        // The rows are rewritten before the status moves, in one transaction with the
        // delivery locked, so the scheduler can never claim it half rewritten and a second
        // approval waits rather than rewriting the same rows (#1871).
        var orgId = RequireOrganizationId();
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM oe_project_deliveries WHERE id = {deliveryId} AND organization_id = {orgId} FOR UPDATE", ct);
        if (!await _db.OeProjectDeliveries.AnyAsync(d => d.Id == deliveryId && d.Status == ProjectDeliveryStatus.Proposed, ct))
        {
            throw Validation("Delivery", NoLongerWaiting);
        }
        await RefreshProposalResultsAsync(deliveryId, plan.Artifacts, now, ct);
        var changed = await _db.OeProjectDeliveries
            .Where(d => d.Id == deliveryId && d.Status == ProjectDeliveryStatus.Proposed)
            .ExecuteUpdateAsync(u => u
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Scheduled)
                .SetProperty(d => d.TriggeredByUserId, userId)
                .SetProperty(d => d.EnvironmentName, plan.EnvName)
                .SetProperty(d => d.DeploymentSchedule, plan.WireSchedule)
                .SetProperty(d => d.ScheduledByDeliveryWindow, plan.ByDeliveryWindow)
                .SetProperty(d => d.SchemaSyncMode, plan.SchemaSyncMode)
                .SetProperty(d => d.ScheduledFor, when)
                .SetProperty(d => d.ScheduledOutsideWindow, outsideWindow)
                .SetProperty(d => d.DiagnosticsLog, d => (d.DiagnosticsLog ?? string.Empty) + line)
                .SetProperty(d => d.UpdatedAt, now), ct);
        if (changed == 0)
        {
            throw Validation("Delivery", NoLongerWaiting);
        }
        await tx.CommitAsync(ct);

        await NotificationSubject.MarkDoneAsync(_db, [NotificationSubject.Delivery(deliveryId)], now, _logger, ct);

        if (when <= now)
        {
            Enqueue(new DeliveryJob(deliveryId, AmbientOrganizationScope.OrganizationIdentity.FromContext(_orgContext, "capturing identity for a delivery")));
        }
        _logger.LogInformation("Approved prepared delivery {DeliveryId}, scheduled for {ScheduledFor:o}.", deliveryId, when);
    }

    /// <summary>
    /// Dismisses a prepared deployment (atomic <c>proposed → dismissed</c>), recording who
    /// did it (<see cref="OeProjectDelivery.CancelledByUserId"/>) and, when they gave one,
    /// why (<see cref="OeProjectDelivery.DismissReason"/>); the log gets a line too, for
    /// reading. Nothing was sent, so nothing needs undoing. Throws
    /// <see cref="PlanValidationException"/> when it is no longer waiting or the reason is
    /// too long, <see cref="ProjectAccessDeniedException"/> when not permitted.
    /// </summary>
    public async Task DismissProposalAsync(int deliveryId, string? reason, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var why = string.IsNullOrWhiteSpace(reason) ? null : OneLine(reason).Trim();
        if (why is { Length: > DismissReasonMaxLength })
        {
            throw Validation("Reason", $"Keep the reason to {DismissReasonMaxLength} characters or fewer.");
        }

        var owner = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { d.ProjectId, d.Status, OwnerId = d.ReleasePipeline!.Project!.CreatedByUserId })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("Delivery", "That deployment no longer exists.");
        await _access.EnsureCanManageAsync(owner.ProjectId, owner.OwnerId, ct);
        if (owner.Status != ProjectDeliveryStatus.Proposed)
        {
            throw Validation("Delivery", NoLongerWaiting);
        }

        var line = LogLine(DeliveryProposalLog.Dismissed(await CurrentUserNameAsync(ct), why));
        var userId = _orgContext.CurrentUserId;
        var now = _clock.GetUtcNow().UtcDateTime;
        var changed = await _db.OeProjectDeliveries
            .Where(d => d.Id == deliveryId && d.Status == ProjectDeliveryStatus.Proposed)
            .ExecuteUpdateAsync(u => u
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Dismissed)
                .SetProperty(d => d.CancelledByUserId, userId)
                .SetProperty(d => d.DismissReason, why)
                .SetProperty(d => d.FinishedAt, now)
                .SetProperty(d => d.DiagnosticsLog, d => (d.DiagnosticsLog ?? string.Empty) + line)
                .SetProperty(d => d.UpdatedAt, now), ct);
        if (changed == 0)
        {
            throw Validation("Delivery", NoLongerWaiting);
        }
        await MarkAppsNotSentAsync(deliveryId, "Not sent: the deployment was dismissed.", ct);
        await NotificationSubject.MarkDoneAsync(_db, [NotificationSubject.Delivery(deliveryId)], now, _logger, ct);
        _logger.LogInformation("Dismissed prepared delivery {DeliveryId}.", deliveryId);
    }

    /// <summary>
    /// A prepared deployment that was set aside never reaches its apps, so they stop reading
    /// "Pending" - which says they are still on their way - and say why instead.
    /// </summary>
    private async Task MarkAppsNotSentAsync(int deliveryId, string message, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        await _db.OeProjectDeliveryResults
            .Where(r => r.ProjectDeliveryId == deliveryId && r.Status == ProjectDeliveryResultStatus.Pending)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, ProjectDeliveryResultStatus.Skipped)
                .SetProperty(r => r.Message, message)
                .SetProperty(r => r.UpdatedAt, now), ct);
    }

    private const string NoLongerWaiting =
        "This deployment is no longer waiting for approval. A newer build may have replaced it, or someone else approved or dismissed it.";

    /// <summary>
    /// Cancels a <em>scheduled</em> delivery (atomic <c>scheduled → cancelled</c>). Access-gated.
    /// Throws <see cref="PlanValidationException"/> if it's already been claimed (the
    /// "cancellable until a worker picks it up" guarantee) or no longer exists.
    /// </summary>
    public async Task CancelDeliveryAsync(int deliveryId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var owner = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { d.ProjectId, OwnerId = d.ReleasePipeline!.Project!.CreatedByUserId })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("Delivery", "That delivery no longer exists.");
        await _access.EnsureCanManageAsync(owner.ProjectId, owner.OwnerId, ct);

        var now = _clock.GetUtcNow().UtcDateTime;
        var changed = await _db.OeProjectDeliveries
            .Where(d => d.Id == deliveryId && d.Status == ProjectDeliveryStatus.Scheduled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Cancelled)
                .SetProperty(d => d.CancelledByUserId, _orgContext.CurrentUserId)
                .SetProperty(d => d.FinishedAt, now)
                .SetProperty(d => d.UpdatedAt, now), ct);
        if (changed == 0)
        {
            throw Validation("Delivery", "This delivery has already started and can no longer be cancelled.");
        }
        _logger.LogInformation("Cancelled delivery {DeliveryId}.", deliveryId);
    }

    /// <summary>
    /// What the Reschedule dialog may offer for one waiting delivery - <em>scheduled</em>,
    /// or handed to Business Central and still held there: the environment's delivery
    /// window (when it has one), and whether the build can wait for Business Central's
    /// next minor or major update - it can't when it has several apps (Business Central
    /// picks the order) or an app the environment doesn't have yet (the API refuses those
    /// timings for a first install). Null when the delivery is gone or there is nothing
    /// waiting to move; <see cref="WhyNotReschedulableAsync"/> says which. Access-gated
    /// like the reschedule itself.
    /// </summary>
    public async Task<RescheduleOptions?> GetRescheduleOptionsAsync(int deliveryId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var info = await RescheduleInfoAsync(deliveryId, ct);
        if (info is null || info.Status is not (ProjectDeliveryStatus.Scheduled or ProjectDeliveryStatus.HandedOff)) return null;
        await _access.EnsureCanManageAsync(info.ProjectId, info.OwnerId, ct);
        if (info.Status == ProjectDeliveryStatus.HandedOff && (await HeldAppAsync(info, ct)).App is null) return null;

        var tz = UpdateWindow.ResolveTimeZone(info.TimeZone);
        var hasWindow = UpdateWindow.IsConfigured(info.WindowStart, info.WindowEnd);
        DateTime? nextOpening = hasWindow
            ? UpdateWindow.NextOpeningUtc(info.WindowStart, info.WindowEnd, tz, _clock.GetUtcNow().UtcDateTime, info.WindowDays)
            : null;
        var current = CurrentTiming(info.DeploymentSchedule, info.ScheduledByDeliveryWindow, info.ScheduledOutsideWindow, hasWindow);
        var update = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.Id == info.EnvironmentId)
            .Select(e => new { e.BcNextUpdateVersion, e.BcNextUpdateType, e.BcNextUpdateDate })
            .FirstOrDefaultAsync(ct);
        var syncMode = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId).Select(d => d.SchemaSyncMode).FirstOrDefaultAsync(ct);
        return new RescheduleOptions(
            deliveryId, info.ReleasePipelineId, info.EnvironmentName, info.ScheduledFor, current,
            info.TimeZone, info.WindowStart, info.WindowEnd, nextOpening,
            await WhyNotLaterUpdateAsync(info, ct))
        {
            WindowDays = info.WindowDays,
            BuildId = info.ProjectBuildId,
            NextUpdateVersion = update?.BcNextUpdateVersion,
            NextUpdateType = update?.BcNextUpdateType,
            NextUpdateDate = update?.BcNextUpdateDate,
            ForceSync = BcSyncMode.Normalize(syncMode) == BcSyncMode.ForceSync,
            HeldByBusinessCentral = info.Status == ProjectDeliveryStatus.HandedOff,
        };
    }

    /// <summary>
    /// Why <see cref="GetRescheduleOptionsAsync"/> came back empty for a delivery, in a
    /// sentence for the page.
    /// </summary>
    public async Task<string> WhyNotReschedulableAsync(int deliveryId, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var info = await RescheduleInfoAsync(deliveryId, ct);
        if (info is null) return "That deployment no longer exists.";
        await _access.EnsureCanViewAsync(info.ProjectId, ct);
        return info.Status switch
        {
            ProjectDeliveryStatus.HandedOff => (await HeldAppAsync(info, ct)).Why
                ?? "That deployment can be rescheduled now. Try again.",
            ProjectDeliveryStatus.Scheduled => "That deployment can be rescheduled now. Try again.",
            _ when ProjectDeliveryStatus.IsTerminal(info.Status) => "That deployment has finished or was cancelled, so there is nothing waiting to reschedule.",
            _ => "That deployment has already started, so it can no longer be rescheduled.",
        };
    }

    /// <summary>
    /// Moves a delivery that hasn't installed yet to another timing: right away, a picked
    /// time, the environment's next delivery window, or Business Central's next minor or
    /// major update. The last two change what is sent: the apps go up right away and
    /// Business Central installs them with that update, as a pipeline set to that timing
    /// would. Recomputes the outside-window audit flag. Access-gated and step-up-gated, as
    /// deploying is. Returns the id of the delivery that now carries the deployment.
    /// <para>
    /// A <em>scheduled</em> delivery is moved in place (atomic on <c>scheduled</c>) and
    /// queued at once when the new time is now or past. A delivery already
    /// <em>handed to Business Central</em> can't be moved there - the admin API can only
    /// cancel a held install - so it is replaced (#1097): a new delivery of the same build
    /// is written first, Business Central's copy is cancelled, and only then does the new
    /// one take the timing. If Business Central refuses the cancel, the new delivery is
    /// removed again and nothing has changed. The old delivery is marked cancelled, with
    /// a line in its log saying which deployment took its place.
    /// </para>
    /// Throws if the delivery has started, is gone, or the timing isn't possible for it.
    /// </summary>
    /// <param name="atUtc">The picked time for <see cref="RescheduleTiming.AtTime"/>; ignored otherwise.</param>
    public async Task<int> RescheduleDeliveryAsync(int deliveryId, RescheduleTiming timing, DateTime? atUtc = null, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var info = await RescheduleInfoAsync(deliveryId, ct)
            ?? throw Validation("Delivery", "That delivery no longer exists.");
        await _access.EnsureCanManageAsync(info.ProjectId, info.OwnerId, ct);
        // Rescheduling decides when the customer's Business Central credential is spent,
        // as deploying does, so it takes the same step-up rule.
        await _tools.EnsureStepUpAsync(Domain.Tools.ToolKey.Releases, ct);

        if (info.Status == ProjectDeliveryStatus.HandedOff)
        {
            return await MoveHeldDeliveryAsync(info, timing, atUtc, ct);
        }
        if (info.Status != ProjectDeliveryStatus.Scheduled)
        {
            throw Validation("Delivery", "This delivery has already started and can no longer be rescheduled.");
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        var t = await ResolveTimingAsync(info, timing, atUtc, now, ct);
        if (!await ApplyTimingAsync(deliveryId, t, now, ct))
        {
            throw Validation("Delivery", "This delivery has already started and can no longer be rescheduled.");
        }
        EnqueueIfDue(deliveryId, info, t.When, now);
        _logger.LogInformation("Rescheduled delivery {DeliveryId} to {Timing} ({Schedule}, {ScheduledFor:o}).",
            deliveryId, timing, t.Schedule, t.When);
        return deliveryId;
    }

    /// <summary>
    /// The pipeline deployments waiting to install on one environment, for its Scheduled
    /// installs card (#1097): every <c>scheduled</c> delivery whose pipeline targets it,
    /// soonest first, and the handed-off ones Business Central may still be holding, so the
    /// card can offer Reschedule beside the matching install Business Central lists. A
    /// held one is only a candidate (one app, the newest run of its pipeline to reach
    /// Business Central); the card shows it only when Business Central lists that version.
    /// </summary>
    public async Task<List<WaitingDeployment>> ListWaitingDeploymentsAsync(int projectId, int environmentId, CancellationToken ct = default)
    {
        await _access.EnsureCanViewAsync(projectId, ct);
        var envName = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.Id == environmentId && e.ProjectId == projectId)
            .Select(e => e.Name)
            .FirstOrDefaultAsync(ct);
        if (envName is null) return new List<WaitingDeployment>();

        // A delivery keeps the environment it was made for; the pipeline may have moved on since.
        // Only the newest run of a pipeline that reached Business Central can still be held
        // there, and handed-off runs pile up for good, so the older ones are left in SQL.
        var rows = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ProjectId == projectId
                && d.ReleasePipeline!.ProjectEnvironmentId == environmentId
                && d.EnvironmentName == envName
                && ((d.Status == ProjectDeliveryStatus.Scheduled && d.ReleasePipeline!.DeletedAt == null && d.ReleasePipeline.DisabledAt == null)
                    || (d.Status == ProjectDeliveryStatus.HandedOff
                        && !_db.OeProjectDeliveries.Any(o => o.ReleasePipelineId == d.ReleasePipelineId
                            && o.EnvironmentName == envName
                            && o.Status == ProjectDeliveryStatus.HandedOff
                            && o.Id > d.Id))))
            .Select(d => new
            {
                d.Id, d.ReleasePipelineId, PipelineName = d.ReleasePipeline!.Name, d.ProjectBuildId,
                d.Status, d.ScheduledFor, d.DeploymentSchedule,
                Held = d.Results
                    .Where(r => r.Status == ProjectDeliveryResultStatus.Scheduled)
                    .Select(r => new { r.AppId, r.AppVersion })
                    .ToList(),
            })
            .ToListAsync(ct);

        return rows
            .Where(r => r.Status == ProjectDeliveryStatus.Scheduled
                || (r.Held.Count == 1 && Guid.TryParse(r.Held[0].AppId, out _)))
            .Select(r => new WaitingDeployment(r.Id, r.ReleasePipelineId, r.PipelineName, r.ProjectBuildId,
                r.Status == ProjectDeliveryStatus.HandedOff, r.ScheduledFor, r.DeploymentSchedule,
                r.Status == ProjectDeliveryStatus.HandedOff ? Guid.Parse(r.Held[0].AppId!) : null,
                r.Status == ProjectDeliveryStatus.HandedOff ? r.Held[0].AppVersion : null))
            .OrderBy(r => r.HeldByBusinessCentral).ThenBy(r => r.ScheduledFor).ThenBy(r => r.DeliveryId)
            .ToList();
    }

    /// <summary>A timing worked out for one delivery: when we send, what we send, and the two window flags.</summary>
    private sealed record ResolvedTiming(DateTime When, string Schedule, bool ByWindow, bool OutsideWindow);

    /// <summary>
    /// Works <paramref name="timing"/> out for the delivery, refusing what can't be done:
    /// a picked time that has gone, a window the environment doesn't have, a Business
    /// Central update the build can't wait for.
    /// </summary>
    private async Task<ResolvedTiming> ResolveTimingAsync(
        RescheduleInfo info, RescheduleTiming timing, DateTime? atUtc, DateTime now, CancellationToken ct)
    {
        var tz = UpdateWindow.ResolveTimeZone(info.TimeZone);
        var hasWindow = UpdateWindow.IsConfigured(info.WindowStart, info.WindowEnd);

        DateTime when;
        var schedule = BcDeploymentSchedule.Immediate;
        var byWindow = false;
        switch (timing)
        {
            case RescheduleTiming.Now:
                when = now;
                break;
            case RescheduleTiming.AtTime:
                when = atUtc is { } at
                    ? DateTime.SpecifyKind(at, DateTimeKind.Utc)
                    : throw Validation("ScheduledFor", "Pick a date and time.");
                // A time that has gone would run it now without the "Now" choice's checks.
                if (when < now - ReschedulePastSlack)
                {
                    throw Validation("ScheduledFor", "Pick a time that hasn't happened yet, or choose Now to deploy right away.");
                }
                break;
            case RescheduleTiming.DeliveryWindow:
                if (!hasWindow)
                {
                    throw Validation("Timing",
                        $"{info.EnvironmentName} has no delivery window. Set one on the environment, or pick a time.");
                }
                when = UpdateWindow.NextOpeningUtc(info.WindowStart, info.WindowEnd, tz, now, info.WindowDays);
                byWindow = true;
                break;
            case RescheduleTiming.NextMinorUpdate:
            case RescheduleTiming.NextMajorUpdate:
                if (await WhyNotLaterUpdateAsync(info, ct) is { } why)
                {
                    throw Validation("Timing", why);
                }
                // Sent now; Business Central holds it until its update.
                when = now;
                schedule = timing == RescheduleTiming.NextMinorUpdate
                    ? BcDeploymentSchedule.NextMinorUpdate
                    : BcDeploymentSchedule.NextMajorUpdate;
                break;
            default:
                throw Validation("Timing", "Choose when the deployment should install.");
        }

        // Only our own time can be outside the delivery window: a later Business Central
        // update installs on Microsoft's schedule, not ours.
        var outsideWindow = schedule == BcDeploymentSchedule.Immediate
            && hasWindow
            && !UpdateWindow.IsWithin(info.WindowStart, info.WindowEnd, tz, when, info.WindowDays);
        return new ResolvedTiming(when, schedule, byWindow, outsideWindow);
    }

    /// <summary>
    /// Writes a timing onto a delivery still <c>scheduled</c>; false when it has started meanwhile.
    /// The person who set the new time is the one it then runs as, as with approving (#1125).
    /// </summary>
    private async Task<bool> ApplyTimingAsync(int deliveryId, ResolvedTiming t, DateTime now, CancellationToken ct)
    {
        var personId = _orgContext.CurrentUserId;
        return await _db.OeProjectDeliveries
            .Where(d => d.Id == deliveryId && d.Status == ProjectDeliveryStatus.Scheduled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.TriggeredByUserId, d => personId ?? d.TriggeredByUserId)
                .SetProperty(d => d.ScheduledFor, t.When)
                .SetProperty(d => d.DeploymentSchedule, t.Schedule)
                .SetProperty(d => d.ScheduledByDeliveryWindow, t.ByWindow)
                .SetProperty(d => d.ScheduledOutsideWindow, t.OutsideWindow)
                .SetProperty(d => d.UpdatedAt, now), ct) > 0;
    }

    private void EnqueueIfDue(int deliveryId, RescheduleInfo info, DateTime when, DateTime now)
    {
        if (when > now) return;
        Enqueue(new DeliveryJob(deliveryId,
            AmbientOrganizationScope.OrganizationIdentity.ForOrganization(
                info.OrganizationId, _orgContext.IsSystemOrganization, _orgContext.CurrentUserId ?? info.TriggeredByUserId)));
    }

    /// <summary>
    /// Replaces a delivery Business Central is holding for a later update with a new
    /// delivery of the same build on <paramref name="timing"/>. See
    /// <see cref="RescheduleDeliveryAsync"/> for the order and why.
    /// </summary>
    private async Task<int> MoveHeldDeliveryAsync(RescheduleInfo info, RescheduleTiming timing, DateTime? atUtc, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        // Only a target that holds installs hands a deployment off. The environment's kind
        // is read first, before anything is claimed or written, so a deployment on a kind
        // that cannot hold one (on-premises) is refused in words rather than half moved.
        var env = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.Id == info.EnvironmentId)
            .Select(e => new { e.Kind, e.ApplicationFamily })
            .FirstOrDefaultAsync(ct);
        var kind = env?.Kind ?? OeEnvironmentKind.Online;
        if (!_targets.CapabilitiesFor(kind).DeferredSchedules)
        {
            throw Validation("Delivery", WaitsForUpdateRefusal(info.EnvironmentName));
        }

        var t = await ResolveTimingAsync(info, timing, atUtc, now, ct);
        if (t.Schedule == BcDeploymentSchedule.Normalize(info.DeploymentSchedule))
        {
            throw Validation("Timing", "Business Central is already holding it for that update. Pick another time.");
        }

        var (app, notHeld) = await HeldAppAsync(info, ct);
        if (app is not { } held)
        {
            throw Validation("Delivery", notHeld!);
        }

        // Claimed first, so two people moving it at once can't both cancel and redeploy:
        // only one of them turns it from handed off to cancelled.
        var cancelledBy = _orgContext.CurrentUserId;
        if (!await SetHeldStatusAsync(info.DeliveryId, ProjectDeliveryStatus.HandedOff, ProjectDeliveryStatus.Cancelled, cancelledBy, now, CancellationToken.None))
        {
            throw Validation("Delivery", "Someone else has just moved or cancelled this deployment. Close this and check its status.");
        }

        int replacementId;
        try
        {
            // Written before Business Central's copy is cancelled, so a refusal here (the
            // build's branch, an app older than the environment's) leaves that copy alone.
            // Parked as waiting for approval until the move lands: if anything stops it
            // half way (a restart, a database error), a person decides rather than the
            // scheduler uploading the build a second time.
            replacementId = await CreateDeliveryAsync(
                info.ReleasePipelineId, info.ProjectBuildId, now.AddDays(1),
                forceSyncOnce: BcSyncMode.Normalize(info.SchemaSyncMode) == BcSyncMode.ForceSync, ct,
                parkedLog: LogLine($"Replaces deployment #{info.DeliveryId}, which Business Central was holding for a later update. Waiting for that copy to be cancelled."));
        }
        catch
        {
            await SetHeldStatusAsync(info.DeliveryId, ProjectDeliveryStatus.Cancelled, ProjectDeliveryStatus.HandedOff, null, null, CancellationToken.None);
            throw;
        }

        var schedule = BcDeploymentSchedule.Normalize(info.DeploymentSchedule) ?? info.DeploymentSchedule;
        IDeliveryTarget? connected = null;
        try
        {
            var target = _targets.Create(new DeliveryTargetEnvironment(
                info.ProjectId, info.EnvironmentName, kind, info.EnvironmentId, env?.ApplicationFamily));
            await target.ConnectAsync(ct);
            connected = target;
            await target.CancelHeldInstallAsync(held.AppId, held.Version, schedule, ct);
        }
        catch (Exception ex)
        {
            // A refusal means Business Central still has its copy. Anything else (a timeout,
            // the page closing) may have reached it or not, so ask it before deciding: with
            // its copy gone the move has to finish, or nothing would install at all.
            var stillHeld = ex is DeliveryTargetException || connected is null
                || await StillHeldAsync(connected, info.EnvironmentName, held) != false;
            if (stillHeld)
            {
                await _db.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == replacementId).ExecuteDeleteAsync(CancellationToken.None);
                await _db.OeProjectDeliveries.Where(d => d.Id == replacementId).ExecuteDeleteAsync(CancellationToken.None);
                await SetHeldStatusAsync(info.DeliveryId, ProjectDeliveryStatus.Cancelled, ProjectDeliveryStatus.HandedOff, null, null, CancellationToken.None);
                _panelCache.Invalidate(info.ProjectId, info.EnvironmentId);
                if (ex is not DeliveryTargetException bcEx) throw;
                _logger.LogWarning(bcEx, "Business Central refused to cancel the install held for delivery {DeliveryId}; nothing was moved.", info.DeliveryId);
                throw Validation("Delivery",
                    $"Business Central didn't cancel the copy it is holding, so nothing was changed. It may have installed it already: refresh {info.EnvironmentName} and check. ({bcEx.Message})");
            }
            _logger.LogWarning(ex, "Cancelling the install held for delivery {DeliveryId} failed, but Business Central no longer holds it; finishing the move.", info.DeliveryId);
        }
        _panelCache.Invalidate(info.ProjectId, info.EnvironmentId);

        // Business Central has dropped its copy, so from here the move has to land whatever
        // happens to the request: every write ignores its cancellation.
        var line = LogLine($"Moved: Business Central's copy was cancelled, and deployment #{replacementId} of the same build replaces this one.");
        await _db.OeProjectDeliveries
            .Where(d => d.Id == info.DeliveryId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.FinishedAt, now)
                .SetProperty(d => d.DiagnosticsLog, d => (d.DiagnosticsLog ?? string.Empty) + line), CancellationToken.None);
        await _db.OeProjectDeliveryResults
            .Where(r => r.Id == held.ResultId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ProjectDeliveryResultStatus.Skipped)
                .SetProperty(r => r.Message, $"Moved to deployment #{replacementId} before Business Central installed it.")
                .SetProperty(r => r.UpdatedAt, now), CancellationToken.None);

        var userId = _orgContext.CurrentUserId;
        var activated = await _db.OeProjectDeliveries
            .Where(d => d.Id == replacementId && d.Status == ProjectDeliveryStatus.Proposed)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Scheduled)
                .SetProperty(d => d.TriggeredByUserId, userId)
                .SetProperty(d => d.ScheduledFor, t.When)
                .SetProperty(d => d.DeploymentSchedule, t.Schedule)
                .SetProperty(d => d.ScheduledByDeliveryWindow, t.ByWindow)
                .SetProperty(d => d.ScheduledOutsideWindow, t.OutsideWindow)
                .SetProperty(d => d.UpdatedAt, now), CancellationToken.None) > 0;
        if (!activated)
        {
            // Only someone dismissing the replacement in the moment it existed gets here.
            // Business Central's copy is already gone, so the person has to know.
            _logger.LogWarning("Delivery {ReplacementId}, which replaces {DeliveryId}, was dismissed before it took its timing.", replacementId, info.DeliveryId);
            throw Validation("Delivery",
                $"Business Central's copy was cancelled, but the new deployment was dismissed while this ran, so nothing will install. Deploy the build to {info.EnvironmentName} again.");
        }
        EnqueueIfDue(replacementId, info, t.When, now);
        _logger.LogInformation(
            "Moved delivery {DeliveryId}, held by Business Central for {OldSchedule}, to delivery {ReplacementId} ({Timing}, {Schedule}, {ScheduledFor:o}).",
            info.DeliveryId, info.DeploymentSchedule, replacementId, timing, t.Schedule, t.When);
        return replacementId;
    }

    /// <summary>
    /// Turns a held delivery between handed off and cancelled; false when it wasn't in
    /// <paramref name="from"/>. Cancelling records who; turning it back clears that. The
    /// finish time is left for the move to set once it lands, so a move turned back keeps
    /// the time it was handed off.
    /// </summary>
    private async Task<bool> SetHeldStatusAsync(int deliveryId, string from, string to, int? byUserId, DateTime? at, CancellationToken ct)
    {
        var query = _db.OeProjectDeliveries.Where(d => d.Id == deliveryId && d.Status == from);
        var changed = to == ProjectDeliveryStatus.Cancelled
            ? await query.ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, to)
                .SetProperty(d => d.CancelledByUserId, byUserId)
                .SetProperty(d => d.UpdatedAt, at!.Value), ct)
            : await query.ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, to)
                .SetProperty(d => d.CancelledByUserId, (int?)null)
                .SetProperty(d => d.UpdatedAt, _clock.GetUtcNow().UtcDateTime), ct);
        return changed > 0;
    }

    /// <summary>
    /// Whether Business Central still lists the held version, after a cancel whose answer
    /// was lost. Null when it can't be asked either.
    /// </summary>
    private async Task<bool?> StillHeldAsync(IDeliveryTarget target, string environmentName, HeldApp held)
    {
        try
        {
            var waiting = await target.ListHeldInstallsAsync(CancellationToken.None);
            return waiting.Any(w => w.AppId == held.AppId
                && string.Equals(w.TargetAppVersion, held.Version, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't read Business Central's scheduled installs for {Environment} after a failed cancel.", environmentName);
            return null;
        }
    }

    /// <summary>How far in the past a picked time may be and still count as "now": the minute the person spent in the dialog.</summary>
    private static readonly TimeSpan ReschedulePastSlack = TimeSpan.FromMinutes(1);

    /// <summary>What a reschedule reads about a delivery, its pipeline and its environment.</summary>
    private sealed record RescheduleInfo(
        int DeliveryId, int OrganizationId, int? TriggeredByUserId, int ProjectId, int? OwnerId, int ReleasePipelineId,
        int ProjectBuildId, int EnvironmentId, string EnvironmentName, string Status, DateTime ScheduledFor,
        string DeploymentSchedule, bool ScheduledByDeliveryWindow, bool ScheduledOutsideWindow,
        string? TimeZone, TimeOnly? WindowStart, TimeOnly? WindowEnd, DeliveryDays WindowDays, string SchemaSyncMode);

    private async Task<RescheduleInfo?> RescheduleInfoAsync(int deliveryId, CancellationToken ct)
    {
        var d = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new
            {
                d.OrganizationId, d.TriggeredByUserId, d.ProjectId,
                OwnerId = d.ReleasePipeline!.Project!.CreatedByUserId,
                d.ReleasePipelineId, d.ProjectBuildId,
                PipelineEnvironmentId = d.ReleasePipeline.ProjectEnvironmentId,
                d.EnvironmentName, d.Status, d.ScheduledFor, d.DeploymentSchedule,
                d.ScheduledByDeliveryWindow, d.ScheduledOutsideWindow, d.SchemaSyncMode,
                TimeZone = d.ReleasePipeline.Project.BcTimeZone,
            })
            .FirstOrDefaultAsync(ct);
        if (d is null) return null;

        // The environment the delivery installs to is its snapshot name, as the run resolves
        // it - not whatever the pipeline was pointed at since.
        var env = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.ProjectId == d.ProjectId && e.Name == d.EnvironmentName)
            .Where(EnvironmentQueries.HoldsName)
            .OrderBy(e => e.Id == d.PipelineEnvironmentId ? 0 : 1)
            .Select(e => new { e.Id, e.UpdateWindowStart, e.UpdateWindowEnd, e.UpdateWindowDays })
            .FirstOrDefaultAsync(ct);

        return new RescheduleInfo(
            deliveryId, d.OrganizationId, d.TriggeredByUserId, d.ProjectId, d.OwnerId, d.ReleasePipelineId,
            d.ProjectBuildId, env?.Id ?? d.PipelineEnvironmentId, d.EnvironmentName, d.Status, d.ScheduledFor,
            d.DeploymentSchedule, d.ScheduledByDeliveryWindow, d.ScheduledOutsideWindow,
            d.TimeZone, env?.UpdateWindowStart, env?.UpdateWindowEnd, env?.UpdateWindowDays ?? DeliveryDays.Every, d.SchemaSyncMode);
    }

    /// <summary>The one app a handed-off delivery left with Business Central, as the move cancels it.</summary>
    private sealed record HeldApp(int ResultId, Guid AppId, string Version);

    /// <summary>
    /// The app Business Central is still holding for a handed-off delivery, or why there is
    /// none to move. <see cref="HeldInstalls"/> has the rules; the lists ask the same question.
    /// </summary>
    private async Task<(HeldApp? App, string? Why)> HeldAppAsync(RescheduleInfo info, CancellationToken ct)
    {
        const string goneWhy = "Business Central isn't holding this deployment any more: it has been installed or replaced by a later one.";
        var checks = await HeldInstalls.CheckAsync(_db, new[] { info.DeliveryId }, ct);
        if (!checks.TryGetValue(info.DeliveryId, out var check)) return (null, goneWhy);
        return check.Verdict switch
        {
            HeldInstalls.Verdict.Held => (new HeldApp(check.ResultId, check.AppId, check.AppVersion), null),
            HeldInstalls.Verdict.NotOneApp => (null, "This deployment can't be moved from here. Cancel it under Scheduled installs on the environment, then deploy the build again."),
            HeldInstalls.Verdict.PipelineMoved => (null, $"Its deployment pipeline no longer deploys to {info.EnvironmentName}. Cancel the install under Scheduled installs on {info.EnvironmentName}, then deploy the build again."),
            _ => (null, goneWhy),
        };
    }

    /// <summary>
    /// Why the build can't wait for Business Central's next minor or major update, or null
    /// when it can. The same two rules the deploy and the run apply: one app only, and only
    /// an app the environment already has (as its app list was last read; the run checks
    /// the live list again).
    /// </summary>
    private async Task<string?> WhyNotLaterUpdateAsync(RescheduleInfo info, CancellationToken ct)
    {
        // A shared extension going in ahead of the build has to be installed first, and a
        // later update can't promise that order (#1871); the same rule the deploy applies.
        var shared = await _db.OeProjectDeliveryResults.AsNoTracking()
            .Where(r => r.ProjectDeliveryId == info.DeliveryId && r.IsSharedExtension)
            .OrderBy(r => r.Ordering)
            .Select(r => r.AppName + " " + r.AppVersion)
            .ToListAsync(ct);
        if (shared.Count > 0)
        {
            return $"{info.EnvironmentName} needs the shared extension {string.Join(", ", shared)} installed first, which can't wait for a later update. Pick a time or the delivery window instead.";
        }
        var apps = await _db.OeProjectBuildArtifacts.AsNoTracking()
            .Where(a => a.ProjectBuildId == info.ProjectBuildId)
            .Select(a => new { a.AppName, a.AppId })
            .ToListAsync(ct);
        if (apps.Count > 1)
        {
            return $"This build has {apps.Count} apps, and Business Central chooses the order it installs them in when they wait for a later update. Pick a time or the delivery window instead.";
        }
        var installed = await _db.OeEnvironmentApps.AsNoTracking()
            .Where(a => a.EnvironmentId == info.EnvironmentId)
            .Select(a => new { a.AppId, a.Name })
            .ToListAsync(ct);
        // An artifact kept from before app ids were recorded is matched by name, as the run does.
        var missing = apps
            .Where(a => Guid.TryParse(a.AppId, out var id)
                ? installed.All(i => i.AppId != id)
                : installed.All(i => !string.Equals(i.Name, a.AppName, StringComparison.OrdinalIgnoreCase)))
            .Select(a => a.AppName)
            .ToList();
        return missing.Count > 0
            ? $"{string.Join(", ", missing)} isn't installed on {info.EnvironmentName} yet, and Business Central only waits for a later update with an app that's already there. Pick a time or the delivery window instead."
            : null;
    }

    /// <summary>The timing a scheduled delivery is on now, for the dialog's first choice.</summary>
    private static RescheduleTiming CurrentTiming(string schedule, bool byWindow, bool outsideWindow, bool hasWindow) =>
        BcDeploymentSchedule.Normalize(schedule) switch
        {
            BcDeploymentSchedule.NextMinorUpdate => RescheduleTiming.NextMinorUpdate,
            BcDeploymentSchedule.NextMajorUpdate => RescheduleTiming.NextMajorUpdate,
            _ when byWindow && !outsideWindow && hasWindow => RescheduleTiming.DeliveryWindow,
            _ => RescheduleTiming.AtTime,
        };

    /// <summary>
    /// Hands a due delivery to the worker without waiting (#1139). The row stays
    /// <c>scheduled</c>, so one that doesn't fit a full queue, or is already queued, is
    /// picked up by the scheduler's next sweep.
    /// </summary>
    private bool Enqueue(DeliveryJob job)
    {
        if (_queue.TryEnqueue(job)) return true;
        _logger.LogDebug("Delivery {DeliveryId} is already queued or the queue is full; the scheduler picks it up.", job.DeliveryId);
        return false;
    }

    // ── Scheduler sweep helpers (called per-org under an AmbientOrganizationScope) ──

    /// <summary>
    /// Enqueues every <c>scheduled</c> delivery in the current org whose time has come
    /// (<see cref="OeProjectDelivery.ScheduledFor"/> ≤ <paramref name="nowUtc"/>). Org-scoped
    /// via the query filter (the scheduler sets the ambient org). A row already queued, or one that
    /// doesn't fit a full queue, waits for the next sweep (#1139). Returns how many it queued.
    /// </summary>
    public async Task<int> EnqueueDueDeliveriesAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        await CancelStoppedPipelinesDeliveriesAsync(ct);
        var due = await _db.OeProjectDeliveries.AsNoTracking()
            // A deleted pipeline's deployments are cancelled with it (#1108); this is the backstop.
            .Where(d => d.Status == ProjectDeliveryStatus.Scheduled && d.ScheduledFor <= nowUtc
                        && d.ReleasePipeline!.DeletedAt == null && d.ReleasePipeline.DisabledAt == null
                        && d.Project!.DeletedAt == null)
            .OrderBy(d => d.ScheduledFor).ThenBy(d => d.Id)
            .Select(d => new { d.Id, d.OrganizationId, d.TriggeredByUserId })
            .ToListAsync(ct);

        return due.Count(d => Enqueue(new DeliveryJob(d.Id,
            AmbientOrganizationScope.OrganizationIdentity.ForOrganization(
                d.OrganizationId, _orgContext.IsSystemOrganization, d.TriggeredByUserId))));
    }

    /// <summary>
    /// Sets aside the deliveries still waiting on a stopped deployment pipeline: scheduled
    /// ones are cancelled and prepared ones dismissed, with their approval requests closed,
    /// when the pipeline is deleted (#1108) or disabled (#1131), or its solution is deleted
    /// (#1229). The delete or disable does
    /// this itself; this catches one made or prepared while it was committing, and those
    /// left behind by deletes from before it did. It writes through the same helper, so
    /// both leave the same record (#1179). Compare-and-set, like every cancel.
    /// </summary>
    private async Task CancelStoppedPipelinesDeliveriesAsync(CancellationToken ct)
    {
        var stopped = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => (d.Status == ProjectDeliveryStatus.Scheduled || d.Status == ProjectDeliveryStatus.Proposed)
                        && (d.ReleasePipeline!.DeletedAt != null || d.ReleasePipeline.DisabledAt != null
                            || d.Project!.DeletedAt != null))
            .Select(d => new
            {
                d.Id,
                d.Status,
                Reason = d.Project!.DeletedAt != null ? ReleasePipelineService.DeletedSolutionReason
                    : d.ReleasePipeline!.DeletedAt != null ? ReleasePipelineService.DeletedPipelineReason
                    : ReleasePipelineService.DisabledPipelineReason,
            })
            .ToListAsync(ct);
        if (stopped.Count == 0) return;

        var now = _clock.GetUtcNow().UtcDateTime;
        var dismissed = new List<int>();
        foreach (var group in stopped.GroupBy(d => (d.Status, d.Reason)))
        {
            var reason = group.Key.Reason;
            var moved = await ReleasePipelineService.SetAsideForStoppedPipelineAsync(
                _db, group.Select(d => d.Id).ToList(), group.Key.Status, reason, byUserId: null, now, ct);
            if (group.Key.Status == ProjectDeliveryStatus.Proposed) dismissed.AddRange(moved);
            foreach (var id in moved)
            {
                _logger.LogInformation("Set aside {Status} delivery {DeliveryId}: {Reason}.", group.Key.Status, id, reason);
            }
        }
        // Nobody can approve them any more, so their approval asks are done.
        await NotificationSubject.MarkDoneAsync(_db, dismissed.Select(NotificationSubject.Delivery).ToList(), now, _logger, ct);
    }

    /// <summary>
    /// Fails every delivery in the current org left in a non-terminal <em>in-progress</em>
    /// state (<c>claimed</c>/<c>uploading</c>/<c>installing</c>) and claimed before
    /// <paramref name="claimedBeforeUtc"/>, the time this process started — orphaned when
    /// the previous one died mid-publish. Called once per org by the scheduler after
    /// startup, when the worker may already be running a deployment claimed since; the
    /// cut-off keeps that one alone (#1114). The publish isn't safely resumable (partial
    /// uploads to BC), so these are failed, not retried. Returns the ids it failed, so the
    /// people behind them can be told (#1036). An on-premises deployment already handed to
    /// its gateway command is not one of them: the command carries on whatever happens to
    /// us, and <see cref="FollowGatewayDeliveriesAsync"/> goes on following it (#1367).
    /// </summary>
    public async Task<List<int>> FailInterruptedDeliveriesAsync(DateTime claimedBeforeUtc, CancellationToken ct = default) =>
        await FailInterruptedDeliveriesAsync(claimedBeforeUtc, afterRestore: false, ct);

    /// <summary>
    /// As above; with <paramref name="afterRestore"/> true the rows came back from a backup
    /// the SiteAdmin restored, rather than being left by a restart, and the failure says so (#1580).
    /// </summary>
    public async Task<List<int>> FailInterruptedDeliveriesAsync(DateTime claimedBeforeUtc, bool afterRestore, CancellationToken ct = default)
    {
        var orphans = await _db.OeProjectDeliveries
            .Where(d => (d.Status == ProjectDeliveryStatus.Claimed
                         || d.Status == ProjectDeliveryStatus.Uploading
                         || d.Status == ProjectDeliveryStatus.Installing)
                        && (d.ClaimedAt == null || d.ClaimedAt < claimedBeforeUtc)
                        // Handed to a gateway command: not orphaned, followed (#1367).
                        && !(d.Status == ProjectDeliveryStatus.Installing && d.GatewayCommandId != null))
            .Include(d => d.Results)
            .ToListAsync(ct);
        if (orphans.Count == 0) return [];

        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var d in orphans)
        {
            d.Status = ProjectDeliveryStatus.Failed;
            d.FailureMessage = afterRestore
                ? "The deployment was interrupted when the site was restored from a backup. Deploy the build again."
                : "The deployment was interrupted by a restart. Deploy the build again.";
            d.FinishedAt = now;
            d.UpdatedAt = now;
            SettleUnfinishedApps(d.Results, now);
        }
        await _db.SaveChangesAsync(ct);
        _logger.LogWarning("Failed {Count} delivery(ies) interrupted by a {Cause}.", orphans.Count, afterRestore ? "restore" : "restart");
        return orphans.Select(d => d.Id).ToList();
    }

    // ── Run (worker entry) ────────────────────────────────────────────────────

    /// <summary>How early the worker may take a delivery: enough for the scheduler's poll and clock drift, far less than any reschedule.</summary>
    private static readonly TimeSpan ClaimEarlySlack = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Claims the delivery (atomic <c>scheduled → claimed</c>) and runs the publish.
    /// Returns false if the row was already taken or cancelled, its pipeline was deleted, or
    /// it is not due yet - a job
    /// still waiting in the queue for a delivery that was since rescheduled to later must
    /// not run it; the scheduler queues it again when it is due - and true once this call
    /// ran it. All failures are recorded on the row; this method does not throw on a publish
    /// failure, nor when <paramref name="ct"/> stops it part-way: that failure is saved too
    /// and it returns true, so the caller can still tell the person behind it (#1179).
    ///
    /// <para>The run is the current user's (the worker enters the queued job's identity),
    /// and it only claims a delivery that still runs as that person. Rescheduling hands a
    /// deployment to whoever rescheduled it, but a job already waiting in the queue keeps
    /// the identity it was queued with, so such a job leaves the row for the scheduler's
    /// next sweep, which queues it as its new person (#1179).</para>
    /// </summary>
    public async Task<bool> RunDeliveryAsync(int deliveryId, CancellationToken ct = default)
    {
        // Several deployments run at once, but never two to one environment (#1139). One
        // that finds its environment busy stays scheduled for the next sweep.
        var target = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { d.ProjectId, d.EnvironmentName, d.ScheduledFor, d.Project!.BcTenantId })
            .FirstOrDefaultAsync(ct);
        if (target is null) return false;

        // ...and, within a solution, in the order they fell due, so an older build never
        // lands after a newer one. Asked before the gate as well as after, so a later
        // deployment steps aside without taking the gate from the earlier one it waits for.
        async Task<bool> EarlierOneWaitsAsync()
        {
            var dueBy = _clock.GetUtcNow().UtcDateTime + ClaimEarlySlack;
            return await _db.OeProjectDeliveries.AsNoTracking().AnyAsync(d =>
                d.ProjectId == target.ProjectId && d.EnvironmentName == target.EnvironmentName
                && d.Status == ProjectDeliveryStatus.Scheduled && d.ScheduledFor <= dueBy
                && d.ReleasePipeline!.DeletedAt == null && d.ReleasePipeline.DisabledAt == null
                && (d.ScheduledFor < target.ScheduledFor || (d.ScheduledFor == target.ScheduledFor && d.Id < deliveryId)), ct);
        }
        if (await EarlierOneWaitsAsync())
        {
            _logger.LogDebug("Delivery {DeliveryId} waits for an earlier deployment to {Env}.", deliveryId, target.EnvironmentName);
            return false;
        }
        // An on-premises deployment handed to its gateway command holds no worker, so the
        // in-process gate below doesn't see it; the row does, across a restart too (#1367).
        if (await _db.OeProjectDeliveries.AsNoTracking().AnyAsync(d =>
                d.Id != deliveryId && d.ProjectId == target.ProjectId && d.EnvironmentName == target.EnvironmentName
                && d.Status == ProjectDeliveryStatus.Installing && d.GatewayCommandId != null, ct))
        {
            _logger.LogDebug("Delivery {DeliveryId} waits: the gateway is still installing an earlier deployment to {Env}.", deliveryId, target.EnvironmentName);
            return false;
        }
        using var environment = _queue.TryEnterEnvironment(target.BcTenantId, target.ProjectId, target.EnvironmentName);
        if (environment is null)
        {
            _logger.LogDebug("Delivery {DeliveryId} waits: another deployment or a booked install to {Env} is running.", deliveryId, target.EnvironmentName);
            return false;
        }
        if (await EarlierOneWaitsAsync())
        {
            _logger.LogDebug("Delivery {DeliveryId} waits for an earlier deployment to {Env}.", deliveryId, target.EnvironmentName);
            return false;
        }

        if (await MovedPastClosedWindowAsync(deliveryId, ct))
        {
            return false;
        }

        var claimedAt = _clock.GetUtcNow().UtcDateTime;
        var claimBy = claimedAt + ClaimEarlySlack;
        var runAs = _orgContext.CurrentUserId;
        var claimed = await _db.OeProjectDeliveries
            .Where(d => d.Id == deliveryId && d.Status == ProjectDeliveryStatus.Scheduled && d.ScheduledFor <= claimBy
                        && d.ReleasePipeline!.DeletedAt == null && d.ReleasePipeline.DisabledAt == null
                        && d.Project!.DeletedAt == null
                        && d.TriggeredByUserId == runAs)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Claimed)
                .SetProperty(d => d.ClaimedAt, claimedAt)
                .SetProperty(d => d.UpdatedAt, claimedAt), ct);
        if (claimed == 0)
        {
            _logger.LogInformation("Delivery {DeliveryId} was already claimed, cancelled, moved to later, handed to someone else or its pipeline deleted or disabled; skipping.", deliveryId);
            return false;
        }

        var delivery = await _db.OeProjectDeliveries
            .Include(d => d.Results.OrderBy(r => r.Ordering))
            .FirstOrDefaultAsync(d => d.Id == deliveryId, ct);
        if (delivery is null)
        {
            _logger.LogWarning("Delivery {DeliveryId} vanished after being claimed.", deliveryId);
            return false;
        }

        // A deployment that was prepared and approved (#934) already carries those lines;
        // the run writes after them rather than over them.
        var log = new StringBuilder(delivery.DiagnosticsLog ?? string.Empty);
        try
        {
            if (await WhyTheSchedulerCannotDeployAsync(delivery, ct) is { } refusal)
            {
                await FailAsync(delivery, log, refusal, ct);
                return true;
            }
            await PublishAsync(delivery, log, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await AbandonHandOffAsync();
            // Saved and reported as a finished run, so the worker still tells the person
            // behind it: after the restart the row is already failed, and the startup check
            // that reports interrupted deployments passes over it (#1179).
            await FailAsync(delivery, log, "The deployment was interrupted because AL Workbench was shutting down. Deploy the build again.", ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delivery {DeliveryId} failed unexpectedly.", deliveryId);
            await AbandonHandOffAsync();
            await FailAsync(delivery, log, "The delivery failed unexpectedly. " + Short(ex.Message), ct);
        }
        return true;
    }

    /// <summary>
    /// A deployment runs as a person: the one who scheduled, approved or enabled it, or
    /// who last rescheduled it (the worker runs under that identity). It may wait hours for
    /// its time, so whether that person may still deploy to the solution is asked again
    /// when it starts: someone removed from the solution's team, or disabled, no longer
    /// deploys through a deployment they set up earlier (#1125). Null when they may, or
    /// when it runs as nobody.
    /// </summary>
    private async Task<string?> WhyTheSchedulerCannotDeployAsync(OeProjectDelivery delivery, CancellationToken ct)
    {
        if (_orgContext.CurrentUserId is not { } userId) return null;

        // Read from the user row: a run queued for later carries no site-admin flag.
        var person = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { Active = u.Status == UserStatus.Active, u.IsSiteAdmin })
            .FirstOrDefaultAsync(ct);
        if (person is { Active: true, IsSiteAdmin: true }) return null;
        var ownerId = await _db.OeProjects.AsNoTracking()
            .Where(p => p.Id == delivery.ProjectId)
            .Select(p => p.CreatedByUserId)
            .FirstOrDefaultAsync(ct);
        if (person is { Active: true } && await _access.CanManageAsync(delivery.ProjectId, ownerId, ct))
        {
            return null;
        }
        _logger.LogWarning(
            "Delivery {DeliveryId} refused: user {UserId} who scheduled it can no longer deploy to project {ProjectId}.",
            delivery.Id, userId, delivery.ProjectId);
        return SchedulerLostAccess;
    }

    internal const string SchedulerLostAccess =
        "The person who scheduled this deployment can no longer deploy to this solution, so it was not sent. Someone who can should deploy the build again.";

    /// <summary>
    /// A deployment the delivery window chose the time for runs in that window or not at
    /// all: when its turn comes after the window has closed (deployments to one environment
    /// run one at a time, and Business Central can be slow), it is moved to the window's next opening
    /// rather than installed while people are working (#1124). One a person deliberately
    /// placed outside the window (<see cref="OeProjectDelivery.ScheduledOutsideWindow"/>)
    /// runs when they said. Compare-and-set on the time it was read with, so a reschedule
    /// in between wins. True when it was moved.
    /// </summary>
    private async Task<bool> MovedPastClosedWindowAsync(int deliveryId, CancellationToken ct)
    {
        var d = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId && d.Status == ProjectDeliveryStatus.Scheduled
                        && d.ScheduledByDeliveryWindow && !d.ScheduledOutsideWindow
                        && d.ReleasePipeline!.DeletedAt == null && d.ReleasePipeline.DisabledAt == null)
            .Select(d => new
            {
                d.ProjectId, d.EnvironmentName, d.ScheduledFor,
                PipelineEnvironmentId = d.ReleasePipeline!.ProjectEnvironmentId,
                TimeZone = d.ReleasePipeline.Project!.BcTimeZone,
            })
            .FirstOrDefaultAsync(ct);
        if (d is null) return false;

        // The environment it installs to is its snapshot name, the pipeline's own first.
        var window = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.ProjectId == d.ProjectId && e.Name == d.EnvironmentName)
            .Where(EnvironmentQueries.HoldsName)
            .OrderBy(e => e.Id == d.PipelineEnvironmentId ? 0 : 1)
            .Select(e => new { e.UpdateWindowStart, e.UpdateWindowEnd, e.UpdateWindowDays })
            .FirstOrDefaultAsync(ct);
        if (window is null || !UpdateWindow.IsConfigured(window.UpdateWindowStart, window.UpdateWindowEnd)) return false;

        // Judged at the time it would start: the claim may take it a moment early.
        var now = _clock.GetUtcNow().UtcDateTime;
        var startsAt = d.ScheduledFor > now ? d.ScheduledFor : now;
        var tz = UpdateWindow.ResolveTimeZone(d.TimeZone);
        if (UpdateWindow.IsWithin(window.UpdateWindowStart, window.UpdateWindowEnd, tz, startsAt, window.UpdateWindowDays)) return false;

        var next = UpdateWindow.NextOpeningUtc(window.UpdateWindowStart, window.UpdateWindowEnd, tz, startsAt, window.UpdateWindowDays);
        // In the window's own time zone, the way the environment page shows the window.
        var nextLocal = TimeZoneInfo.ConvertTimeFromUtc(next, tz);
        var line = LogLine(string.Create(CultureInfo.InvariantCulture,
            $"The delivery window had closed before this deployment's turn came, so it was moved to the window's next opening, {nextLocal:yyyy-MM-dd} at {UpdateWindow.Clock(TimeOnly.FromDateTime(nextLocal))} ({tz.Id})."));
        var moved = await _db.OeProjectDeliveries
            .Where(x => x.Id == deliveryId && x.Status == ProjectDeliveryStatus.Scheduled && x.ScheduledFor == d.ScheduledFor)
            .ExecuteUpdateAsync(u => u
                .SetProperty(x => x.ScheduledFor, next)
                .SetProperty(x => x.DiagnosticsLog, x => (x.DiagnosticsLog ?? string.Empty) + line)
                .SetProperty(x => x.UpdatedAt, now), ct);
        if (moved > 0)
        {
            _logger.LogInformation(
                "Delivery {DeliveryId} came up after its delivery window closed; moved to {NextOpening}.", deliveryId, next);
        }
        return moved > 0;
    }

    /// <summary>One app a delivery sends, as its artifact knows it; <c>Shared</c> for a shared extension (#1871).</summary>
    private sealed record DeliveryArtifact(int Id, string FileName, string? AppId, int? CarriedFromBuildId, long SizeBytes, bool Shared);

    /// <summary>
    /// The artifact behind each of a delivery's result rows, in the rows' order. The build's
    /// own apps take its artifacts by position, ordered by id, as they were when the delivery
    /// was made (that id order is the build's dependency order); a shared extension's row
    /// (#1871) names its own artifact. Null where the artifact is gone: a shared extension
    /// whose build was removed, or a build whose deliverables changed.
    /// </summary>
    private async Task<List<DeliveryArtifact?>> DeliveryArtifactsAsync(
        int buildId, IReadOnlyList<OeProjectDeliveryResult> orderedRows, CancellationToken ct)
    {
        var own = await _db.OeProjectBuildArtifacts.AsNoTracking()
            .Where(a => a.ProjectBuildId == buildId)
            .OrderBy(a => a.Id)
            .Select(a => new DeliveryArtifact(a.Id, a.FileName, a.AppId, a.CarriedFromBuildId, a.SizeBytes, false))
            .ToListAsync(ct);
        var sharedIds = orderedRows.Where(r => r.SharedArtifactId is not null).Select(r => r.SharedArtifactId!.Value).ToList();
        var shared = sharedIds.Count == 0
            ? new Dictionary<int, DeliveryArtifact>()
            : await _db.OeProjectBuildArtifacts.AsNoTracking()
                .Where(a => sharedIds.Contains(a.Id))
                .Select(a => new DeliveryArtifact(a.Id, a.FileName, a.AppId, a.CarriedFromBuildId, a.SizeBytes, true))
                .ToDictionaryAsync(a => a.Id, ct);

        var result = new List<DeliveryArtifact?>(orderedRows.Count);
        var next = 0;
        foreach (var row in orderedRows)
        {
            if (row.IsSharedExtension)
            {
                result.Add(row.SharedArtifactId is { } id ? shared.GetValueOrDefault(id) : null);
                continue;
            }
            result.Add(next < own.Count ? own[next] : null);
            next++;
        }
        return result;
    }

    /// <summary>
    /// Reads the environment's installed apps once, then uploads each app in stored
    /// (dependency) order. An immediate install is polled to a terminal state; a deferred
    /// one is handed to Business Central and the delivery ends at
    /// <see cref="ProjectDeliveryStatus.HandedOff"/>.
    /// </summary>
    private async Task PublishAsync(OeProjectDelivery delivery, StringBuilder log, CancellationToken ct)
    {
        // The environment this delivery installs to, by its snapshot name: it picks the
        // target (#1374), and its type as last read stands in when the live read fails.
        var env = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.ProjectId == delivery.ProjectId && e.Name == delivery.EnvironmentName)
            .Where(EnvironmentQueries.HoldsName)
            .Select(e => new CachedEnvironment(e.Id, e.ApplicationFamily, e.Type, e.Kind))
            .FirstOrDefaultAsync(ct);
        var kind = env?.Kind ?? OeEnvironmentKind.Online;
        // The claim-time half of the refusal in ResolveReleaseAsync.
        if (_targets.Unavailable(kind, delivery.EnvironmentName) is { } unavailable)
        {
            Append(log, unavailable);
            await FailAsync(delivery, log, unavailable, ct);
            return;
        }

        var target = _targets.Create(new DeliveryTargetEnvironment(
            delivery.ProjectId, delivery.EnvironmentName, kind, env?.Id, env?.ApplicationFamily));
        try
        {
            await target.ConnectAsync(ct);
        }
        catch (DeliveryTargetException ex)
        {
            await FailAsync(delivery, log, ex.Message, ct);
            return;
        }

        // The claim-time half of the timing check in ResolveReleaseAsync.
        if (BcDeploymentSchedule.IsDeferred(delivery.DeploymentSchedule) && !target.Capabilities.DeferredSchedules)
        {
            var cannotWait = WaitsForUpdateRefusal(delivery.EnvironmentName);
            Append(log, cannotWait);
            await FailAsync(delivery, log, cannotWait, ct);
            return;
        }

        // The environment was fine when this delivery was scheduled; hours may have
        // passed. Re-read it live before the first byte goes up — a platform update that
        // landed in between is exactly what this catches.
        if (await EnvironmentBlockedAsync(delivery, target, env, ct) is { } blocked)
        {
            Append(log, blocked);
            await FailAsync(delivery, log, blocked, ct);
            return;
        }

        // The claim-time half of the licence check in ResolveReleaseAsync (#1370): the
        // customer's licence may have changed since the deployment was made. Before any
        // command is queued, so a refusal sends nothing.
        if (kind == OeEnvironmentKind.OnPremises && env is not null
            && await LicenceRangeCheck.ForDeploymentAsync(_db, env.Id, delivery.ProjectBuildId, _clock.GetUtcNow().UtcDateTime, ct,
                [.. delivery.Results.Where(r => r.SharedArtifactId is not null).Select(r => r.SharedArtifactId!.Value)]) is { } licence)
        {
            if (licence.IsOutside)
            {
                await FailAsync(delivery, log, licence.RefusalFor(delivery.ProjectBuildId), ct);
                return;
            }
            Append(log, licence.Summary);
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        delivery.Status = ProjectDeliveryStatus.Uploading;
        delivery.StartedAt = now;
        delivery.UpdatedAt = now;
        var onPremises = kind == OeEnvironmentKind.OnPremises;
        Append(log, onPremises
            ? $"Publishing {delivery.Results.Count} app(s) to {delivery.EnvironmentName} through the gateway."
            : $"Publishing {delivery.Results.Count} app(s) to {delivery.EnvironmentName}.");
        if (BcSyncMode.Normalize(delivery.SchemaSyncMode) == BcSyncMode.ForceSync)
        {
            // Said once, up front: a reader of the log after a dropped column needs to see
            // it was asked for, and whether the pipeline asks for it every time (#931).
            var pipelineMode = await _db.OeReleasePipelines.AsNoTracking()
                .Where(r => r.Id == delivery.ReleasePipelineId)
                .Select(r => r.SchemaSyncMode)
                .FirstOrDefaultAsync(ct);
            Append(log, BcSyncMode.Normalize(pipelineMode) == BcSyncMode.ForceSync
                ? "Schema sync: Force sync."
                : "Schema sync: Force sync, this deployment only.");
        }
        delivery.DiagnosticsLog = log.ToString();
        await _db.SaveChangesAsync(ct);

        // The ordered artifacts line up 1:1 with the ordered result rows (see
        // DeliveryArtifactsAsync). Load each blob only when it's that app's turn, so we
        // never hold every .app in memory at once.
        var artifacts = await DeliveryArtifactsAsync(delivery.ProjectBuildId, delivery.Results.OrderBy(r => r.Ordering).ToList(), ct);
        bool Has(int i) => i < artifacts.Count && artifacts[i] is not null;
        // An app the build carried over unchanged from an earlier build (#1094), or a shared
        // extension it was compiled against (#1871). Where the environment already has it,
        // or something newer from another pipeline, or has it waiting for an update, it is
        // left alone: nothing about it changed in this build.
        bool Carried(int i) => Has(i) && (artifacts[i]!.CarriedFromBuildId is not null || artifacts[i]!.Shared);

        // One read of what's already installed. The API only accepts a deferred schedule
        // for an app it already knows, so a first-time upload has to be caught before
        // it's sent — a 400 from BC wouldn't say which rule it broke.
        IReadOnlyList<BcInstalledApp> installed;
        try
        {
            installed = await target.ListInstalledAppsAsync(ct);
        }
        catch (DeliveryTargetException ex)
        {
            await FailAsync(delivery, log, $"Couldn't read the apps installed on {delivery.EnvironmentName}. " + Short(ex.Message), ct);
            return;
        }

        // Each result's app id as the build's artifact knows it (results and artifacts
        // line up by position). Business Central keys everything on the id: two apps can
        // share a name across publishers, and a renamed app keeps its id. The name is
        // only the fallback for an artifact written before the id was stamped on it.
        var ordered = delivery.Results.OrderBy(r => r.Ordering).ToList();
        var appIds = ordered
            .Select((r, i) => Has(i) && Guid.TryParse(artifacts[i]!.AppId, out var parsed) ? parsed
                // A shared extension's row carries its own id, for when its build has gone (#1871).
                : r.IsSharedExtension && Guid.TryParse(r.AppId, out var own) ? own
                : (Guid?)null)
            .ToList();
        BcInstalledApp? InstalledMatch(int i) => appIds[i] is { } id
            ? installed.FirstOrDefault(a => a.AppId == id)
            : installed.FirstOrDefault(a => string.Equals(a.Name, ordered[i].AppName, StringComparison.OrdinalIgnoreCase));

        // What each app is moving from, while the answer is at hand: the page reads it
        // back as "2.2.0.104 to 2.3.0.118", and after a failure it is the version the
        // environment was left on.
        for (var i = 0; i < ordered.Count; i++)
        {
            var match = InstalledMatch(i);
            ordered[i].PreviousVersion = string.IsNullOrWhiteSpace(match?.Version) ? null : match.Version;
        }

        // "Next minor/major update" is an instruction to bump an app that's already
        // there. Business Central refuses it for an app it has never seen, so a
        // first-time deployment has to go in right away.
        if (BcDeploymentSchedule.IsDeferred(delivery.DeploymentSchedule))
        {
            // A shared extension the environment still needs has to go in before the
            // build's apps, which a later update can't promise (#1871). One the environment
            // already has at that version or newer is skipped below and is no obstacle.
            var neededShared = ordered
                .Where((r, i) => r.IsSharedExtension
                    && !(InstalledMatch(i)?.Version is { Length: > 0 } on && ProjectConnectionService.CompareVersions(on, r.AppVersion) >= 0))
                .Select(r => $"{r.AppName} {r.AppVersion}")
                .ToList();
            if (neededShared.Count > 0)
            {
                await FailAsync(delivery, log,
                    $"{delivery.EnvironmentName} needs the shared extension {string.Join(", ", neededShared)} installed first, which can't wait for a later update. "
                    + "Deploy it again and choose to install it right away.", ct);
                return;
            }
        }
        if (BcDeploymentSchedule.RequiresInstalledApp(delivery.DeploymentSchedule))
        {
            var missing = ordered
                .Where((r, i) => InstalledMatch(i) is null)
                .Select(r => r.AppName)
                .ToList();
            if (missing.Count > 0)
            {
                await FailAsync(delivery, log,
                    $"{string.Join(", ", missing)} isn't installed on {delivery.EnvironmentName} yet, and Business Central only accepts "
                    + "\"next minor update\" or \"next major update\" for an app that's already there. Deploy it again and choose to install it right away.", ct);
                return;
            }
        }

        // Business Central never replaces an app with an older version. Caught when the
        // deployment was made if the environment's app list said so; this is the live list,
        // which also catches an install that happened since. Checked for every app before
        // the first upload, so a refusal never leaves the build half installed.
        for (var i = 0; i < ordered.Count; i++)
        {
            // Matched on the app id only: a name could be another publisher's app.
            if (appIds[i] is null || Carried(i)
                || InstalledMatch(i)?.Version is not { Length: > 0 } newerOn
                || ProjectConnectionService.CompareVersions(newerOn, ordered[i].AppVersion) <= 0)
            {
                continue;
            }
            var olderRefusal = $"{ordered[i].AppName} {ordered[i].AppVersion} is older than {newerOn}, which is already installed in {delivery.EnvironmentName}. "
                + "Business Central won't replace an app with an older version. " + RaiseVersionAdvice;
            ordered[i].Status = ProjectDeliveryResultStatus.Failed;
            ordered[i].FinishedAt = _clock.GetUtcNow().UtcDateTime;
            ordered[i].UpdatedAt = ordered[i].FinishedAt!.Value;
            ordered[i].Message = olderRefusal;
            await FailAsync(delivery, log, olderRefusal, ct);
            return;
        }

        // Business Central holds one version of an app per schedule, and answers a second
        // upload of a version it is already holding with a bare 400. Read what is waiting
        // once, so that case can be refused below with a sentence that says what to do.
        IReadOnlyList<BcScheduledPteOperation> waiting = [];
        if (BcDeploymentSchedule.IsDeferred(delivery.DeploymentSchedule))
        {
            try
            {
                waiting = await target.ListHeldInstallsAsync(ct);
            }
            catch (DeliveryTargetException ex)
            {
                // Not a reason to stop: this read only buys a clearer message, and the
                // upload itself reports a real conflict.
                Append(log, $"Couldn't read the installs already waiting on {delivery.EnvironmentName}; going ahead. " + Short(ex.Message));
            }
        }

        // Each app as the target is handed it. The content is loaded only when a target
        // asks for it, one app at a time.
        DeliveryPackage PackageFor(int i)
        {
            var artifact = artifacts[i]!;
            var artifactId = artifact.Id;
            return new DeliveryPackage(
                artifactId, artifact.FileName, appIds[i], ordered[i].AppName, ordered[i].AppVersion, artifact.SizeBytes,
                token => _db.OeProjectBuildArtifacts.AsNoTracking()
                    .Where(a => a.Id == artifactId)
                    .Select(a => a.Content)
                    .FirstAsync(token));
        }

        // Whether app i is left alone without asking the environment: it is already on
        // this version, or carried over unchanged with something newer installed. The loop
        // below says so on the app; this is the same rule, asked up front.
        bool LeftAlone(int i) =>
            (InstalledMatch(i)?.Version is { Length: > 0 } on && string.Equals(on, ordered[i].AppVersion, StringComparison.OrdinalIgnoreCase))
            || (Carried(i) && InstalledMatch(i)?.Version is { Length: > 0 } newer
                && ProjectConnectionService.CompareVersions(newer, ordered[i].AppVersion) > 0)
            || (Carried(i) && AlreadyWaiting(waiting, appIds[i], ordered[i], delivery) is not null);

        // Every app the run will send, in order, told to the target before the first goes:
        // the gateway installs them as one command (#1367). The list stops where the loop
        // below would: at a missing artifact, or an app already waiting for an update.
        var sending = new List<DeliveryPackage>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (!Has(i)) break;
            if (LeftAlone(i)) continue;
            if (AlreadyWaiting(waiting, appIds[i], ordered[i], delivery) is not null) break;
            sending.Add(PackageFor(i));
        }
        // A target that takes the whole batch hands the run off (the gateway, #1367); one
        // whose own rules refuse it says so, and the first app it would have sent carries
        // the refusal.
        DeliveryHandOff? handOff = null;
        string? batchRefusal = null;
        if (sending.Count > 0)
        {
            // A target that queues the batch (the gateway) writes its command inside this
            // transaction, and HandOffAsync commits it together with the deployment that
            // records it: a crash in between leaves neither, so no command is ever queued
            // that no deployment follows. A target that hands nothing off wrote nothing in
            // it, and it ends straight away.
            await _db.Database.BeginTransactionAsync(ct);
            try
            {
                handOff = await target.PrepareInstallsAsync(new DeliveryInstallBatch(
                    sending, delivery.SchemaSyncMode,
                    UnpublishPrevious: await _db.OeReleasePipelines.AsNoTracking()
                        .Where(r => r.Id == delivery.ReleasePipelineId)
                        .Select(r => r.UnpublishPrevious)
                        .FirstOrDefaultAsync(ct),
                    RequestedByUserId: _orgContext.CurrentUserId ?? delivery.TriggeredByUserId,
                    StartedByAgent: delivery.StartedByAgent,
                    WindowEndsAtUtc: await DeliveryWindowEndAsync(delivery, ct)), ct);
            }
            catch (DeliveryTargetRefusedException ex)
            {
                batchRefusal = ex.Message;
            }
            catch (DeliveryTargetException ex)
            {
                await AbandonHandOffAsync();
                await FailAsync(delivery, log, ex.Message, ct);
                return;
            }
            if (handOff is null) await AbandonHandOffAsync();
        }

        var results = ordered;
        var tally = new RunTally();
        // Whether an app went to the gateway in the command the run was handed off with.
        var handedOff = false;

        for (var i = 0; i < results.Count; i++)
        {
            var result = results[i];
            if (tally.FailedIndex >= 0)
            {
                result.Status = ProjectDeliveryResultStatus.Skipped;
                result.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                continue;
            }

            var label = $"{result.AppName} {result.AppVersion}";
            // A shared extension whose build has gone is only a problem if the environment
            // still needs it: one already there at that version or newer is skipped.
            if (!Has(i) && result.IsSharedExtension
                && InstalledMatch(i)?.Version is { Length: > 0 } sharedOn
                && ProjectConnectionService.CompareVersions(sharedOn, result.AppVersion) >= 0)
            {
                result.Status = ProjectDeliveryResultStatus.Skipped;
                result.Message = $"{delivery.EnvironmentName} already has {sharedOn}.";
                result.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                Append(log, $"Skipped shared extension {label}: {delivery.EnvironmentName} already has {sharedOn}.");
                await SaveResultAsync(delivery, log, ct);
                continue;
            }
            if (!Has(i))
            {
                tally.FailedIndex = i;
                result.Status = ProjectDeliveryResultStatus.Failed;
                result.FinishedAt = _clock.GetUtcNow().UtcDateTime;
                result.Message = result.IsSharedExtension
                    ? "The shared extension's build this was compiled against has been removed. Build the shared extension and this solution again, then deploy the new build."
                    : "The build's deliverables changed under the delivery.";
                Append(log, $"FAILED {label}: deliverable missing.");
                break;
            }

            // Business Central refuses a version it already has, so an app the environment
            // is already on is left alone and the run goes on (#931). That is what makes
            // "Deploy again" after a partial failure safe: the apps that went in the
            // first time are not sent twice.
            if (InstalledMatch(i)?.Version is { Length: > 0 } onVersion
                && string.Equals(onVersion, result.AppVersion, StringComparison.OrdinalIgnoreCase))
            {
                result.Status = ProjectDeliveryResultStatus.Skipped;
                result.Message = $"Already on {onVersion}.";
                result.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                Append(log, $"Skipped {label}: {delivery.EnvironmentName} already has this version.");
                await SaveResultAsync(delivery, log, ct);
                continue;
            }
            if (Carried(i) && InstalledMatch(i)?.Version is { Length: > 0 } newerOn
                && ProjectConnectionService.CompareVersions(newerOn, result.AppVersion) > 0)
            {
                result.Status = ProjectDeliveryResultStatus.Skipped;
                result.Message = result.IsSharedExtension
                    ? $"{delivery.EnvironmentName} already has the newer {newerOn}."
                    : $"Unchanged; {delivery.EnvironmentName} already has the newer {newerOn}.";
                result.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                Append(log, result.IsSharedExtension
                    ? $"Skipped shared extension {label}: {delivery.EnvironmentName} already has {newerOn}."
                    : $"Skipped {label}: unchanged in this build, and {delivery.EnvironmentName} already has {newerOn}.");
                await SaveResultAsync(delivery, log, ct);
                continue;
            }

            if (AlreadyWaiting(waiting, appIds[i], result, delivery) is { } waitingRefusal)
            {
                if (Carried(i))
                {
                    result.Status = ProjectDeliveryResultStatus.Skipped;
                    result.Message = result.IsSharedExtension
                        ? "This version is already waiting for the update."
                        : "Unchanged; this version is already waiting for the update.";
                    result.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                    Append(log, result.IsSharedExtension
                        ? $"Skipped shared extension {label}: already waiting on {delivery.EnvironmentName}."
                        : $"Skipped {label}: unchanged in this build and already waiting on {delivery.EnvironmentName}.");
                    await SaveResultAsync(delivery, log, ct);
                    continue;
                }
                tally.FailedIndex = i;
                tally.Refusal = waitingRefusal;
                result.Status = ProjectDeliveryResultStatus.Failed;
                result.FinishedAt = _clock.GetUtcNow().UtcDateTime;
                result.UpdatedAt = result.FinishedAt.Value;
                result.Message = waitingRefusal;
                Append(log, waitingRefusal);
                break;
            }

            if (batchRefusal is { } refusedBatch)
            {
                tally.FailedIndex = i;
                result.Status = ProjectDeliveryResultStatus.Refused;
                result.Message = refusedBatch;
                result.FinishedAt = _clock.GetUtcNow().UtcDateTime;
                result.UpdatedAt = result.FinishedAt.Value;
                tally.Refusal = $"The gateway refused {label}: {refusedBatch}";
                Append(log, $"REFUSED {label}: {refusedBatch}");
                break;
            }
            if (handOff is not null)
            {
                // Already sent, with the rest, as the gateway's one command: from here the
                // deployment is followed, not waited for (FollowGatewayDeliveriesAsync).
                var sent = PackageFor(i);
                result.Status = ProjectDeliveryResultStatus.Installing;
                result.StartedAt = _clock.GetUtcNow().UtcDateTime;
                result.UpdatedAt = result.StartedAt.Value;
                delivery.Status = ProjectDeliveryStatus.Installing;
                delivery.InstallStartedAt ??= result.StartedAt;
                Append(log, $"Sending {label} ({sent.Size} bytes) to the gateway...");
                handedOff = true;
                continue;
            }

            try
            {
                // Each app can be polled for minutes, so the token read at the start may
                // be close to running out by now: fetch it again for every app (#1113).
                // The token source hands back its cached one while that still has time left.
                if (i > 0)
                {
                    await target.RenewAsync(ct);
                }

                var package = PackageFor(i);

                result.Status = ProjectDeliveryResultStatus.Uploading;
                result.StartedAt = _clock.GetUtcNow().UtcDateTime;
                result.UpdatedAt = result.StartedAt.Value;
                Append(log, onPremises
                    ? $"Sending {label} ({package.Size} bytes) to the gateway..."
                    : $"Uploading {label} ({package.Size} bytes)...");
                await SaveResultAsync(delivery, log, ct);

                var operation = await target.StartInstallAsync(
                    package, delivery.DeploymentSchedule, delivery.SchemaSyncMode, ct);

                // The gateway's target has no operation of Business Central's own to record.
                result.OperationId = operation.Id == Guid.Empty ? null : operation.Id;
                result.AppId = operation.AppId?.ToString() ?? result.AppId;
                result.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                var operationNote = operation.Id == Guid.Empty ? "" : $" (operation {operation.Id})";

                // BC read the version out of the package it just accepted. If that isn't
                // the version this delivery promised, something other than this build's
                // artifact is going in and the history would misreport it.
                if (!string.IsNullOrEmpty(operation.TargetAppVersion)
                    && !string.Equals(operation.TargetAppVersion, result.AppVersion, StringComparison.OrdinalIgnoreCase))
                {
                    tally.FailedIndex = i;
                    result.Status = ProjectDeliveryResultStatus.Failed;
                    result.FinishedAt = _clock.GetUtcNow().UtcDateTime;
                    result.Message = $"Business Central read version {operation.TargetAppVersion} from the uploaded app, but this build says {result.AppVersion}.";
                    Append(log, $"FAILED {label}: {result.Message}");
                    await SaveResultAsync(delivery, log, ct);
                    break;
                }

                if (BcDeploymentSchedule.IsDeferred(delivery.DeploymentSchedule))
                {
                    // Nothing left to watch: BC runs this in its own window, and no poll
                    // of ours would ever see it go terminal.
                    tally.UploadedAny = true;
                    result.Status = ProjectDeliveryResultStatus.Scheduled;
                    result.FinishedAt = _clock.GetUtcNow().UtcDateTime;
                    Append(log, $"Business Central has scheduled {label}{operationNote}.");
                    await SaveResultAsync(delivery, log, ct);
                    continue;
                }

                result.Status = ProjectDeliveryResultStatus.Installing;
                result.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                delivery.Status = ProjectDeliveryStatus.Installing;
                delivery.InstallStartedAt ??= result.UpdatedAt;
                delivery.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                Append(log, $"Installing {label}{operationNote}...");
                await SaveResultAsync(delivery, log, ct);

                // What the environment says while it works (the gateway's lines, as it
                // posts them) goes into this deployment's log as it arrives, so the page,
                // which re-reads the deployment every two seconds, shows it live.
                var outcome = await target.WaitForInstallAsync(operation, PollDelay, PollTimeoutPerApp,
                    async (lines, token) =>
                    {
                        foreach (var line in lines) Append(log, (onPremises ? "Gateway: " : "") + line);
                        delivery.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
                        await SaveResultAsync(delivery, log, token);
                    }, ct);
                ApplyOutcome(result, label, i, outcome, tally, log);
                result.FinishedAt = _clock.GetUtcNow().UtcDateTime;
                result.UpdatedAt = result.FinishedAt.Value;
                await SaveResultAsync(delivery, log, ct);
            }
            catch (DeliveryTargetException ex)
            {
                tally.FailedIndex = i;
                result.Status = ProjectDeliveryResultStatus.Failed;
                // A refused upload can carry the same Data Plane Admin Service text as a
                // failed install; when it names a code, say it the same way.
                var refused = BcFailureText.Parse(ex.Message);
                if (refused.Code.Length > 0)
                {
                    result.Message = BcFailureText.AppMessage(refused);
                    tally.FailureLine = BcFailureText.WhatHappened(refused.Code, label);
                }
                else
                {
                    result.Message = Short(ex.Message);
                }
                result.FinishedAt = _clock.GetUtcNow().UtcDateTime;
                result.UpdatedAt = result.FinishedAt.Value;
                Append(log, $"FAILED {label}: {OneLine(ex.Message)}");
            }
        }

        if (handOff is not null && handedOff)
        {
            if (tally.FailedIndex < 0)
            {
                await HandOffAsync(delivery, log, handOff);
                return;
            }
            // Stopped after the command was written (a deliverable went missing under it):
            // the command was never committed, so rolling back takes it away before any
            // gateway could see it.
            await AbandonHandOffAsync();
            foreach (var r in results.Where(r => r.Status == ProjectDeliveryResultStatus.Installing))
            {
                r.Status = ProjectDeliveryResultStatus.Skipped;
                r.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
            }
        }

        SettleRun(delivery, results, tally, log);
        await _db.SaveChangesAsync(ct);

        // We have just changed what this customer's environment has installed or has
        // queued to install, so the cached panel is now wrong — and a consultant checking
        // "did my deployment land?" is exactly who would read it next. A delivery names its
        // environment rather than carrying its id, so the whole project's entries go.
        _panelCache.InvalidateProject(delivery.ProjectId);
    }

    /// <summary>
    /// Ends the run of an on-premises deployment once its gateway command is queued (#1367):
    /// the command is recorded on the deployment in the same save that marks its apps as
    /// installing, and from then on <see cref="FollowGatewayDeliveriesAsync"/> carries it.
    /// No worker lane waits on a command that may run for hours, and a restart neither
    /// fails the deployment nor sends it a second time. Saved whatever the token says:
    /// the command is already queued, so the record of it must not be lost.
    /// </summary>
    private async Task HandOffAsync(OeProjectDelivery delivery, StringBuilder log, DeliveryHandOff handOff)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        delivery.GatewayCommandId = handOff.GatewayCommandId;
        delivery.GatewayLogOffset = 0;
        delivery.UpdatedAt = now;
        Append(log, "Waiting for the gateway to pick it up.");
        delivery.DiagnosticsLog = log.ToString();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            // The command is rolled back with this save, so the failure recorded next
            // must not point at it.
            delivery.GatewayCommandId = null;
            throw;
        }
        // The command and the deployment that records it become visible together.
        if (_db.Database.CurrentTransaction is { } tx)
        {
            await tx.CommitAsync(CancellationToken.None);
            await tx.DisposeAsync();
        }
        _targets.GatewayCommands?.Wake(handOff.GatewayId);
        _logger.LogInformation(
            "Delivery {DeliveryId} to {Env} handed to gateway command {CommandId}; it is followed from here.",
            delivery.Id, delivery.EnvironmentName, handOff.GatewayCommandId);
    }

    /// <summary>
    /// Gives up a hand-off that has not been committed (#1367): rolls back the transaction
    /// the queued command was written in, so the gateway never sees it, and forgets the
    /// command rows the context still tracks as saved, so a later save of the deployment
    /// neither re-sends them nor points at them. A no-op with no transaction open.
    /// </summary>
    private async Task AbandonHandOffAsync()
    {
        if (_db.Database.CurrentTransaction is not { } tx) return;
        await tx.RollbackAsync(CancellationToken.None);
        await tx.DisposeAsync();
        foreach (var entry in _db.ChangeTracker.Entries()
                     .Where(e => e.Entity is GatewayCommand or GatewayCommandFile).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    // ── Following on-premises deployments (#1367) ─────────────────────────────

    /// <summary>
    /// One pass over the current organisation's on-premises deployments that are waiting on
    /// their gateway command: copies what the gateway has said since the last pass into each
    /// deployment's log (the page shows it live), and finishes each one whose command has
    /// ended, app by app from the command's result, with the same rules as a run that waits.
    /// A command followed for longer than <see cref="GatewayDeliveryTarget.HardWaitLimit"/>
    /// is given up: taken back if the gateway never collected it, otherwise recorded as not
    /// confirmed, since only the gateway can say what it did. Called by
    /// <see cref="GatewayDeliveryFollower"/> inside the organisation's ambient scope; returns
    /// the deployments it finished, so the people behind them can be told.
    /// </summary>
    public async Task<List<int>> FollowGatewayDeliveriesAsync(CancellationToken ct = default)
    {
        var finished = new List<int>();
        if (_targets.GatewayCommands is not { } commands) return finished;
        var ids = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Status == ProjectDeliveryStatus.Installing && d.GatewayCommandId != null)
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .ToListAsync(ct);
        foreach (var id in ids)
        {
            try
            {
                if (await FollowGatewayDeliveryAsync(commands, id, ct)) finished.Add(id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Following delivery {DeliveryId} on its gateway failed; trying again on the next pass.", id);
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }
        return finished;
    }

    /// <summary>What a deployment says when it stops following a command the gateway never collected.</summary>
    internal const string GaveUpUncollected =
        "AL Workbench stopped waiting after a day, and the gateway had not picked this up, so nothing was sent.";

    /// <summary>What a deployment says when it stops following a command the gateway has.</summary>
    internal const string GaveUpCollected =
        "AL Workbench stopped waiting after a day without a report from the gateway.";

    private async Task<bool> FollowGatewayDeliveryAsync(GatewayCommandService commands, int deliveryId, CancellationToken ct)
    {
        var delivery = await _db.OeProjectDeliveries
            .Include(d => d.Results.OrderBy(r => r.Ordering))
            .FirstOrDefaultAsync(d => d.Id == deliveryId
                                      && d.Status == ProjectDeliveryStatus.Installing
                                      && d.GatewayCommandId != null, ct);
        if (delivery is null) return false;
        var commandId = delivery.GatewayCommandId!.Value;
        var now = _clock.GetUtcNow().UtcDateTime;
        var log = new StringBuilder(delivery.DiagnosticsLog ?? string.Empty);

        var progress = await commands.ReadProgressAsync(commandId, delivery.GatewayLogOffset, ct)
            ?? new GatewayCommandProgress(GatewayCommandStatus.Failed, "The gateway command is no longer there.", null,
                string.Empty, delivery.GatewayLogOffset, LeftQueue: true);
        var lines = GatewayDeliveryTarget.GatewayLines(progress.NewLog);
        foreach (var line in lines) Append(log, "Gateway: " + line);
        delivery.GatewayLogOffset = progress.LogOffset;

        if (!progress.IsFinal)
        {
            var since = delivery.InstallStartedAt ?? delivery.StartedAt ?? delivery.ClaimedAt ?? now;
            if (now - since < GatewayDeliveryTarget.HardWaitLimit)
            {
                if (lines.Count == 0) return false;
                delivery.UpdatedAt = now;
                delivery.DiagnosticsLog = log.ToString();
                await _db.SaveChangesAsync(ct);
                return false;
            }
            _logger.LogWarning("Stopped following gateway command {CommandId} of delivery {DeliveryId} after {Limit}.",
                commandId, deliveryId, GatewayDeliveryTarget.HardWaitLimit);
            progress = await commands.CancelQueuedAsync(commandId, GaveUpUncollected, ct)
                ? progress with { Status = GatewayCommandStatus.Failed, FailureMessage = GaveUpUncollected, Result = null, LeftQueue = false }
                : progress with { Status = GatewayCommandStatus.Failed, FailureMessage = GaveUpCollected, Result = null, LeftQueue = true };
        }

        // The apps the command carried are the ones the run marked installing, in order.
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        var tally = new RunTally();
        var sent = 0;
        for (var i = 0; i < results.Count; i++)
        {
            var result = results[i];
            if (result.Status != ProjectDeliveryResultStatus.Installing) continue;
            var index = sent++;
            if (tally.FailedIndex >= 0)
            {
                result.Status = ProjectDeliveryResultStatus.Skipped;
                result.UpdatedAt = now;
                continue;
            }
            var outcome = GatewayDeliveryTarget.OutcomeFor(progress, index, result.AppVersion);
            ApplyOutcome(result, $"{result.AppName} {result.AppVersion}", i, outcome, tally, log);
        }
        // What the gateway did around the apps (#1368): the before script, each tier's
        // restart, the after script. A command that failed though no app did failed in
        // one of those, so the deployment fails with that step's sentence.
        var steps = DeliveryGatewaySteps.From(GatewayPublishInstallResult.FromJson(progress.Result));
        delivery.GatewayStepsJson = DeliveryGatewaySteps.ToJson(steps);
        tally.HasGatewaySteps = steps.Count > 0;
        if (progress.Status == GatewayCommandStatus.Failed && tally.FailedIndex < 0 && tally.Unconfirmed is null)
        {
            tally.StepFailure = DeliveryGatewaySteps.FailureLine(steps)
                ?? (string.IsNullOrWhiteSpace(progress.FailureMessage)
                    ? "The gateway reported the deployment as failed without saying why."
                    : GatewayStepText.Cap(progress.FailureMessage.Trim()));
        }
        SettleRun(delivery, results, tally, log);
        await _db.SaveChangesAsync(ct);
        _panelCache.InvalidateProject(delivery.ProjectId);
        _logger.LogInformation("Delivery {DeliveryId} finished from gateway command {CommandId}: {Status}.",
            deliveryId, commandId, delivery.Status);
        return true;
    }

    /// <summary>
    /// What one run of a deployment has found so far: the app that stopped it, and what
    /// the deployment's end says. Shared by the run and by the follower that finishes an
    /// on-premises deployment from its gateway command, so both end a deployment alike.
    /// </summary>
    private sealed class RunTally
    {
        /// <summary>The position of the app that stopped the run; -1 while none has.</summary>
        public int FailedIndex { get; set; } = -1;

        /// <summary>
        /// Whether anything went in (or was handed to Business Central). A run where every
        /// app was already on its version changes nothing, so it ends as deployed, not
        /// handed off.
        /// </summary>
        public bool UploadedAny { get; set; }

        /// <summary>What the gateway said about restarting the service tiers, when it said anything.</summary>
        public bool? TiersRestarted { get; set; }

        /// <summary>
        /// The one line the delivery carries when Business Central reported the failure;
        /// the detail (its message) stays on the app, so the two never say the same twice.
        /// </summary>
        public string? FailureLine { get; set; }

        /// <summary>A refusal is already the whole sentence; it isn't prefixed like an app's failure.</summary>
        public string? Refusal { get; set; }

        /// <summary>The gateway lost sight of the apps: whether they went in is not known.</summary>
        public string? Unconfirmed { get; set; }

        /// <summary>
        /// A step around the apps failed though no app did (#1368): the before script (so
        /// nothing was installed), a service tier's restart, or the after script. The
        /// deployment fails with this sentence.
        /// </summary>
        public string? StepFailure { get; set; }

        /// <summary>The gateway reported its restart group and scripts, so the old "not restarted" note is not needed.</summary>
        public bool HasGatewaySteps { get; set; }
    }

    /// <summary>One app's outcome as the target reported it, written to its result row and the log.</summary>
    private void ApplyOutcome(OeProjectDeliveryResult result, string label, int i, DeliveryInstallOutcome outcome,
        RunTally tally, StringBuilder log)
    {
        tally.TiersRestarted = outcome.TiersRestarted ?? tally.TiersRestarted;
        if (outcome.FromVersion is { Length: > 0 } from && result.PreviousVersion is null)
        {
            result.PreviousVersion = from;
        }
        if (outcome.Completed)
        {
            tally.UploadedAny = true;
            result.Status = ProjectDeliveryResultStatus.Completed;
            result.Message = outcome.Message;
            Append(log, $"Installed {label}.");
        }
        else if (outcome.Outcome is DeliveryAppOutcome.AlreadyInstalled or DeliveryAppOutcome.Skipped)
        {
            // The gateway found it already on this version (#931), or did not start
            // it because another app of the same command stopped: neither is this
            // app's failure, and the run goes on to the app that did stop.
            result.Status = ProjectDeliveryResultStatus.Skipped;
            result.Message = outcome.Message;
            Append(log, $"Skipped {label}: {outcome.Message}");
        }
        else if (outcome.Outcome == DeliveryAppOutcome.Refused)
        {
            // Refused before anything ran for it: told apart from a failure, since
            // nothing was changed for this app and the fix is the customer's
            // settings or the file, not the environment.
            tally.FailedIndex = i;
            result.Status = ProjectDeliveryResultStatus.Refused;
            result.Message = outcome.Message;
            tally.Refusal = $"The gateway refused {label}: {outcome.Message}";
            Append(log, $"REFUSED {label}: {outcome.Message}");
        }
        else if (outcome.Outcome == DeliveryAppOutcome.Unconfirmed)
        {
            // Neither this app's failure nor a success: the gateway lost sight of it after
            // it may have started, and of the apps after it in the same way, so the run
            // goes on through them rather than calling them skipped.
            result.Status = ProjectDeliveryResultStatus.Unconfirmed;
            result.Message = outcome.Message;
            tally.Unconfirmed ??= outcome.Message;
            Append(log, $"NOT CONFIRMED {label}: {outcome.Message}");
        }
        else
        {
            tally.FailedIndex = i;
            result.Status = ProjectDeliveryResultStatus.Failed;
            result.Message = outcome.Message;
            // The log keeps Business Central's text whole, wrapper and JSON included:
            // it is what support needs, and what the page parses back (#930).
            if (outcome.Failure is { } reported)
            {
                Append(log, $"FAILED {label}: {BcFailureText.ForLog(reported, outcome.Raw)}");
                tally.FailureLine = BcFailureText.WhatHappened(reported.Code, label);
            }
            else
            {
                Append(log, $"FAILED {label}: {outcome.Message}");
            }
        }
        result.FinishedAt = _clock.GetUtcNow().UtcDateTime;
        result.UpdatedAt = result.FinishedAt.Value;
    }

    /// <summary>The deployment's end, from what its apps came to.</summary>
    private void SettleRun(OeProjectDelivery delivery, List<OeProjectDeliveryResult> results, RunTally tally, StringBuilder log)
    {
        var endNow = _clock.GetUtcNow().UtcDateTime;
        if (tally.FailedIndex >= 0)
        {
            var failed = results[tally.FailedIndex];
            // The branches that stop the loop with a break leave the apps after the
            // failed one pending; they didn't get there either.
            foreach (var r in results.Skip(tally.FailedIndex + 1).Where(r => r.Status == ProjectDeliveryResultStatus.Pending))
            {
                r.Status = ProjectDeliveryResultStatus.Skipped;
                r.UpdatedAt = endNow;
            }
            delivery.Status = ProjectDeliveryStatus.Failed;
            delivery.FailureMessage = tally.Refusal ?? tally.FailureLine ?? $"{failed.AppName} {failed.AppVersion} failed: {failed.Message}";
            Append(log, "Delivery failed.");
        }
        else if (tally.StepFailure is not null)
        {
            delivery.Status = ProjectDeliveryStatus.Failed;
            delivery.FailureMessage = tally.StepFailure;
            Append(log, "Deployment failed: " + tally.StepFailure);
        }
        else if (tally.Unconfirmed is not null)
        {
            delivery.Status = ProjectDeliveryStatus.Failed;
            delivery.FailureMessage = UnknownOutcome(delivery.EnvironmentName);
            Append(log, "Delivery not confirmed: " + delivery.FailureMessage);
        }
        else if (!tally.UploadedAny)
        {
            delivery.Status = ProjectDeliveryStatus.Deployed;
            Append(log, $"Every app was already on this version in {delivery.EnvironmentName}; nothing to install.");
        }
        else if (BcDeploymentSchedule.IsDeferred(delivery.DeploymentSchedule))
        {
            // Uploaded and accepted, but the install happens on Business Central's
            // schedule. We're no longer driving it, so this is as far as the delivery goes.
            delivery.Status = ProjectDeliveryStatus.HandedOff;
            Append(log, "Business Central has accepted the apps and will install them on its own schedule.");
        }
        else
        {
            delivery.Status = ProjectDeliveryStatus.Deployed;
            Append(log, "Delivery complete.");
        }
        // Said as it is. A gateway from #1368 on reports each tier as its own step; an
        // older one only reports that it did not restart, and a session that stays open
        // keeps the old version's event subscribers, so that gets the note.
        if (tally.TiersRestarted is { } restarted)
        {
            delivery.TiersRestarted = restarted;
            if (!restarted && !tally.HasGatewaySteps && delivery.Status == ProjectDeliveryStatus.Deployed && tally.UploadedAny)
            {
                Append(log, TiersNotRestartedLine);
            }
        }
        delivery.FinishedAt = endNow;
        delivery.UpdatedAt = endNow;
        delivery.DiagnosticsLog = log.ToString();
    }

    /// <summary>
    /// The failure line of an on-premises deployment whose gateway stopped before it said
    /// what it installed (#1367). Not "failed": some apps may well have gone in.
    /// </summary>
    internal static string UnknownOutcome(string environmentName) =>
        $"The gateway stopped before it reported what it installed, so whether the apps went in is not known. "
        + $"Check the apps on {environmentName} after the gateway's next inventory, then deploy again if they are not there.";

    /// <summary>
    /// The refusal for an app whose exact version Business Central is already holding for
    /// this delivery's schedule (#937), or null when it isn't. Matched on the app id, the
    /// name only when the artifact has none. An entry whose schedule didn't come back is
    /// left alone: without knowing it is the same schedule, the upload may well be fine.
    /// </summary>
    private static string? AlreadyWaiting(
        IReadOnlyList<BcScheduledPteOperation> waiting, Guid? appId, OeProjectDeliveryResult result, OeProjectDelivery delivery)
    {
        var schedule = BcDeploymentSchedule.Normalize(delivery.DeploymentSchedule);
        var held = waiting.Any(op =>
            op.Status is not (BcAppOperationStatus.Succeeded or BcAppOperationStatus.Failed
                or BcAppOperationStatus.Canceled or BcAppOperationStatus.Skipped)
            && op.ScheduleKind is { } kind && kind == schedule
            && string.Equals(op.TargetAppVersion, result.AppVersion, StringComparison.OrdinalIgnoreCase)
            && (appId is { } id
                ? op.AppId == id
                : string.Equals(op.Name, result.AppName, StringComparison.OrdinalIgnoreCase)));
        if (!held) return null;

        var when = schedule switch
        {
            BcDeploymentSchedule.NextMinorUpdate => "the next minor update",
            BcDeploymentSchedule.NextMajorUpdate => "the next major update",
            _ => "the Business Central update window",
        };
        return $"{result.AppName} {result.AppVersion} is already waiting for {when} on {delivery.EnvironmentName}; cancel it there first.";
    }

    /// <summary>The environment row a run resolved, as last read.</summary>
    private sealed record CachedEnvironment(int Id, string? ApplicationFamily, string? Type, OeEnvironmentKind Kind);

    /// <summary>
    /// Re-reads the target environment through <paramref name="target"/> and returns a
    /// refusal message when it can't take an install right now — the claim-time half of
    /// the status gate (the other half runs in <see cref="ScheduleDeliveryAsync"/>). Returns
    /// null when the delivery may proceed, including when the environment can't be read: a
    /// transport failure here isn't evidence the environment is unhealthy, and the
    /// upload that follows will surface a real problem with a better message. The fresh
    /// status is written back to the environment row so the project page doesn't keep
    /// showing the stale one the delivery just contradicted.
    /// </summary>
    private async Task<string?> EnvironmentBlockedAsync(OeProjectDelivery delivery, IDeliveryTarget target, CachedEnvironment? env, CancellationToken ct)
    {
        DeliveryTargetStatus live;
        try
        {
            live = await target.ReadStatusAsync(ct);
        }
        catch (DeliveryTargetException ex)
        {
            _logger.LogWarning("Delivery {DeliveryId}: couldn't re-read environment {Env} before publishing: {Message}.",
                delivery.Id, delivery.EnvironmentName, ex.Message);
            // Without the live answer, the type as last read decides: an unapproved
            // deployment never goes ahead on a guess.
            return await NotASandboxRefusalAsync(delivery, env?.Type, ct, env?.Kind == OeEnvironmentKind.OnPremises);
        }

        if (!live.Exists)
        {
            return live.Refusal;
        }

        // Only news is written back: the gateway's target answers from the inventory the
        // row was itself written from, and stamping that as read now would make it look
        // fresher than it is.
        if (env is not null && live.ReadLive)
        {
            var stamped = _clock.GetUtcNow().UtcDateTime;
            await _db.OeProjectEnvironments.Where(e => e.Id == env.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Status, live.Status)
                    .SetProperty(e => e.StatusFetchedAt, stamped), ct);
        }

        if (await NotASandboxRefusalAsync(delivery, live.Type, ct, env?.Kind == OeEnvironmentKind.OnPremises) is { } notSandbox)
        {
            _logger.LogWarning("Delivery {DeliveryId} refused: it was not approved and environment {Env} is {Type}, not a sandbox.",
                delivery.Id, delivery.EnvironmentName, live.Type);
            return notSandbox;
        }

        var refusal = live.Refusal;
        if (refusal is not null)
        {
            _logger.LogWarning("Delivery {DeliveryId} refused: environment {Env} is {Status}.",
                delivery.Id, delivery.EnvironmentName, live.Status);
        }
        return refusal;
    }

    /// <summary>
    /// The refusal for a deployment nobody confirmed whose environment is not a sandbox:
    /// one a new build started without approval (#1096), or one an AI assistant started
    /// while the organisation does not let assistants deploy to production (#1122). Null
    /// for every other deployment. This is what keeps both away from a Production
    /// environment even when the environment's type changed after they were started.
    /// </summary>
    private async Task<string?> NotASandboxRefusalAsync(OeProjectDelivery delivery, string? environmentType, CancellationToken ct, bool onPremises = false)
    {
        if (BcEnvironmentTypes.IsSandbox(environmentType)) return null;
        if (delivery.DeployedWithoutApproval)
        {
            return $"Not deployed: {delivery.EnvironmentName} is no longer a sandbox, and only a sandbox can be deployed to without approval. Deploy this build from the pipeline's page if it should go there.";
        }
        // On-premises production is never an assistant's, whatever the organisation allows
        // for Business Central online (#1367): the tier may have been made production by
        // the customer's IT after the assistant started the deployment.
        if (delivery.StartedByAgent && onPremises)
        {
            return "Not deployed: " + OnPremisesProductionRefusedForAgents(delivery.EnvironmentName);
        }
        if (delivery.StartedByAgent && !await _db.OrganizationSettings.AsNoTracking()
                .Where(s => s.OrganizationId == delivery.OrganizationId)
                .Select(s => s.AgentsMayDeployToProduction)
                .FirstOrDefaultAsync(ct))
        {
            return $"Not deployed: {delivery.EnvironmentName} is no longer a sandbox, and this organisation does not let AI assistants deploy to production. Deploy this build from the pipeline's page if it should go there.";
        }
        return null;
    }

    /// <summary>A multi-line response folded onto one log line, so the page reads the log a line at a time.</summary>
    private static string OneLine(string text) =>
        string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

    // ── Reads (for delivery history) ──────────────────────────────────────────

    /// <summary>A deployment pipeline's deliveries, newest first, without the per-app rows or blobs.</summary>
    public async Task<List<OeProjectDelivery>> ListDeliveriesAsync(int releasePipelineId, CancellationToken ct = default)
    {
        await EnsureCanViewReleasePipelineAsync(releasePipelineId, ct);
        return await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ReleasePipelineId == releasePipelineId)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// A deployment pipeline's deliveries, newest first, each with its per-app result rows
    /// (ordered) — for the delivery-history UI. The result rows carry no blobs, so this
    /// stays cheap. Triggering-user display names are resolved alongside.
    /// </summary>
    public Task<List<DeliveryHistoryRow>> ListDeliveryHistoryAsync(int releasePipelineId, CancellationToken ct = default)
        => ListDeliveryHistoryAsync(releasePipelineId, int.MaxValue, ct);

    /// <summary>
    /// The newest <paramref name="limit"/> deliveries of a deployment pipeline, the way
    /// <see cref="ListDeliveryHistoryAsync(int, CancellationToken)"/> reads them, for a
    /// page that shows the latest few and extends the list on request. Each row carries
    /// its per-pipeline <see cref="DeliveryHistoryRow.Number"/> (1 for the pipeline's
    /// first deployment), so a row whose number is above 1 says there are older ones.
    /// <paramref name="onlyDeliveryId"/> reads that one deployment of the pipeline, still
    /// numbered by its place in the history, and an empty list when it is not this
    /// pipeline's (#1525). <paramref name="beforeDeliveryId"/> reads the deployments older
    /// than that one instead of the newest, so a caller can page back through a long
    /// history; an empty list again when it is not this pipeline's (#1526).
    /// </summary>
    public async Task<List<DeliveryHistoryRow>> ListDeliveryHistoryAsync(
        int releasePipelineId, int limit, CancellationToken ct = default, int? onlyDeliveryId = null,
        int? beforeDeliveryId = null)
    {
        await EnsureCanViewReleasePipelineAsync(releasePipelineId, ct);
        var pipelineRows = _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ReleasePipelineId == releasePipelineId);

        // "Deployment 49" is display-only: the position in this pipeline's history, not a
        // stored column. Counting once and numbering down from it is exact as long as
        // the order below is total, hence the id tie-break.
        var total = await pipelineRows.CountAsync(ct);
        if (total == 0) return new List<DeliveryHistoryRow>();

        var query = pipelineRows;
        var newer = 0;
        if (onlyDeliveryId is { } onlyId)
        {
            var anchor = await pipelineRows.Where(d => d.Id == onlyId)
                .Select(d => new { d.CreatedAt })
                .FirstOrDefaultAsync(ct);
            if (anchor is null) return new List<DeliveryHistoryRow>();
            newer = await pipelineRows
                .CountAsync(d => d.CreatedAt > anchor.CreatedAt || (d.CreatedAt == anchor.CreatedAt && d.Id > onlyId), ct);
            query = pipelineRows.Where(d => d.Id == onlyId);
        }
        else if (beforeDeliveryId is { } beforeId)
        {
            var anchor = await pipelineRows.Where(d => d.Id == beforeId)
                .Select(d => new { d.CreatedAt })
                .FirstOrDefaultAsync(ct);
            if (anchor is null) return new List<DeliveryHistoryRow>();
            // The anchor itself counts as newer: the page starts one row past it.
            newer = await pipelineRows
                .CountAsync(d => d.CreatedAt > anchor.CreatedAt || (d.CreatedAt == anchor.CreatedAt && d.Id >= beforeId), ct);
            query = pipelineRows
                .Where(d => d.CreatedAt < anchor.CreatedAt || (d.CreatedAt == anchor.CreatedAt && d.Id < beforeId));
        }

        var rows = await query
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Take(Math.Max(1, limit))
            .Select(d => new DeliveryHistoryRow(
                d.Id,
                d.ProjectBuildId,
                d.Status,
                d.EnvironmentName,
                d.ScheduledFor,
                d.ScheduledOutsideWindow,
                d.CreatedAt,
                d.StartedAt,
                d.FinishedAt,
                d.FailureMessage,
                d.TriggeredByUser != null ? d.TriggeredByUser.DisplayName : null,
                d.Results.OrderBy(r => r.Ordering)
                    .Select(r => new DeliveryAppRow(r.AppName, r.AppVersion, r.Status, r.Message)
                    {
                        AppId = r.AppId,
                        OperationId = r.OperationId,
                        PreviousVersion = r.PreviousVersion,
                        StartedAt = r.StartedAt,
                        FinishedAt = r.FinishedAt,
                        IsSharedExtension = r.IsSharedExtension,
                    })
                    .ToList())
            {
                ClaimedAt = d.ClaimedAt,
                InstallStartedAt = d.InstallStartedAt,
                DeploymentSchedule = d.DeploymentSchedule,
                SchemaSyncMode = d.SchemaSyncMode,
                CancelledByName = d.CancelledByUser != null ? d.CancelledByUser.DisplayName : null,
                DeployedWithoutApproval = d.DeployedWithoutApproval,
                DismissReason = d.DismissReason,
                ReplacedByBuildId = d.ReplacedByProjectBuildId,
                BuildBranch = d.ProjectBuild != null ? d.ProjectBuild.Branch : null,
                BuildReleaseTag = d.ProjectBuild != null ? d.ProjectBuild.GithubReleaseTag : null,
                DiagnosticsLog = d.DiagnosticsLog,
                TiersRestarted = d.TiersRestarted,
                GatewayStepsJson = d.GatewayStepsJson,
            })
            .ToListAsync(ct);

        var stillHeld = await HeldInstalls.StillHeldAsync(_db,
            rows.Where(r => r.Status == ProjectDeliveryStatus.HandedOff).Select(r => r.Id).ToList(), ct);
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i] = rows[i] with
            {
                Number = total - newer - i,
                StillHeld = stillHeld.Contains(rows[i].Id),
                GatewaySteps = DeliveryGatewaySteps.Parse(rows[i].GatewayStepsJson),
            };
        }
        return rows;
    }

    /// <summary>
    /// Why the skipped apps in one delivery were skipped, for the deployment page's per-app
    /// rows. A run skips every app after the first failure whether or not it needed the
    /// failed one, so a row may only say "because it depends on" when the build's own
    /// manifests show that it does - directly or through another skipped app. The
    /// manifests are read from the stored <c>.app</c> files one at a time, only for the
    /// skipped apps, and only when asked (a row being opened), never on the list read.
    /// Returns null when the delivery has no failed app to point at (a run refused before
    /// its first upload skips everything with no app at fault) or does not exist.
    /// </summary>
    public async Task<DeliverySkipReasons?> GetSkipReasonsAsync(int deliveryId, CancellationToken ct = default)
    {
        var delivery = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { d.ProjectId, d.ProjectBuildId })
            .FirstOrDefaultAsync(ct);
        if (delivery is null) return null;
        await _access.EnsureCanViewAsync(delivery.ProjectId, ct);

        var results = await _db.OeProjectDeliveryResults.AsNoTracking()
            .Where(r => r.ProjectDeliveryId == deliveryId)
            .OrderBy(r => r.Ordering)
            .ToListAsync(ct);
        var failed = results.FirstOrDefault(r => r.Status is ProjectDeliveryResultStatus.Failed or ProjectDeliveryResultStatus.Refused);
        if (failed is null) return null;

        // Results line up with the delivery's artifacts by position (DeliveryArtifactsAsync).
        var artifacts = await DeliveryArtifactsAsync(delivery.ProjectBuildId, results, ct);

        // The failed app's id as the manifests know it (the artifact's, stamped from its
        // own manifest), and as Business Central reported it on the upload if it got
        // that far. The two agree in practice; either is enough to match a dependency.
        var blocked = new HashSet<Guid>();
        if (failed.Ordering < artifacts.Count && Guid.TryParse(artifacts[failed.Ordering]?.AppId, out var fromManifest))
        {
            blocked.Add(fromManifest);
        }
        if (Guid.TryParse(failed.AppId, out var fromUpload))
        {
            blocked.Add(fromUpload);
        }

        var dependents = new HashSet<int>();
        var readable = blocked.Count > 0;
        foreach (var skipped in results.Where(r => r.Status == ProjectDeliveryResultStatus.Skipped && r.Ordering > failed.Ordering))
        {
            if (!readable || skipped.Ordering >= artifacts.Count || artifacts[skipped.Ordering] is not { } skippedArtifact) { readable = false; break; }
            var bytes = await _db.OeProjectBuildArtifacts.AsNoTracking()
                .Where(a => a.Id == skippedArtifact.Id)
                .Select(a => a.Content)
                .FirstAsync(ct);
            var manifest = await Import.AppPackageReader.TryReadManifestAsync(bytes, ct);
            if (manifest is null) { readable = false; break; }

            // Dependency order means anything this app needs came before it, so one pass
            // in order carries a transitive dependency through.
            if (manifest.Dependencies.Any(dep => blocked.Contains(dep.AppId)))
            {
                dependents.Add(skipped.Ordering);
                blocked.Add(manifest.AppId);
            }
        }

        return new DeliverySkipReasons(failed.AppName, failed.AppVersion, readable ? dependents : null);
    }

    /// <summary>
    /// Gates a deployment-pipeline-keyed delivery read on its project's visibility —
    /// deliveries inherit it like everything else under a project. One that doesn't
    /// exist passes; the read below returns nothing on its own.
    /// </summary>
    private async Task EnsureCanViewReleasePipelineAsync(int releasePipelineId, CancellationToken ct)
    {
        var projectId = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId)
            .Select(r => (int?)r.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (projectId is { } id) await _access.EnsureCanViewAsync(id, ct);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task SaveResultAsync(OeProjectDelivery delivery, StringBuilder log, CancellationToken ct)
    {
        delivery.DiagnosticsLog = log.ToString();
        await _db.SaveChangesAsync(ct);
    }

    private async Task FailAsync(OeProjectDelivery delivery, StringBuilder log, string message, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        delivery.Status = ProjectDeliveryStatus.Failed;
        delivery.FailureMessage = message;
        delivery.FinishedAt = now;
        delivery.UpdatedAt = now;
        Append(log, "Deployment failed: " + message);
        delivery.DiagnosticsLog = log.ToString();
        SettleUnfinishedApps(delivery.Results, now);
        // Saved whatever the token says: on shutdown it is already cancelled, and a failure
        // that is never written leaves the row "installing" for the restart check (#1115).
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// What the apps a deployment never finished end up as. One still waiting was never
    /// sent. One that was uploading or installing may well have gone in: Business Central
    /// carries on installing whatever happens to us, so it is neither skipped nor failed -
    /// it is not confirmed, and the message says where to look (#1115).
    /// </summary>
    private static void SettleUnfinishedApps(IEnumerable<OeProjectDeliveryResult> results, DateTime now)
    {
        foreach (var r in results)
        {
            switch (r.Status)
            {
                case ProjectDeliveryResultStatus.Pending:
                    r.Status = ProjectDeliveryResultStatus.Skipped;
                    r.UpdatedAt = now;
                    break;
                case ProjectDeliveryResultStatus.Uploading:
                case ProjectDeliveryResultStatus.Installing:
                    r.Status = ProjectDeliveryResultStatus.Unconfirmed;
                    r.Message = InterruptedAppMessage;
                    r.FinishedAt = now;
                    r.UpdatedAt = now;
                    break;
            }
        }
    }

    internal const string InterruptedAppMessage =
        "Not confirmed: the deployment stopped while this app was on its way, and Business Central may still have installed it. Check the environment's installed apps.";

    private void Append(StringBuilder log, string line) => log.Append(LogLine(line));

    /// <summary>One line of a delivery's log as the run writes it: <c>HH:mm:ss  message</c>, UTC.</summary>
    private string LogLine(string line) =>
        _clock.GetUtcNow().UtcDateTime.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "  " + line + Environment.NewLine;

    /// <summary>The acting person's name for a history line, or "someone" once there is none to read.</summary>
    private async Task<string> CurrentUserNameAsync(CancellationToken ct)
    {
        var userId = _orgContext.CurrentUserId;
        if (userId is null) return "someone";
        var name = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.DisplayName)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(name) ? "someone" : name.Trim();
    }

    private static string Short(string message) => message.Length > 300 ? message[..300] : message;

    private static PlanValidationException Validation(string field, string message) =>
        new(new Dictionary<string, string> { [field] = message });
}

/// <summary>
/// The lines a prepared deployment (#934) writes into its delivery's log: where it came
/// from, and who approved or dismissed it or which build replaced it. Written for a
/// person reading the log, and never read back: what became of a prepared deployment is
/// its status, <see cref="OeProjectDelivery.CancelledByUserId"/>,
/// <see cref="OeProjectDelivery.DismissReason"/> and
/// <see cref="OeProjectDelivery.ReplacedByProjectBuildId"/>.
/// </summary>
public static class DeliveryProposalLog
{
    public static string Prepared(int buildId) =>
        $"Prepared from build #{buildId} when it succeeded. Nothing is sent until someone approves it.";

    public static string Approved(string who) => $"Approved by {who}.";

    public static string Dismissed(string who, string? reason) =>
        reason is null ? $"Dismissed by {who}." : $"Dismissed by {who}: {reason}";

    public static string Replaced(int newerBuildId) =>
        $"{ReplacedReason(newerBuildId)} before anyone approved it.";

    /// <summary>The first line of a deployment a new build started without approval (#1096).</summary>
    public static string DeployedWithoutApproval(int buildId, string who) =>
        $"Started by build #{buildId} when it succeeded, without waiting for approval, because the pipeline deploys to this sandbox automatically. Runs as {who}, who turned that on.";

    /// <summary>
    /// The first line of a deployment an AI assistant started (#1122). Only a production
    /// deployment skips anything: a person gets no confirmation step on a sandbox either (#1196).
    /// </summary>
    public static string StartedByAgent(string who, bool sandbox) => sandbox
        ? $"Started by an AI assistant acting for {who}."
        : $"Started by an AI assistant acting for {who}, without the confirmation step.";

    /// <summary>Why a pipeline set to deploy without approval prepared this one for approval instead.</summary>
    public static string NotDeployedWithoutApproval(string reason) =>
        $"Not deployed automatically: {reason}";

    /// <summary>What <see cref="OeProjectDelivery.DismissReason"/> holds for a replacement.</summary>
    public static string ReplacedReason(int newerBuildId) => $"Replaced by build #{newerBuildId}";
}

/// <summary>A deployment pipeline that deploys a new build without approval, and who it runs as (null once that account is gone).</summary>
public sealed record DeploymentWithoutApproval(int ReleasePipelineId, int? UserId);

/// <summary>When a rescheduled deployment should install. See <see cref="DeliveryService.RescheduleDeliveryAsync"/>.</summary>
public enum RescheduleTiming
{
    /// <summary>Right away: for an urgent fix.</summary>
    Now,

    /// <summary>At a time the person picks.</summary>
    AtTime,

    /// <summary>At the next opening of the environment's delivery window.</summary>
    DeliveryWindow,

    /// <summary>Uploaded right away; Business Central installs it with its next minor update.</summary>
    NextMinorUpdate,

    /// <summary>Uploaded right away; Business Central installs it with its next major update.</summary>
    NextMajorUpdate,
}

/// <summary>
/// What the Reschedule dialog can offer for one scheduled deployment.
/// </summary>
/// <param name="CurrentTiming">The timing it is on now, to open the dialog on.</param>
/// <param name="TimeZone">The customer's IANA zone, which the delivery window and a picked time are read in.</param>
/// <param name="NextWindowOpeningUtc">The next opening of the delivery window; null when the environment has none.</param>
/// <param name="LaterUpdateUnavailable">Why the next minor/major update can't be chosen; null when it can.</param>
public sealed record RescheduleOptions(
    int DeliveryId,
    int ReleasePipelineId,
    string EnvironmentName,
    DateTime ScheduledFor,
    RescheduleTiming CurrentTiming,
    string? TimeZone,
    TimeOnly? WindowStart,
    TimeOnly? WindowEnd,
    DateTime? NextWindowOpeningUtc,
    string? LaterUpdateUnavailable)
{
    /// <summary>The days the delivery window opens on.</summary>
    public DeliveryDays WindowDays { get; init; } = DeliveryDays.Every;

    /// <summary>The build the deployment installs.</summary>
    public int BuildId { get; init; }

    /// <summary>The environment's next Business Central update as last read: its version, "major"/"minor" as Microsoft spells it, and its date when one is set.</summary>
    public string? NextUpdateVersion { get; init; }
    public string? NextUpdateType { get; init; }
    public DateTime? NextUpdateDate { get; init; }

    /// <summary>True when the deployment installs with Force sync, which can drop data.</summary>
    public bool ForceSync { get; init; }

    /// <summary>
    /// True when Business Central already holds the apps for its next update: moving it
    /// cancels that copy and uploads the build again, as a new deployment.
    /// </summary>
    public bool HeldByBusinessCentral { get; init; }
}

/// <summary>
/// A pipeline deployment waiting to install on an environment: booked here
/// (<paramref name="HeldByBusinessCentral"/> false, runs at <paramref name="ScheduledFor"/>)
/// or handed to Business Central for a later update, holding <paramref name="AppId"/> at
/// <paramref name="AppVersion"/>.
/// </summary>
public sealed record WaitingDeployment(
    int DeliveryId,
    int ReleasePipelineId,
    string PipelineName,
    int BuildId,
    bool HeldByBusinessCentral,
    DateTime ScheduledFor,
    string DeploymentSchedule,
    Guid? AppId,
    string? AppVersion);

/// <summary>
/// A delivery for the history list, with its per-app rows resolved for display.
/// <c>list_deployments</c> hands this row to agents as it is, so the build's id carries
/// the name the other tools use for it on the wire (#1344).
/// </summary>
public sealed record DeliveryHistoryRow(
    int Id,
    [property: JsonPropertyName("buildId")] int ProjectBuildId,
    string Status,
    string EnvironmentName,
    DateTime ScheduledFor,
    bool ScheduledOutsideWindow,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    string? FailureMessage,
    string? TriggeredByName,
    IReadOnlyList<DeliveryAppRow> Apps)
{
    /// <summary>The deployment's position in its pipeline's history, 1 for the first. Display only (#929); not stored.</summary>
    public int Number { get; init; }

    /// <summary>When the worker took the row.</summary>
    public DateTime? ClaimedAt { get; init; }

    /// <summary>When the first app's upload was accepted and installing began. Null for rows written before it was recorded.</summary>
    public DateTime? InstallStartedAt { get; init; }

    /// <summary>The install timing the delivery was made with (snapshot).</summary>
    public string DeploymentSchedule { get; init; } = string.Empty;

    /// <summary>The schema-sync mode the delivery was made with (snapshot).</summary>
    public string SchemaSyncMode { get; init; } = string.Empty;

    /// <summary>Who cancelled it. Null unless cancelled, and for cancellations before this was recorded.</summary>
    public string? CancelledByName { get; init; }

    /// <summary>True when a new build started it without waiting for approval (#1096).</summary>
    public bool DeployedWithoutApproval { get; init; }

    /// <summary>
    /// A handed-off deployment whose app Business Central is still holding for a later
    /// update, so it can be rescheduled (#1097). False once it has installed or a later run
    /// replaced it.
    /// </summary>
    public bool StillHeld { get; init; }

    /// <summary>The branch the deployed build was made from, when it was built here.</summary>
    public string? BuildBranch { get; init; }

    /// <summary>The GitHub release tag the build was staged from, for a release-sourced pipeline.</summary>
    public string? BuildReleaseTag { get; init; }

    /// <summary>The run's secret-free log, <c>HH:mm:ss  message</c> lines in UTC. Null until the run starts.</summary>
    /// <summary>
    /// The run's own log, for the page's diagnostics block. Kept out of the MCP
    /// serialisation: list_deployments would otherwise carry every run's log on
    /// every call, and an assistant that needs it has the failure text and the
    /// per-app results already.
    /// </summary>
    [JsonIgnore]
    public string? DiagnosticsLog { get; init; }

    /// <summary>True while the delivery is still working (so the page keeps polling).</summary>
    public bool IsLive => !ProjectDeliveryStatus.IsTerminal(Status);

    /// <summary>True while a worker is actively publishing — the page polls only for these (a far-future scheduled row needn't poll).</summary>
    public bool IsActive => Status is ProjectDeliveryStatus.Claimed or ProjectDeliveryStatus.Uploading or ProjectDeliveryStatus.Installing;

    /// <summary>True for a delivery waiting for its scheduled time — the cancellable/reschedulable state.</summary>
    public bool IsScheduled => Status == ProjectDeliveryStatus.Scheduled;

    /// <summary>A deployment the pipeline prepared from a new build, waiting for someone to approve it (#934).</summary>
    [JsonIgnore]
    public bool IsProposed => Status == ProjectDeliveryStatus.Proposed;

    /// <summary>
    /// A prepared deployment set aside before anyone approved it (#934): dismissed by a
    /// person (<see cref="CancelledByName"/>) or replaced by a newer build
    /// (<see cref="ReplacedByBuildId"/>). It never ran, so it is history rather than "the
    /// last deployment".
    /// </summary>
    [JsonIgnore]
    public bool IsDismissed => Status == ProjectDeliveryStatus.Dismissed;

    /// <summary>For a dismissed prepared deployment: the reason given, or "Replaced by build #N". Null otherwise, or when no reason was given.</summary>
    public string? DismissReason { get; init; }

    /// <summary>For a prepared deployment a newer build replaced: that build's id. Null otherwise.</summary>
    public int? ReplacedByBuildId { get; init; }

    /// <summary>
    /// On-premises: whether the gateway restarted the service tiers after installing (#1367).
    /// Null online, where there are none to restart. <see cref="GatewaySteps"/> says tier by tier.
    /// </summary>
    public bool? TiersRestarted { get; init; }

    /// <summary>
    /// On-premises (#1368): the customer's before script, each service tier's restart and
    /// the after script, in the order the gateway ran them. Empty online and for a
    /// gateway that does not report them.
    /// </summary>
    public IReadOnlyList<DeliveryGatewayStep> GatewaySteps { get; init; } = [];

    /// <summary>The stored form of <see cref="GatewaySteps"/>, read by the query and parsed after it.</summary>
    [JsonIgnore]
    public string? GatewayStepsJson { get; init; }
}

/// <summary>One app's outcome within a delivery, for the history's per-app breakdown.</summary>
public sealed record DeliveryAppRow(string AppName, string AppVersion, string Status, string? Message)
{
    /// <summary>The app id Business Central read from the upload. Null before the upload.</summary>
    public string? AppId { get; init; }

    /// <summary>The Business Central install operation, for finding the install in the admin center.</summary>
    public Guid? OperationId { get; init; }

    /// <summary>The version installed before the run. Null when the app was new to the environment, or the row predates the recording.</summary>
    public string? PreviousVersion { get; init; }

    /// <summary>When this app's upload began.</summary>
    public DateTime? StartedAt { get; init; }

    /// <summary>When this app reached its outcome.</summary>
    public DateTime? FinishedAt { get; init; }

    /// <summary>A shared extension the build was compiled against, installed ahead of the build's own apps (#1871).</summary>
    public bool IsSharedExtension { get; init; }
}

/// <summary>
/// Why a delivery's skipped apps were skipped: the app that failed, and which of the
/// skipped apps (by publish order) depend on it. <see cref="DependentOrderings"/> is null
/// when the build's manifests could not be read, and the page then says only that the
/// app was skipped after the failure.
/// </summary>
public sealed record DeliverySkipReasons(string FailedAppName, string FailedAppVersion, IReadOnlySet<int>? DependentOrderings);
