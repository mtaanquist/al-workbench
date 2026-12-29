using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;

using ALDevToolbox.Domain.ValueObjects.ObjectExplorer;
using ALDevToolbox.Services.Gateways;
using ALDevToolbox.Services.Notifications;
using ALDevToolbox.Services.ObjectExplorer.Bc;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Tools;

namespace ALDevToolbox.Services.ObjectExplorer.Delivery;

/// <summary>
/// CRUD over <see cref="OeReleasePipeline"/> — the reusable "where + how" of a deploy
/// that draws a <see cref="OePipeline"/> (build) pipeline's artifacts and targets one
/// <see cref="OeProjectEnvironment"/>. A build pipeline can feed several release
/// pipelines (build-once-deploy-many). Management rights come from the parent
/// project's owner via <see cref="ProjectAccess"/>. Org-scoped via the EF query
/// filter; mutations run inside an authenticated request. Validation throws
/// <see cref="PlanValidationException"/> with field-keyed errors. Deploying a build
/// is <see cref="DeliveryService"/>'s job. See <c>.design/saas-delivery.md</c>.
/// </summary>
public sealed class ReleasePipelineService
{
    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ProjectAccess _access;
    private readonly ToolEnablement _tools;
    private readonly ILogger<ReleasePipelineService> _logger;

    public ReleasePipelineService(AppDbContext db, IOrganizationContext orgContext, ProjectAccess access, ToolEnablement tools, ILogger<ReleasePipelineService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _access = access;
        _tools = tools;
        _logger = logger;
    }

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organization in scope; release-pipeline mutation called outside an authenticated request.");

    /// <summary>
    /// True when the current user may manage <paramref name="releasePipelineId"/> — i.e.
    /// they may manage its parent project (owner, org Admin / SiteAdmin, everyone on a
    /// Public one, or its teams). False when
    /// the deployment pipeline no longer exists.
    /// </summary>
    public async Task<bool> CanManageAsync(int releasePipelineId, CancellationToken ct = default)
    {
        var owner = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId && r.DeletedAt == null)
            .Select(r => new { r.ProjectId, OwnerId = r.Project!.CreatedByUserId })
            .FirstOrDefaultAsync(ct);
        return owner is not null && await _access.CanManageAsync(owner.ProjectId, owner.OwnerId, ct);
    }

    /// <summary>
    /// Of <paramref name="projectIds"/>, the ones the current user may manage: what the
    /// deployment pipelines list asks once, so it offers Disable and Enable only on rows
    /// the person can act on. The service re-checks on every write.
    /// </summary>
    public async Task<HashSet<int>> ListManageableProjectIdsAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct = default)
    {
        if (projectIds.Count == 0) return [];
        var manageable = ProjectAccess.ManageProjectPredicate(await _access.GetSnapshotAsync(ct));
        var ids = await _db.OeProjects.AsNoTracking()
            .Where(p => projectIds.Contains(p.Id))
            .Where(manageable)
            .Select(p => p.Id)
            .ToListAsync(ct);
        return ids.ToHashSet();
    }

    /// <summary>
    /// Active deployment pipelines for the current org, optionally scoped to one project,
    /// each with its target environment and source build-pipeline name resolved for
    /// display. Ordered by name. Archived ones are left out unless
    /// <paramref name="includeArchived"/> (#1466).
    /// </summary>
    public async Task<List<ReleasePipelineRow>> ListReleasePipelinesAsync(
        int? projectId = null, bool includeArchived = false, CancellationToken ct = default)
    {
        var query = _db.OeReleasePipelines.AsNoTracking().Where(r => r.DeletedAt == null && r.Project!.DeletedAt == null);
        if (!includeArchived) query = query.Where(r => r.ArchivedAt == null);
        if (projectId is { } pid)
        {
            await _access.EnsureCanViewAsync(pid, ct);
            query = query.Where(r => r.ProjectId == pid);
        }
        else
        {
            // A deployment pipeline inherits its project's visibility.
            var visible = ProjectAccess.VisibleProjectPredicate(await _access.GetSnapshotAsync(ct));
            query = query.Where(r => _db.OeProjects.Where(visible).Any(v => v.Id == r.ProjectId));
        }

        return await query
            .OrderBy(r => r.Name)
            .Select(r => new ReleasePipelineRow(
                r.Id,
                r.ProjectId,
                r.Project!.Name,
                r.Name,
                r.BuildPipelineId,
                r.BuildPipeline != null ? r.BuildPipeline.Name : string.Empty,
                r.ProjectEnvironmentId,
                r.ProjectEnvironment!.Name,
                r.ProjectEnvironment.Type,
                r.ProjectEnvironment.MissingSince != null,
                r.DeploymentSchedule,
                r.SchemaSyncMode,
                r.ArtifactSource,
                r.GithubReleaseRepositoryId,
                r.GithubReleaseRepository != null ? r.GithubReleaseRepository.DisplayName : null,
                r.ProjectEnvironment.Status,
                r.PrepareReleaseOnNewBuild)
            {
                DeployWithoutApproval = r.DeployWithoutApproval,
                RestrictBranch = r.RestrictBranch,
                AllowedBranch = r.AllowedBranch,
                NameIsCustom = r.NameIsCustom,
                BuildPipelineDeleted = r.BuildPipeline != null && r.BuildPipeline.DeletedAt != null,
                Disabled = r.DisabledAt != null,
                BuildPipelineDisabled = r.BuildPipeline != null && r.BuildPipeline.DisabledAt != null,
                TargetIsOnPremises = r.ProjectEnvironment.Kind == OeEnvironmentKind.OnPremises,
                UnpublishPrevious = r.UnpublishPrevious,
                InstallSharedExtensions = r.InstallSharedExtensions,
                Archived = r.ArchivedAt != null,
            })
            .ToListAsync(ct);
    }

    /// <summary>
    /// <see cref="ListReleasePipelinesAsync"/> for the whole org, with each row's
    /// deliveries summed up for the Deployment pipelines list: the newest finished deployment, the
    /// one running now (with how far through its apps it is, and how long the last
    /// successful one here took), the next one waiting for its time, and Microsoft's
    /// next update for the target environment. A fixed handful of queries for the
    /// whole list, never one per row - the page re-reads this every two seconds
    /// while something is shipping. See <c>.design/saas-delivery.md</c>.
    /// </summary>
    public async Task<List<ReleasePipelineRow>> ListReleasePipelineOverviewAsync(bool includeArchived = false, CancellationToken ct = default)
    {
        var rows = await ListReleasePipelinesAsync(null, includeArchived, ct);
        if (rows.Count == 0) return rows;

        var pipelineIds = rows.Select(r => r.Id).ToList();
        var deliveries = _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => pipelineIds.Contains(d.ReleasePipelineId));

        // The newest deployment that has finished, one way or another. Ordered by when it
        // finished rather than by id: a deployment scheduled for tonight is created before
        // one deployed right now, and finishes after it.
        // A dismissed prepared deployment (#934) is left out on purpose: it never was a
        // deployment, and would read as the last one every time a newer build came along.
        var latest = await deliveries
            .Where(d => d.Status == ProjectDeliveryStatus.Deployed
                        || d.Status == ProjectDeliveryStatus.Failed
                        || d.Status == ProjectDeliveryStatus.Cancelled
                        || d.Status == ProjectDeliveryStatus.HandedOff)
            .GroupBy(d => d.ReleasePipelineId)
            .Select(g => g
                .OrderByDescending(d => d.FinishedAt ?? d.UpdatedAt)
                .ThenByDescending(d => d.Id)
                .Select(d => new
                {
                    d.ReleasePipelineId,
                    d.Id,
                    d.Status,
                    At = d.FinishedAt ?? d.UpdatedAt,
                    d.DeploymentSchedule,
                    FailedApp = d.Results
                        .Where(r => r.Status == ProjectDeliveryResultStatus.Failed || r.Status == ProjectDeliveryResultStatus.Refused)
                        .OrderBy(r => r.Ordering)
                        .Select(r => r.AppName)
                        .FirstOrDefault(),
                })
                .First())
            .ToListAsync(ct);

        // What is shipping right now. Few rows by nature, so the per-app states come
        // back whole and are counted here.
        var live = await deliveries
            .Where(d => d.Status == ProjectDeliveryStatus.Claimed
                        || d.Status == ProjectDeliveryStatus.Uploading
                        || d.Status == ProjectDeliveryStatus.Installing)
            .OrderBy(d => d.Id)
            .Select(d => new
            {
                d.ReleasePipelineId,
                d.Id,
                d.Status,
                StartedAt = d.StartedAt ?? d.ClaimedAt,
                Apps = d.Results.OrderBy(r => r.Ordering).Select(r => r.Status).ToList(),
            })
            .ToListAsync(ct);

        // How long the last successful deployment took, for the live band's "the last
        // deployment here took 6 minutes". Only asked for pipelines that are shipping.
        var livePipelineIds = live.Select(l => l.ReleasePipelineId).Distinct().ToList();
        var previous = new Dictionary<int, TimeSpan>();
        if (livePipelineIds.Count > 0)
        {
            var took = await deliveries
                .Where(d => livePipelineIds.Contains(d.ReleasePipelineId)
                            && d.Status == ProjectDeliveryStatus.Deployed
                            && d.StartedAt != null && d.FinishedAt != null)
                .GroupBy(d => d.ReleasePipelineId)
                .Select(g => g
                    .OrderByDescending(d => d.FinishedAt)
                    .Select(d => new { d.ReleasePipelineId, d.StartedAt, d.FinishedAt })
                    .First())
                .ToListAsync(ct);
            foreach (var t in took) previous[t.ReleasePipelineId] = t.FinishedAt!.Value - t.StartedAt!.Value;
        }

        // The next deployment waiting for its time.
        var next = await deliveries
            .Where(d => d.Status == ProjectDeliveryStatus.Scheduled)
            .GroupBy(d => d.ReleasePipelineId)
            .Select(g => g
                .OrderBy(d => d.ScheduledFor)
                .ThenBy(d => d.Id)
                .Select(d => new
                {
                    d.ReleasePipelineId,
                    d.Id,
                    d.ScheduledFor,
                    d.ScheduledOutsideWindow,
                    By = d.TriggeredByUser != null ? d.TriggeredByUser.DisplayName : null,
                })
                .First())
            .ToListAsync(ct);

        // The deployment waiting for approval (#934). A newer build replaces an older one,
        // so there is at most one per pipeline; the newest wins if two ever overlap.
        var proposed = await deliveries
            .Where(d => d.Status == ProjectDeliveryStatus.Proposed)
            .GroupBy(d => d.ReleasePipelineId)
            .Select(g => g
                .OrderByDescending(d => d.Id)
                .Select(d => new { d.ReleasePipelineId, d.Id, d.ProjectBuildId, d.CreatedAt })
                .First())
            .ToListAsync(ct);

        // Microsoft's next update for each target, as last mirrored: a deployment handed
        // to Business Central for "the next update" installs then.
        var environmentIds = rows.Select(r => r.ProjectEnvironmentId).Distinct().ToList();
        var updates = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => environmentIds.Contains(e.Id) && e.BcNextUpdateVersion != null)
            .Select(e => new { e.Id, e.BcNextUpdateDate, Version = e.BcNextUpdateVersion!, e.BcNextUpdateType })
            .ToListAsync(ct);

        // Whether Business Central still holds a handed-off last deployment, so the list
        // offers Reschedule only where there is something left to move.
        var stillHeld = await HeldInstalls.StillHeldAsync(_db,
            latest.Where(l => l.Status == ProjectDeliveryStatus.HandedOff).Select(l => l.Id).ToList(), ct);

        var latestBy = latest.ToDictionary(l => l.ReleasePipelineId);
        var liveBy = live.GroupBy(l => l.ReleasePipelineId).ToDictionary(g => g.Key, g => g.First());
        var nextBy = next.ToDictionary(n => n.ReleasePipelineId);
        var proposedBy = proposed.ToDictionary(p => p.ReleasePipelineId);
        var updateBy = updates.ToDictionary(u => u.Id);

        return rows.Select(r => r with
        {
            LastDelivery = latestBy.TryGetValue(r.Id, out var l)
                ? new ReleasePipelineLastDelivery(l.Id, l.Status, l.At, l.FailedApp, l.DeploymentSchedule)
                {
                    StillHeld = stillHeld.Contains(l.Id),
                }
                : null,
            LiveDelivery = liveBy.TryGetValue(r.Id, out var v)
                ? ReleasePipelineLiveDelivery.From(v.Id, v.Status, v.StartedAt, v.Apps,
                    previous.TryGetValue(r.Id, out var took) ? took : null)
                : null,
            NextDelivery = nextBy.TryGetValue(r.Id, out var n)
                ? new ReleasePipelineNextDelivery(n.Id, n.ScheduledFor, n.ScheduledOutsideWindow, n.By)
                : null,
            ProposedDelivery = proposedBy.TryGetValue(r.Id, out var p)
                ? new ReleasePipelineProposedDelivery(p.Id, p.ProjectBuildId, p.CreatedAt)
                : null,
            EnvironmentNextUpdate = updateBy.TryGetValue(r.ProjectEnvironmentId, out var u)
                ? new EnvironmentNextUpdate(u.BcNextUpdateDate, u.Version, u.BcNextUpdateType)
                : null,
        }).ToList();
    }

    /// <summary>
    /// The deployments prepared from a new build and waiting for someone to approve them
    /// (#934), across one solution's active deployment pipelines, by pipeline name.
    /// For the solution page's "1 deployment waiting for approval". Gated on the solution's
    /// visibility like the rest of its reads.
    /// </summary>
    public async Task<List<ReleaseWaitingForApproval>> ListWaitingForApprovalAsync(int projectId, CancellationToken ct = default)
    {
        await _access.EnsureCanViewAsync(projectId, ct);
        return await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ProjectId == projectId
                        && d.Status == ProjectDeliveryStatus.Proposed
                        && d.ReleasePipeline!.DeletedAt == null)
            .OrderBy(d => d.ReleasePipeline!.Name).ThenBy(d => d.Id)
            .Select(d => new ReleaseWaitingForApproval(d.ReleasePipelineId, d.ReleasePipeline!.Name, d.Id, d.ProjectBuildId))
            .ToListAsync(ct);
    }

    /// <summary>
    /// What the pipeline editor needs to know about a linked on-premises target before it
    /// offers anything: whether the customer's gateway settings let a deployment use Force
    /// sync, which tier publishes, and anything that would refuse a deployment now. Null
    /// when the environment is not an on-premises one of <paramref name="projectId"/>.
    /// </summary>
    public async Task<OnPremisesTargetInfo?> GetOnPremisesTargetAsync(int projectId, int environmentId, CancellationToken ct = default)
    {
        await _access.EnsureCanViewAsync(projectId, ct);
        var belongs = await _db.OeProjectEnvironments.AsNoTracking()
            .AnyAsync(e => e.Id == environmentId && e.ProjectId == projectId, ct);
        if (!belongs) return null;
        if (await OnPremisesDeployFacts.LoadAsync(_db, environmentId, ct) is not { } facts) return null;
        var (machine, instance) = facts.PublishingTier;
        return new OnPremisesTargetInfo(
            facts.TierName,
            $"{machine} / {instance}",
            facts.GatewayName,
            facts.GatewayStatusAt(DateTime.UtcNow),
            facts.EnvironmentUnlinked,
            facts.AllowForceSync,
            facts.PolicyRefusal,
            facts.GatewayLastSeenAt);
    }

    /// <summary>A single active deployment pipeline, or null when not found in this org.</summary>
    public async Task<OeReleasePipeline?> GetReleasePipelineAsync(int id, CancellationToken ct = default)
    {
        await EnsureCanViewReleasePipelineAsync(id, ct);
        return await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == id && r.DeletedAt == null)
            .Include(r => r.Project)
            .Include(r => r.BuildPipeline)
            .Include(r => r.GithubReleaseRepository)
            .Include(r => r.ProjectEnvironment)
            .Include(r => r.DeployWithoutApprovalByUser)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Creates a deployment pipeline under a project, disabled until someone enables it. Returns the new id.</summary>
    public async Task<int> CreateReleasePipelineAsync(ReleasePipelineInput input, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var v = await ValidateAsync(input, existing: null, ct);

        if (v.DeployWithoutApproval) await EnsureStepUpToDeployWithoutApprovalAsync(ct);

        var now = DateTime.UtcNow;
        var pipeline = new OeReleasePipeline
        {
            OrganizationId = orgId,
            ProjectId = input.ProjectId,
            CreatedByUserId = _orgContext.CurrentUserId,
            Name = v.Name,
            NameIsCustom = v.NameIsCustom,
            ArtifactSource = v.ArtifactSource,
            BuildPipelineId = v.BuildPipelineId,
            GithubReleaseRepositoryId = v.GithubReleaseRepositoryId,
            ProjectEnvironmentId = input.ProjectEnvironmentId,
            DeploymentSchedule = v.DeploymentSchedule,
            SchemaSyncMode = v.SchemaSyncMode,
            PrepareReleaseOnNewBuild = v.PrepareReleaseOnNewBuild,
            DeployWithoutApproval = v.DeployWithoutApproval,
            DeployWithoutApprovalByUserId = v.DeployWithoutApproval ? _orgContext.CurrentUserId : null,
            RestrictBranch = v.RestrictBranch,
            AllowedBranch = v.AllowedBranch,
            UnpublishPrevious = v.UnpublishPrevious,
            InstallSharedExtensions = v.InstallSharedExtensions,
            // A new pipeline starts disabled (#1852), so nothing deploys through it while
            // it is being set up; someone enables it on its page once it is right.
            DisabledAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.OeReleasePipelines.Add(pipeline);
        await SaveTranslatingNameClashAsync(ct);

        _logger.LogInformation("Created deployment pipeline {ReleasePipelineId} ({Name}) for project {ProjectId} → environment {EnvironmentId}.",
            pipeline.Id, v.Name, input.ProjectId, input.ProjectEnvironmentId);
        return pipeline.Id;
    }

    /// <summary>Updates a deployment pipeline's source, target and modes, and the name that follows from them.</summary>
    public async Task UpdateReleasePipelineAsync(int id, ReleasePipelineInput input, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var pipeline = await _db.OeReleasePipelines
            .FirstOrDefaultAsync(r => r.Id == id && r.DeletedAt == null, ct)
            ?? throw Validation("ReleasePipeline", "This deployment pipeline no longer exists.");
        if (pipeline.ArchivedAt is not null) throw Validation("ReleasePipeline", ArchivedRefusal);

        // A deployment pipeline can't move between projects; validate against its own.
        var v = await ValidateAsync(input with { ProjectId = pipeline.ProjectId }, existing: pipeline, ct);
        if (v.DeployWithoutApproval) await EnsureStepUpToDeployWithoutApprovalAsync(ct);

        pipeline.Name = v.Name;
        pipeline.NameIsCustom = v.NameIsCustom;
        pipeline.ArtifactSource = v.ArtifactSource;
        pipeline.BuildPipelineId = v.BuildPipelineId;
        pipeline.GithubReleaseRepositoryId = v.GithubReleaseRepositoryId;
        pipeline.ProjectEnvironmentId = input.ProjectEnvironmentId;
        pipeline.DeploymentSchedule = v.DeploymentSchedule;
        pipeline.SchemaSyncMode = v.SchemaSyncMode;
        pipeline.PrepareReleaseOnNewBuild = v.PrepareReleaseOnNewBuild;
        // Whoever saves the pipeline with it on is the person it runs as from now on:
        // the settings those deployments follow are then theirs, and a pipeline whose
        // person lost access is put right by someone who has it simply saving it.
        pipeline.DeployWithoutApproval = v.DeployWithoutApproval;
        pipeline.DeployWithoutApprovalByUserId = v.DeployWithoutApproval ? _orgContext.CurrentUserId : null;
        pipeline.RestrictBranch = v.RestrictBranch;
        pipeline.AllowedBranch = v.AllowedBranch;
        pipeline.UnpublishPrevious = v.UnpublishPrevious;
        pipeline.InstallSharedExtensions = v.InstallSharedExtensions;
        pipeline.UpdatedAt = DateTime.UtcNow;
        await SaveTranslatingNameClashAsync(ct);
        _logger.LogInformation("Updated deployment pipeline {ReleasePipelineId} ({Name}).", pipeline.Id, v.Name);
    }

    /// <summary>
    /// Saving a pipeline with "deploy without approval" on makes the saver the person its
    /// later deployments run as, which spends the customer's Business Central credential
    /// as deploying does, so it takes the same step-up rule (#1127). Every such save asks,
    /// not only the first: each one hands the deployments to whoever saved it.
    /// </summary>
    private Task EnsureStepUpToDeployWithoutApprovalAsync(CancellationToken ct) =>
        _tools.EnsureStepUpAsync(Domain.Tools.ToolKey.Releases, ct);

    /// <summary>
    /// Disables or enables a deployment pipeline. A disabled pipeline deploys nothing: no
    /// deployment can be made or approved through it, new builds are neither prepared nor
    /// deployed, and what it still had waiting is set aside the way deleting does, so a
    /// booked install does not run the moment it is enabled again. Its settings and history
    /// stay (#1131). Anyone who may manage the solution may do it. Doing it twice changes
    /// nothing.
    /// </summary>
    public async Task SetReleasePipelineDisabledAsync(int id, bool disabled, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var pipeline = await _db.OeReleasePipelines
            .FirstOrDefaultAsync(r => r.Id == id && r.DeletedAt == null, ct)
            ?? throw Validation("ReleasePipeline", "This deployment pipeline no longer exists.");

        var ownerId = await _db.OeProjects.AsNoTracking()
            .Where(p => p.Id == pipeline.ProjectId)
            .Select(p => p.CreatedByUserId)
            .FirstOrDefaultAsync(ct);
        await _access.EnsureCanManageAsync(pipeline.ProjectId, ownerId, ct);

        if ((pipeline.DisabledAt is not null) == disabled) return;
        // An archived pipeline stays disabled: everything that keeps a disabled pipeline
        // from deploying is what keeps an archived one from deploying.
        if (!disabled && pipeline.ArchivedAt is not null) throw Validation("ReleasePipeline", ArchivedRefusal);
        if (disabled)
        {
            await StopAsync(pipeline, (p, now) => p.DisabledAt = now, DisabledPipelineReason, "disabled", ct);
        }
        else
        {
            pipeline.DisabledAt = null;
            pipeline.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        _logger.LogInformation("{Action} deployment pipeline {ReleasePipelineId} as user {UserId}.",
            disabled ? "Disabled" : "Enabled", id, _orgContext.CurrentUserId);
    }

    /// <summary>
    /// Archives or restores a deployment pipeline (#1466). Only a disabled pipeline can be
    /// archived; it then leaves the active lists, frees its name and no longer holds on to
    /// its build pipeline, while its page and its deployment history stay. Restoring brings
    /// it back still disabled, and is refused while another pipeline in the solution has
    /// its name. Anyone who may manage the solution may do either, as with disabling.
    /// Doing it twice changes nothing.
    /// </summary>
    public async Task SetReleasePipelineArchivedAsync(int id, bool archived, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var pipeline = await _db.OeReleasePipelines
            .FirstOrDefaultAsync(r => r.Id == id && r.DeletedAt == null, ct)
            ?? throw Validation("ReleasePipeline", "This deployment pipeline no longer exists.");

        var ownerId = await _db.OeProjects.AsNoTracking()
            .Where(p => p.Id == pipeline.ProjectId)
            .Select(p => p.CreatedByUserId)
            .FirstOrDefaultAsync(ct);
        await _access.EnsureCanManageAsync(pipeline.ProjectId, ownerId, ct);

        if ((pipeline.ArchivedAt is not null) == archived) return;
        if (archived && pipeline.DisabledAt is null)
        {
            throw Validation("ReleasePipeline", "Disable this deployment pipeline before archiving it.");
        }
        if (!archived && await NameTakenAsync(pipeline.ProjectId, pipeline.Id, pipeline.Name, ct))
        {
            throw Validation("ReleasePipeline",
                RestoreNameClash(pipeline.Name));
        }

        var now = DateTime.UtcNow;
        pipeline.ArchivedAt = archived ? now : null;
        pipeline.UpdatedAt = now;
        try
        {
            await SaveTranslatingNameClashAsync(ct);
        }
        catch (PlanValidationException ex) when (ex.Errors.ContainsKey("Name"))
        {
            // A pipeline took the name between the check above and this save. There is no
            // name to type on Restore, so say it the way the check does.
            throw Validation("ReleasePipeline",
                RestoreNameClash(pipeline.Name));
        }
        _logger.LogInformation("{Action} deployment pipeline {ReleasePipelineId} as user {UserId}.",
            archived ? "Archived" : "Restored", id, _orgContext.CurrentUserId);
    }

    private static string RestoreNameClash(string name) =>
        $"Another deployment pipeline in this solution is called \"{name}\" now. Archive that one, or change its setup so it gets another name, before restoring this one.";

    /// <summary>What changing an archived pipeline is refused with: it has to come back first.</summary>
    internal const string ArchivedRefusal = "This deployment pipeline is archived. Restore it first.";

    /// <summary>
    /// Marks <paramref name="pipeline"/> stopped (disabled) and sets aside what it still had
    /// waiting, in one transaction: scheduled deployments are cancelled and prepared ones
    /// dismissed, each by compare-and-set so a deployment a worker already claimed runs on
    /// (#1108). Deployments already handed to Business Central are held there and stay
    /// booked; <see cref="CountWaitingDeploymentsAsync"/> lets the confirmation say so.
    /// </summary>
    private async Task StopAsync(
        OeReleasePipeline pipeline, Action<OeReleasePipeline, DateTime> mark, string reason, string verb, CancellationToken ct)
    {
        var id = pipeline.Id;
        var userId = _orgContext.CurrentUserId;
        var now = DateTime.UtcNow;

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        mark(pipeline, now);
        pipeline.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);

        // Prepared ones first: one approved in between becomes scheduled, and the next
        // pass still catches it. Anything that slips past both (a deployment made or
        // prepared while this commits) is set aside the same way by the scheduler's sweep.
        var dismissed = await _db.OeProjectDeliveries
            .Where(d => d.ReleasePipelineId == id && d.Status == ProjectDeliveryStatus.Proposed)
            .Select(d => d.Id)
            .ToListAsync(ct);
        dismissed = await SetAsideForStoppedPipelineAsync(_db, dismissed, ProjectDeliveryStatus.Proposed, reason, userId, now, ct);

        var cancelled = await _db.OeProjectDeliveries
            .Where(d => d.ReleasePipelineId == id && d.Status == ProjectDeliveryStatus.Scheduled)
            .Select(d => d.Id)
            .ToListAsync(ct);
        cancelled = await SetAsideForStoppedPipelineAsync(_db, cancelled, ProjectDeliveryStatus.Scheduled, reason, userId, now, ct);
        await tx.CommitAsync(ct);

        // A deployment waiting on a stopped pipeline can no longer be approved from anywhere.
        await NotificationSubject.MarkDoneAsync(
            _db, dismissed.Select(NotificationSubject.Delivery).ToList(), now, _logger, ct);
        foreach (var deliveryId in cancelled)
        {
            _logger.LogInformation("Cancelled scheduled delivery {DeliveryId} because its deployment pipeline {ReleasePipelineId} was {Verb}.", deliveryId, id, verb);
        }
        foreach (var deliveryId in dismissed)
        {
            _logger.LogInformation("Dismissed prepared delivery {DeliveryId} because its deployment pipeline {ReleasePipelineId} was {Verb}.", deliveryId, id, verb);
        }
    }

    /// <summary>
    /// Sets aside deployments of a stopped (deleted or disabled) pipeline: each of
    /// <paramref name="ids"/> still <paramref name="from"/> is dismissed (prepared) or
    /// cancelled (scheduled) with <paramref name="reason"/>, and its apps are marked as not
    /// sent. Each one moves only if it is still in the state it was read in, so a deployment
    /// a worker claimed in between runs on rather than being cancelled under it. Shared by
    /// the delete and disable and by the scheduler's backstop
    /// (<see cref="DeliveryService.EnqueueDueDeliveriesAsync"/>) so both leave the same
    /// record (#1179). Returns the ids it moved; closing the approval requests of the
    /// dismissed ones is the caller's, once any transaction has committed.
    /// </summary>
    internal static async Task<List<int>> SetAsideForStoppedPipelineAsync(
        AppDbContext db, IReadOnlyList<int> ids, string from, string reason, int? byUserId, DateTime now, CancellationToken ct)
    {
        var to = from switch
        {
            ProjectDeliveryStatus.Proposed => ProjectDeliveryStatus.Dismissed,
            ProjectDeliveryStatus.Scheduled => ProjectDeliveryStatus.Cancelled,
            _ => throw new ArgumentOutOfRangeException(nameof(from), from, "Only prepared and scheduled deployments are set aside."),
        };
        var dismissReason = to == ProjectDeliveryStatus.Dismissed ? reason : null;
        var line = now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                   + "  " + reason + "." + Environment.NewLine;

        var moved = new List<int>(ids.Count);
        foreach (var deliveryId in ids)
        {
            var changed = await db.OeProjectDeliveries
                .Where(d => d.Id == deliveryId && d.Status == from)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(d => d.Status, to)
                    .SetProperty(d => d.CancelledByUserId, byUserId)
                    .SetProperty(d => d.DismissReason, dismissReason)
                    .SetProperty(d => d.FinishedAt, now)
                    .SetProperty(d => d.DiagnosticsLog, d => (d.DiagnosticsLog ?? string.Empty) + line)
                    .SetProperty(d => d.UpdatedAt, now), ct);
            if (changed > 0) moved.Add(deliveryId);
        }
        if (moved.Count > 0)
        {
            await db.OeProjectDeliveryResults
                .Where(r => moved.Contains(r.ProjectDeliveryId) && r.Status == ProjectDeliveryResultStatus.Pending)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.Status, ProjectDeliveryResultStatus.Skipped)
                    .SetProperty(r => r.Message, "Not sent: " + reason.ToLowerInvariant() + ".")
                    .SetProperty(r => r.UpdatedAt, now), ct);
        }
        return moved;
    }

    /// <summary>Why a deployment was set aside when its pipeline was deleted, for its history.</summary>
    internal const string DeletedPipelineReason = "The deployment pipeline was deleted";

    /// <summary>Why a deployment was set aside when its pipeline was disabled, for its history.</summary>
    internal const string DisabledPipelineReason = "The deployment pipeline was disabled";

    /// <summary>Why a deployment was set aside when its solution was deleted, for its history (#1229).</summary>
    internal const string DeletedSolutionReason = "The solution was deleted";

    /// <summary>
    /// What disabling this deployment pipeline would affect: deployments waiting to run here
    /// (scheduled or prepared), which disabling sets aside, and deployments already handed
    /// to Business Central, which it can't reach. For the disable confirmation.
    /// </summary>
    public async Task<WaitingDeploymentCounts> CountWaitingDeploymentsAsync(int id, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var projectId = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == id)
            .Select(r => (int?)r.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (projectId is null) return new WaitingDeploymentCounts(0, 0);
        await _access.EnsureCanViewAsync(projectId.Value, ct);

        var waiting = await _db.OeProjectDeliveries.AsNoTracking()
            .CountAsync(d => d.ReleasePipelineId == id
                             && (d.Status == ProjectDeliveryStatus.Scheduled || d.Status == ProjectDeliveryStatus.Proposed), ct);
        // Handed-off runs stay handed off for good, long after Business Central installed
        // them; only the ones it still holds are booked. Read the way the pipelines list
        // reads it, which can only tell for a run that left one app with Business Central.
        var handedOff = await _db.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ReleasePipelineId == id && d.Status == ProjectDeliveryStatus.HandedOff)
            .Select(d => d.Id)
            .ToListAsync(ct);
        var held = (await HeldInstalls.CheckAsync(_db, handedOff, ct)).Values
            .Count(c => c.Verdict is HeldInstalls.Verdict.Held or HeldInstalls.Verdict.PipelineMoved);
        return new WaitingDeploymentCounts(waiting, held);
    }

    /// <summary>
    /// Validates the input against its project (which must exist and be manageable),
    /// the per-project name uniqueness rule, the source build pipeline and target
    /// environment (both must belong to the same project, and the environment's status
    /// must not block installs), and the deployment schedule and schema-sync mode. Returns the normalised values. Throws
    /// <see cref="PlanValidationException"/> with field-keyed errors otherwise.
    /// <paramref name="existing"/> is the pipeline being updated (null on create), whose
    /// typed name is dropped when its source or environment changes under it (#1135).
    /// </summary>
    private async Task<ValidatedReleasePipeline> ValidateAsync(
        ReleasePipelineInput input, OeReleasePipeline? existing, CancellationToken ct)
    {
        var existingId = existing?.Id;
        // The parent project must exist in this org and be manageable by the user.
        var owner = await _db.OeProjects.AsNoTracking()
            .Where(p => p.Id == input.ProjectId && p.DeletedAt == null)
            .Select(p => new { p.CreatedByUserId })
            .FirstOrDefaultAsync(ct);
        if (owner is null)
        {
            throw Validation("Project", "Choose a solution for this deployment pipeline.");
        }
        await _access.EnsureCanManageAsync(input.ProjectId, owner.CreatedByUserId, ct);

        var errors = new Dictionary<string, string>();

        // The artifact source: exactly one of the two, and the one named must belong
        // to this project. A pipeline that named both would leave "what does this
        // deployment install" with two answers.
        var artifactSource = string.IsNullOrWhiteSpace(input.ArtifactSource)
            ? ReleaseArtifactSource.Build
            : input.ArtifactSource;
        int? buildPipelineId = null;
        int? releaseRepositoryId = null;
        // What the generated name says the apps come from: the build pipeline's name or
        // "{repository} releases". Null while the source is not valid.
        string? sourceName = null;
        if (!ReleaseArtifactSource.IsValid(artifactSource))
        {
            errors["ArtifactSource"] = "Choose where this pipeline's apps come from.";
        }
        else if (artifactSource == ReleaseArtifactSource.Build)
        {
            // Source build pipeline: must be an active pipeline in the same project.
            var buildPipelineName = input.BuildPipelineId == 0 ? null : await _db.OePipelines.AsNoTracking()
                .Where(p => p.Id == input.BuildPipelineId
                            && p.DeletedAt == null
                            && p.ProjectId == input.ProjectId)
                .Select(p => p.Name)
                .FirstOrDefaultAsync(ct);
            if (buildPipelineName is null)
            {
                errors["BuildPipelineId"] = "Choose a build pipeline to deploy from.";
            }
            else
            {
                buildPipelineId = input.BuildPipelineId;
                sourceName = buildPipelineName;
            }
        }
        else
        {
            var repositoryName = input.GithubReleaseRepositoryId is not { } repoId || repoId == 0 ? null
                : await _db.OeProjectRepositories.AsNoTracking()
                    .Where(r => r.Id == repoId
                                && r.ProjectId == input.ProjectId
                                && r.Provider == RepositoryProvider.GitHub)
                    .Select(r => r.DisplayName)
                    .FirstOrDefaultAsync(ct);
            if (repositoryName is null)
            {
                errors["GithubReleaseRepositoryId"] = "Choose one of this solution's GitHub repositories to deploy from.";
            }
            else
            {
                releaseRepositoryId = input.GithubReleaseRepositoryId;
                sourceName = repositoryName;
            }
        }

        // Target environment: must belong to the same project, must still be there, and
        // must not be in a state it will never leave on its own (being removed, failed).
        // A busy one (Preparing, mid-update) is accepted, as the editor's hint promises: it
        // takes installs again by itself, and the status here is only the cached one - a
        // new environment reads as Preparing until the next refresh, long after it is up.
        // Each deployment checks the status again, live when the cached one refuses.
        var environment = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.Id == input.ProjectEnvironmentId && e.ProjectId == input.ProjectId)
            .Select(e => new
            {
                e.Name, e.Type, e.Status, e.UpdateWindowStart, e.UpdateWindowEnd,
                OnPremises = e.Kind == OeEnvironmentKind.OnPremises,
                // An on-premises environment with no tier behind it has nowhere to deploy.
                Missing = e.MissingSince != null || (e.Kind == OeEnvironmentKind.OnPremises && e.GatewayInstanceId == null),
            })
            .FirstOrDefaultAsync(ct);
        if (environment is null)
        {
            errors["ProjectEnvironmentId"] = "Choose a target environment.";
        }
        else if (environment.Missing && environment.OnPremises)
        {
            errors["ProjectEnvironmentId"] =
                $"'{environment.Name}' is no longer linked to a service tier. An administrator can link it again on the solution's Environments tab, then come back.";
        }
        else if (environment.Missing)
        {
            errors["ProjectEnvironmentId"] =
                $"'{environment.Name}' is no longer present in Business Central. Refresh the environments on the solution's Business Central page, then come back.";
        }
        else if (BcEnvironmentStatus.Classify(environment.Status) != BcEnvironmentReadiness.Busy
                 && BcEnvironmentStatus.RefusalMessage(environment.Name, environment.Status) is { } statusRefusal)
        {
            errors["ProjectEnvironmentId"] = statusRefusal;
        }

        // Only the wire values Business Central still accepts pass. A pipeline saved
        // under the retired upload API stores wording this one rejects, so re-saving such
        // a pipeline means picking again rather than silently carrying the old value over.
        // Blank means the delivery window, where a new pipeline starts in the editor too.
        var deploymentSchedule = string.IsNullOrWhiteSpace(input.DeploymentSchedule)
            ? BcDeploymentSchedule.OurDeliveryWindow
            : input.DeploymentSchedule;
        if (!BcDeploymentSchedule.Pickable.Contains(deploymentSchedule))
        {
            errors["DeploymentSchedule"] = "Choose when installs should run.";
        }
        else if (deploymentSchedule == BcDeploymentSchedule.Immediate
                 && environment is not null
                 && BcEnvironmentTypes.IsProduction(environment.Type)
                 && !(existing is { } saved
                      && BcDeploymentSchedule.Normalize(saved.DeploymentSchedule) == BcDeploymentSchedule.Immediate
                      && saved.ProjectEnvironmentId == input.ProjectEnvironmentId))
        {
            // On Production, installing right away is a choice for one deployment, made
            // with Now when deploying, not a standing setting (#1852). A Production
            // pipeline that already has it keeps it until someone picks another time.
            errors["DeploymentSchedule"] =
                $"'{environment.Name}' is a production environment, so installs can't be set to run right away. Choose the delivery window{(environment.OnPremises ? "" : " or a Business Central update")}. To install one deployment right away, choose that when you deploy it.";
        }
        else if (BcDeploymentSchedule.IsOurDeliveryWindow(deploymentSchedule)
                 && environment is not null
                 && !UpdateWindow.IsConfigured(environment.UpdateWindowStart, environment.UpdateWindowEnd))
        {
            // The delivery window belongs to the environment, so the choice only means
            // something while that environment has one.
            errors["DeploymentSchedule"] =
                $"'{environment.Name}' has no delivery window yet. Set one on the environment's page, or choose another time for installs.";
        }

        // An on-premises service tier installs now or in its delivery window: nothing on
        // it holds an install for a later Business Central update (#1367). The editor only
        // offers those two; this is the rule behind it.
        if (environment is { OnPremises: true }
            && !errors.ContainsKey("DeploymentSchedule")
            && BcDeploymentSchedule.IsDeferred(BcDeploymentSchedule.ToWire(deploymentSchedule) ?? deploymentSchedule))
        {
            errors["DeploymentSchedule"] = DeliveryService.WaitsForUpdateRefusal(environment.Name);
        }

        var schemaSyncMode = string.IsNullOrWhiteSpace(input.SchemaSyncMode) ? BcSyncMode.Add : input.SchemaSyncMode;
        if (!BcSyncMode.IsValid(schemaSyncMode))
        {
            errors["SchemaSyncMode"] = "Choose a schema sync setting.";
        }
        else if (environment is { OnPremises: true }
                 && BcSyncMode.Normalize(schemaSyncMode) == BcSyncMode.ForceSync
                 && !await OnPremisesDeployFacts.AllowsForceSyncAsync(_db, input.ProjectEnvironmentId, ct))
        {
            // On-premises, Force sync is the customer's to allow in the gateway's settings
            // (allow_force_sync). Offered only where it is; refused here whatever was sent.
            errors["SchemaSyncMode"] = OnPremisesDeployFacts.ForceSyncRefusal(environment.Name);
        }

        // The branch rule only means something for a build pipeline's builds; blank is
        // the repositories' default branch, so only a typed name needs checking.
        var restrictBranch = input.RestrictBranch && artifactSource == ReleaseArtifactSource.Build;
        var allowedBranch = restrictBranch ? DeploymentBranchRule.Normalize(input.AllowedBranch) : null;
        if (allowedBranch is not null && !GitBranchName.IsValid(allowedBranch))
        {
            errors["AllowedBranch"] = "That isn't a valid branch name. Type it exactly as GitHub shows it, e.g. main or release/25.0 - no spaces or '..'.";
        }

        // The name follows from the source and the environment. A typed name is only
        // needed when that one is taken; typing the generated name is not a custom one.
        var custom = string.IsNullOrWhiteSpace(input.CustomName) ? null : input.CustomName.Trim();
        string? name = null;
        if (sourceName is not null && environment is not null)
        {
            var generated = artifactSource == ReleaseArtifactSource.Build
                ? PipelineNames.ForDeploymentFromBuild(sourceName, environment.Name)
                : PipelineNames.ForDeploymentFromReleases(sourceName, environment.Name);
            if (custom is not null && string.Equals(custom, generated, StringComparison.Ordinal)) custom = null;
            // A typed name was given for the source and environment it was typed under.
            // A save that changes either and leaves the typed name exactly as it was goes
            // back to the generated name (#1135); a name typed afresh in the same save is
            // kept. When the generated name is taken the typed one stays, since asking
            // for a name would only be answered by the same typed name.
            if (custom is not null
                && existing is { NameIsCustom: true }
                && string.Equals(custom, existing.Name, StringComparison.Ordinal)
                && (artifactSource != existing.ArtifactSource
                    || buildPipelineId != existing.BuildPipelineId
                    || releaseRepositoryId != existing.GithubReleaseRepositoryId
                    || input.ProjectEnvironmentId != existing.ProjectEnvironmentId)
                && generated.Length <= PipelineNames.MaxLength
                && !await NameTakenAsync(input.ProjectId, existing.Id, generated, ct))
            {
                custom = null;
            }
            name = custom ?? generated;
        }
        if (name is null)
        {
            // The source or target is missing, and that already has its own message.
        }
        else if (name.Length > PipelineNames.MaxLength)
        {
            errors["Name"] = "Keep the name under 200 characters.";
        }
        else
        {
            if (await NameTakenAsync(input.ProjectId, existingId ?? 0, name, ct))
            {
                errors["Name"] = $"Another deployment pipeline in this solution is already called '{name}'. Type a different name for this one.";
            }
        }

        // Deploying without approval is a step past preparing one, and only ever for a
        // sandbox: a production environment always waits for a person (#1096).
        var prepare = input.PrepareReleaseOnNewBuild && artifactSource == ReleaseArtifactSource.Build;
        var deployWithoutApproval = input.DeployWithoutApproval && prepare;
        if (deployWithoutApproval && environment is not null && !BcEnvironmentTypes.IsSandbox(environment.Type))
        {
            errors["DeployWithoutApproval"] =
                $"'{environment.Name}' isn't a sandbox, so its deployments have to be approved. Turn off deploying without approval, or choose a sandbox environment.";
        }

        if (errors.Count > 0) throw new PlanValidationException(errors);

        // Preparing a deployment follows a build pipeline's builds; a pipeline that installs
        // GitHub releases has no build to follow, so the setting means nothing there.
        return new ValidatedReleasePipeline(
            name!, custom is not null, deploymentSchedule, schemaSyncMode, artifactSource, buildPipelineId, releaseRepositoryId,
            prepare, deployWithoutApproval, restrictBranch, allowedBranch, input.UnpublishPrevious,
            // Only a build carries a record of the shared extensions it was compiled against.
            input.InstallSharedExtensions && artifactSource == ReleaseArtifactSource.Build);
    }

    /// <summary>
    /// Whether another active (not archived) deployment pipeline in the project already has
    /// <paramref name="name"/>, compared the way the case-insensitive unique index compares it.
    /// </summary>
    private Task<bool> NameTakenAsync(int projectId, int exceptId, string name, CancellationToken ct) =>
        _db.OeReleasePipelines.AsNoTracking()
            .AnyAsync(r => r.DeletedAt == null
                           && r.ArchivedAt == null
                           && r.ProjectId == projectId
                           && r.Id != exceptId
                           && r.Name.ToLower() == name.ToLower(), ct);

    /// <summary>The normalised values a validated deployment-pipeline input settles on.</summary>
    private sealed record ValidatedReleasePipeline(
        string Name,
        bool NameIsCustom,
        string DeploymentSchedule,
        string SchemaSyncMode,
        string ArtifactSource,
        int? BuildPipelineId,
        int? GithubReleaseRepositoryId,
        bool PrepareReleaseOnNewBuild,
        bool DeployWithoutApproval,
        bool RestrictBranch,
        string? AllowedBranch,
        bool UnpublishPrevious,
        bool InstallSharedExtensions);

    /// <summary>
    /// Gates a deployment-pipeline-keyed read on its project's visibility. One that
    /// doesn't exist passes; the read below returns nothing on its own.
    /// </summary>
    private async Task EnsureCanViewReleasePipelineAsync(int releasePipelineId, CancellationToken ct)
    {
        var projectId = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => r.Id == releasePipelineId)
            .Select(r => (int?)r.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (projectId is { } id) await _access.EnsureCanViewAsync(id, ct);
    }

    /// <summary>
    /// Saves, turning the name-uniqueness backstop into the same field-keyed error
    /// the pre-check gives. The pre-check reads before this writes, so two
    /// concurrent saves can leave one to be caught by the case-insensitive unique
    /// index — and that has to read as an inline message, not a 500. See #702.
    /// </summary>
    private async Task SaveTranslatingNameClashAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            throw Validation("Name", "Another deployment pipeline in this solution already has this name. Type a different name for this one.");
        }
    }

    private static PlanValidationException Validation(string field, string message) =>
        new(new Dictionary<string, string> { [field] = message });

    /// <summary>
    /// Throws a friendly <see cref="McpException"/> when the id isn't an active
    /// deployment pipeline the caller can see, instead of silently returning an
    /// empty history. Two fences: the org query filter, and the owning project's
    /// visibility. A pipeline under a Private project the caller has no grant on
    /// answers "not found", the same as an id in another org. Relocated here
    /// from the MCP tool class so the fence has one home.
    /// See <c>.design/teams-and-visibility.md</c>.
    /// </summary>
    public async Task EnsureReleasePipelineExistsAsync(int releasePipelineId, CancellationToken ct = default)
    {
        var snapshot = await _access.GetSnapshotAsync(ct);
        var visible = ProjectAccess.VisibleProjectPredicate(snapshot);
        var exists = await _db.OeReleasePipelines.AsNoTracking()
            .Where(r => _db.OeProjects.Where(visible).Any(p => p.Id == r.ProjectId))
            .AnyAsync(r => r.Id == releasePipelineId && r.DeletedAt == null, ct);
        if (!exists)
        {
            throw new McpException($"Deployment pipeline {releasePipelineId} was not found. Call list_deployment_pipelines to see available pipelines.");
        }
    }

}

/// <summary>A linked on-premises target as the deployment pipeline editor shows it (#1367).</summary>
/// <param name="TierName">The linked tier, <c>SERVER / INSTANCE</c>.</param>
/// <param name="PublishingTier">The tier that publishes for its database, which may be another one.</param>
/// <param name="GatewayName">The gateway's name.</param>
/// <param name="GatewayStatus">The gateway's state as the Gateways page shows it.</param>
/// <param name="Unlinked">The tier is gone from the gateway's inventory, or was never linked.</param>
/// <param name="AllowForceSync">The customer's gateway settings let a deployment sync with Force sync.</param>
/// <param name="PolicyRefusal">Why the gateway would refuse a deployment now, as it last reported its settings; null when it would not.</param>
/// <param name="GatewayLastSeenAt">When the gateway was last heard from; null when never.</param>
public sealed record OnPremisesTargetInfo(
    string TierName,
    string PublishingTier,
    string? GatewayName,
    GatewayStatus GatewayStatus,
    bool Unlinked,
    bool AllowForceSync,
    string? PolicyRefusal,
    DateTime? GatewayLastSeenAt = null);

/// <summary>Form-post shape for a deployment pipeline: project, source build pipeline, target environment, and modes.</summary>
public sealed record ReleasePipelineInput(
    int ProjectId,
    /// <summary>
    /// A name the person typed, for when the generated one is already taken in the
    /// solution. Null or blank means the generated name (<see cref="PipelineNames"/>).
    /// </summary>
    string? CustomName,
    int BuildPipelineId,
    int ProjectEnvironmentId,
    string DeploymentSchedule,
    string SchemaSyncMode,
    /// <summary>
    /// Where the apps come from: <c>build</c> (a build pipeline's builds) or
    /// <c>github_release</c> (a repository's GitHub Releases). See
    /// <c>.design/github-integration-phase2.md</c> (#632).
    /// </summary>
    string ArtifactSource = ReleaseArtifactSource.Build,
    /// <summary>The solution repository whose Releases this pipeline draws from, when the source is <c>github_release</c>.</summary>
    int? GithubReleaseRepositoryId = null,
    /// <summary>
    /// Prepare a deployment, for a person to approve, whenever the build pipeline has a new
    /// successful build (#934). Ignored for a pipeline that installs GitHub releases.
    /// </summary>
    bool PrepareReleaseOnNewBuild = false,
    /// <summary>
    /// Only deploy builds made from <see cref="AllowedBranch"/>. Ignored for a pipeline
    /// that installs GitHub releases. See <c>.design/saas-delivery.md</c>, "Which branch
    /// may reach an environment".
    /// </summary>
    bool RestrictBranch = false,
    /// <summary>The branch <see cref="RestrictBranch"/> allows; blank is the repositories' default branch.</summary>
    string? AllowedBranch = null,
    /// <summary>
    /// Deploy each new successful build straight away instead of waiting for approval
    /// (#1096). Needs <see cref="PrepareReleaseOnNewBuild"/>, and refused unless the
    /// target environment is a sandbox.
    /// </summary>
    bool DeployWithoutApproval = false,
    /// <summary>
    /// On-premises: remove each app's previous version from the service tier once it is
    /// upgraded (#1367). On by default; ignored (and kept as sent) for an online target.
    /// </summary>
    bool UnpublishPrevious = true,
    /// <summary>
    /// Install the shared extensions the build was compiled against first, when the
    /// environment lacks them or has an older version (#1871). On by default; ignored
    /// for a pipeline that installs GitHub releases.
    /// </summary>
    bool InstallSharedExtensions = true);

/// <summary>
/// List-row projection of a deployment pipeline with its source and target resolved for display.
/// <c>list_deployment_pipelines</c> hands this row to agents as it is, so the fields that
/// name the solution and its environment carry the product's words on the wire (#1344).
/// </summary>
public sealed record ReleasePipelineRow(
    int Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("solutionId")] int ProjectId,
    /// <summary>
    /// The owning project's name. Added when the Deployment pipelines browser moved onto the
    /// list archetype: its table needs a Project column, and until this existed
    /// the page could only link the literal word "Project".
    /// </summary>
    [property: System.Text.Json.Serialization.JsonPropertyName("solutionName")] string ProjectName,
    string Name,
    int? BuildPipelineId,
    string BuildPipelineName,
    [property: System.Text.Json.Serialization.JsonPropertyName("environmentId")] int ProjectEnvironmentId,
    string EnvironmentName,
    string EnvironmentType,
    bool EnvironmentMissing,
    string DeploymentSchedule,
    string SchemaSyncMode,
    /// <summary>Which of the two artifact sources this pipeline draws from (#632).</summary>
    string ArtifactSource = ReleaseArtifactSource.Build,
    /// <summary>The repository whose GitHub Releases it draws from, when that is the source.</summary>
    int? GithubReleaseRepositoryId = null,
    /// <summary>That repository's display name, for the list and the editor.</summary>
    string? GithubReleaseRepositoryName = null,
    /// <summary>The environment's status as Business Central last reported it, verbatim.</summary>
    string? EnvironmentStatus = null,
    /// <summary>
    /// True when a new successful build prepares a deployment through this pipeline for a
    /// person to approve (#934). Nothing is installed until someone does. Serialised under
    /// the product's word, because <c>list_deployment_pipelines</c> hands this row to agents.
    /// </summary>
    [property: System.Text.Json.Serialization.JsonPropertyName("prepareDeploymentOnNewBuild")]
    bool PrepareReleaseOnNewBuild = false)
{
    /// <summary>
    /// True when a new successful build is deployed to this sandbox without waiting for
    /// approval (#1096).
    /// </summary>
    public bool DeployWithoutApproval { get; init; }

    /// <summary>True when this pipeline only deploys builds made from <see cref="AllowedBranch"/>.</summary>
    public bool RestrictBranch { get; init; }

    /// <summary>The branch it then allows; null is the repositories' default branch.</summary>
    public string? AllowedBranch { get; init; }

    /// <summary>
    /// True when the build pipeline it draws from has been deleted, so nothing new will
    /// ever reach it. Deleting a build pipeline in use is refused (#1123); this covers the
    /// ones deleted before that.
    /// </summary>
    public bool BuildPipelineDeleted { get; init; }

    /// <summary>True when the pipeline is disabled, so it deploys nothing (#1131).</summary>
    public bool Disabled { get; init; }

    /// <summary>True when the build pipeline it draws from is disabled, so no new builds reach it for now.</summary>
    public bool BuildPipelineDisabled { get; init; }

    /// <summary>
    /// True when the pipeline is archived (#1466): disabled, off the active lists, kept for
    /// its history. Only listed when archived pipelines were asked for.
    /// </summary>
    public bool Archived { get; init; }

    /// <summary>True when a person typed the name because the generated one was taken; the editor shows it for editing.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NameIsCustom { get; init; }

    /// <summary>The target is a customer's on-premises service tier, deployed to through its gateway (#1367).</summary>
    public bool TargetIsOnPremises { get; init; }

    /// <summary>On-premises: each app's previous version is removed from the service tier once it is upgraded.</summary>
    public bool UnpublishPrevious { get; init; } = true;

    /// <summary>Shared extensions the build was compiled against are installed first when the environment lacks them (#1871).</summary>
    public bool InstallSharedExtensions { get; init; } = true;

    // ── The delivery summary: filled by ListReleasePipelineOverviewAsync only ──
    //
    // Not serialised: list_deployment_pipelines hands this record to agents as it is,
    // and there these would always be null, which would read as "never deployed".

    /// <summary>The newest deployment through this pipeline that has finished, or null when none has.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReleasePipelineLastDelivery? LastDelivery { get; init; }

    /// <summary>The deployment shipping through this pipeline right now, or null.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReleasePipelineLiveDelivery? LiveDelivery { get; init; }

    /// <summary>The next deployment waiting for its scheduled time, or null.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReleasePipelineNextDelivery? NextDelivery { get; init; }

    /// <summary>The deployment prepared from a new build and waiting for someone to approve it (#934), or null.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReleasePipelineProposedDelivery? ProposedDelivery { get; init; }

    /// <summary>Microsoft's next platform update for the target environment, as last mirrored; null when there is none.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public EnvironmentNextUpdate? EnvironmentNextUpdate { get; init; }

    /// <summary>
    /// Why nothing can be deployed through this pipeline at all, in a few words, or null
    /// when it can. Not a busy environment: that passes on its own. An environment that
    /// is gone, being removed, or failed does not, and a pipeline aimed at one is broken
    /// until somebody re-points it - so the list says so instead of looking healthy
    /// until the next deployment is refused.
    /// </summary>
    public string? EnvironmentProblem => DescribeEnvironmentProblem(EnvironmentMissing, EnvironmentStatus);

    /// <summary>
    /// <see cref="EnvironmentProblem"/> for a caller holding the two facts rather
    /// than a whole row - the command palette's deployment-pipeline source, which has
    /// to say what the Deployment pipelines page says, in the same words.
    /// </summary>
    public static string? DescribeEnvironmentProblem(bool environmentMissing, string? environmentStatus) =>
        environmentMissing
            ? "no longer present"
            : BcEnvironmentStatus.Classify(environmentStatus) switch
            {
                BcEnvironmentReadiness.Deleting => "being removed",
                BcEnvironmentReadiness.Failed => "failed in Business Central",
                _ => null,
            };
}

/// <summary>The newest finished deployment through a pipeline, as the Deployment pipelines list shows it.</summary>
/// <param name="At">When it finished (deployed, failed, cancelled or handed over), UTC.</param>
/// <param name="FailedAppName">The first app that failed, when the deployment failed on one.</param>
/// <param name="DeploymentSchedule">When the deployment told Business Central to install, snapshotted at deployment time.</param>
public sealed record ReleasePipelineLastDelivery(
    int DeliveryId, string Status, DateTime At, string? FailedAppName, string DeploymentSchedule)
{
    /// <summary>
    /// A handed-off deployment whose app Business Central is still holding for a later
    /// update, so it can be rescheduled. False once it has installed or a later run replaced it.
    /// </summary>
    public bool StillHeld { get; init; }
}

/// <summary>
/// A deployment shipping right now: what the app in hand is doing, which app it is and
/// how many are done. The engine sends one app at a time, so "app 2 of 3" is the
/// first app still uploading or installing.
/// </summary>
/// <param name="Phase">The in-hand app's state (uploading / installing), or null before the first upload.</param>
/// <param name="CurrentApp">1-based position of the app in hand; 0 when the deployment lists no apps.</param>
/// <param name="StartedAt">When the run started (or was claimed, before the first upload), UTC.</param>
/// <param name="PreviousDuration">How long the last successful deployment through the same pipeline took, when there was one.</param>
public sealed record ReleasePipelineLiveDelivery(
    int DeliveryId, string Status, string? Phase, int CurrentApp, int AppsDone, int AppCount,
    DateTime? StartedAt, TimeSpan? PreviousDuration)
{
    /// <summary>Counts the per-app states of a running deployment, in publish order, into the live summary.</summary>
    public static ReleasePipelineLiveDelivery From(
        int deliveryId, string status, DateTime? startedAt, IReadOnlyList<string> apps, TimeSpan? previousDuration)
    {
        var done = apps.Count(a => a is ProjectDeliveryResultStatus.Completed or ProjectDeliveryResultStatus.Scheduled);
        var inHand = -1;
        for (var i = 0; i < apps.Count; i++)
        {
            if (apps[i] is ProjectDeliveryResultStatus.Uploading or ProjectDeliveryResultStatus.Installing)
            {
                inHand = i;
                break;
            }
        }
        var current = inHand >= 0 ? inHand + 1 : Math.Min(done + 1, apps.Count);
        return new ReleasePipelineLiveDelivery(
            deliveryId, status, inHand >= 0 ? apps[inHand] : null, current, done, apps.Count, startedAt, previousDuration);
    }
}

/// <summary>The next deployment through a pipeline waiting for its scheduled time.</summary>
/// <param name="ScheduledFor">When it is due, UTC.</param>
/// <param name="OutsideWindow">True when the person chose a time outside the environment's update window.</param>
/// <param name="ScheduledBy">Who scheduled it, while the account still exists.</param>
public sealed record ReleasePipelineNextDelivery(int DeliveryId, DateTime ScheduledFor, bool OutsideWindow, string? ScheduledBy);

/// <summary>One deployment waiting for approval, as the solution page names it (#934).</summary>
public sealed record ReleaseWaitingForApproval(int ReleasePipelineId, string ReleasePipelineName, int DeliveryId, int BuildId);

/// <summary>A deployment prepared from a new build, waiting for someone to approve it (#934).</summary>
/// <param name="BuildId">The build it would install.</param>
/// <param name="PreparedAt">When the build succeeded and the deployment was prepared, UTC.</param>
public sealed record ReleasePipelineProposedDelivery(int DeliveryId, int BuildId, DateTime PreparedAt);

/// <summary>Microsoft's next platform update for an environment, as last mirrored.</summary>
/// <param name="Date">When it is set to run, UTC; null when no date is chosen yet.</param>
/// <param name="Version">The version it moves to, e.g. <c>27.6</c>.</param>
/// <param name="Type">The API's target version type (major / minor), verbatim.</param>
public sealed record EnvironmentNextUpdate(DateTime? Date, string Version, string? Type);

/// <summary>
/// Deployments a deployment pipeline still has waiting: <paramref name="Waiting"/> here
/// (scheduled or prepared) and <paramref name="HeldByBusinessCentral"/> already handed to
/// Business Central. See <see cref="ReleasePipelineService.CountWaitingDeploymentsAsync"/>.
/// </summary>
public sealed record WaitingDeploymentCounts(int Waiting, int HeldByBusinessCentral);
