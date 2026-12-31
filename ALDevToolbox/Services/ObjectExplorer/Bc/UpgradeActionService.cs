using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Domain.ValueObjects.ObjectExplorer;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.ObjectExplorer.Bc;

/// <summary>
/// The request side of the upgrade actions in <c>oe_environment_upgrade_actions</c>: ask
/// for one of the three platform-update moves (move the date, start the update, change
/// the version) now or at an agreed slot, cancel one that
/// has not fired yet, and read an environment's history. The table doubles as the
/// per-environment activity feed — there is no second log. See
/// <c>.design/saas-delivery.md</c> and issue #657.
///
/// <para><b>Immediate is a direct send.</b> "As soon as possible" calls
/// <see cref="ProjectConnectionService"/> on the request thread, exactly as the fleet
/// page always did, and the row is written in its finished state. There is no worker hop
/// and nothing to cancel, because by the time the row exists the change has already
/// reached (or been refused by) Business Central. Only a future slot becomes a
/// <see cref="UpgradeActionStatus.Pending"/> row, which
/// <see cref="UpgradeActionWorker"/> fires when it comes due.</para>
///
/// <para><b>Nothing is enqueued for a scheduled action.</b> The worker finds due rows by
/// polling the table, so a slot agreed for tonight survives a restart this afternoon —
/// an in-memory channel would not.</para>
/// </summary>
public sealed class UpgradeActionService
{
    /// <summary>
    /// How far in the past a chosen slot may land before it is refused. A minute of
    /// slack, because "now" travels between the person's clock, the page, and this
    /// method — not a grace period.
    /// </summary>
    private static readonly TimeSpan PastSlack = TimeSpan.FromMinutes(1);

    /// <summary>How many entries one environment's feed shows. A history, not an archive.</summary>
    public const int FeedLimit = 50;

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ProjectAccess _access;
    private readonly ProjectConnectionService _connections;
    private readonly TimeProvider _clock;
    private readonly ILogger<UpgradeActionService> _logger;

    public UpgradeActionService(
        AppDbContext db,
        IOrganizationContext orgContext,
        ProjectAccess access,
        ProjectConnectionService connections,
        TimeProvider clock,
        ILogger<UpgradeActionService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _access = access;
        _connections = connections;
        _clock = clock;
        _logger = logger;
    }

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organization in scope; an upgrade action was requested outside an authenticated request.");

    // ── Requesting ──────────────────────────────────────────────────────

    /// <summary>
    /// Asks for one platform-update move on one environment. With no
    /// <paramref name="executeAt"/> the move happens right now and the returned row is
    /// already <see cref="UpgradeActionStatus.Sent"/>; with a future
    /// <paramref name="executeAt"/> the row is <see cref="UpgradeActionStatus.Pending"/>
    /// and the worker fires it then.
    ///
    /// <para>A refusal from the immediate send (no update waiting, the date is already at
    /// the latest, the connection needs attention) is recorded as a
    /// <see cref="UpgradeActionStatus.Failed"/> row <em>and</em> rethrown, so the fleet
    /// page still shows the same per-row message it always did while the feed keeps the
    /// whole story — including the attempts that came to nothing.</para>
    /// </summary>
    /// <param name="targetVersion">
    /// The version a <see cref="UpgradeActionKind.SelectVersion"/> sets as the next update
    /// (e.g. <c>29.2</c>). Required for that kind and refused for every other, which act
    /// on the update already chosen. A booked <see cref="UpgradeActionKind.RunNow"/> stores
    /// the environment's next update itself, as the one it may start.
    /// </param>
    /// <param name="upgradeId">
    /// The planned upgrade the action is run from (issue #984), or null for an ad hoc
    /// action. When given, the upgrade must be open and have this environment on it; the id
    /// is stored on the row, which is what the upgrade's derived line states read and what
    /// lets the environment's history say which wave an action belonged to.
    /// </param>
    public async Task<UpgradeActionRow> ScheduleUpgradeActionAsync(
        int projectId,
        int environmentId,
        UpgradeActionKind kind,
        DateTimeOffset? executeAt,
        CancellationToken ct = default,
        string? targetVersion = null,
        int? upgradeId = null)
    {
        var orgId = RequireOrganizationId();
        targetVersion = ValidateKind(kind, targetVersion);
        await _access.EnsureCanManageEnvironmentUpdatesAsync(projectId, ct);

        // The environment has to belong to the project the gate was checked against —
        // otherwise a request could name someone else's environment with a project it is
        // allowed to act on.
        // Online only: platform updates are Microsoft's, and an on-premises service tier
        // has none to move or start.
        var exists = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(EnvironmentQueries.Online)
            .AnyAsync(e => e.Id == environmentId && e.ProjectId == projectId, ct);
        if (!exists)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Environment"] = "That environment no longer exists. Refresh the list and try again.",
            });
        }

        string? upgradeVersion = null;
        if (upgradeId is { } fromUpgrade)
        {
            // An action run from an upgrade must be for one of its lines, and the upgrade
            // must still be open: a closed one is the record of a finished wave, and
            // crediting it with a new action would rewrite that record.
            var onOpenUpgrade = await _db.OeEnvironmentUpgradeLines.AsNoTracking()
                .Where(l => l.UpgradeId == fromUpgrade && l.EnvironmentId == environmentId
                            && l.Upgrade!.ClosedAt == null)
                .Select(l => new { l.Upgrade!.TargetVersion })
                .FirstOrDefaultAsync(ct);
            if (onOpenUpgrade is null)
            {
                throw new PlanValidationException(new Dictionary<string, string>
                {
                    ["Upgrade"] = "This environment isn't on that upgrade any more, or the upgrade has been marked done. Reload the upgrade and try again.",
                });
            }
            upgradeVersion = onOpenUpgrade.TargetVersion;
        }

        if (kind == UpgradeActionKind.RunNow && upgradeVersion is not null)
        {
            // A start from an upgrade starts the upgrade's release, whatever the environment
            // has lined up next: an upgrade to 28.5 that starts 28.3 is the wrong update.
            targetVersion = upgradeVersion;
        }
        else if (kind == UpgradeActionKind.RunNow && executeAt is not null)
        {
            // A booked start remembers the update it was booked for - the one the person was
            // shown - so the slot starts that one or nothing, never whatever is next by then (#1234).
            targetVersion = await _db.OeProjectEnvironments.AsNoTracking()
                .Where(e => e.Id == environmentId)
                .Select(e => e.BcNextUpdateVersion)
                .FirstOrDefaultAsync(ct);
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        var requestedBy = await AuditActor.ResolveAsync(_db, _orgContext.CurrentUserId, ct);

        var action = new OeEnvironmentUpgradeAction
        {
            OrganizationId = orgId,
            ProjectId = projectId,
            EnvironmentId = environmentId,
            Kind = kind,
            TargetVersion = targetVersion,
            UpgradeId = upgradeId,
            RequestedByUserId = _orgContext.CurrentUserId,
            RequestedBy = requestedBy,
            RequestedAt = now,
        };

        if (executeAt is { } slot)
        {
            var slotUtc = slot.UtcDateTime;
            if (slotUtc < now - PastSlack)
            {
                throw new PlanValidationException(new Dictionary<string, string>
                {
                    ["ExecuteAt"] = "Pick a time that hasn't happened yet.",
                });
            }

            action.Status = UpgradeActionStatus.Pending;
            action.ExecuteAfter = slotUtc;
            _db.OeEnvironmentUpgradeActions.Add(action);
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "User {UserId} scheduled a {Kind} on environment {EnvironmentId} (project {ProjectId}, upgrade {UpgradeId}) for {ExecuteAfter}.",
                _orgContext.CurrentUserId, kind, environmentId, projectId, upgradeId, slotUtc);
            return UpgradeActionRow.From(action);
        }

        // Immediate: do the work here, then write down what happened. The name is read
        // first, so nothing after a write that landed can turn it into a failure.
        var environmentName = await EnvironmentNameAsync(environmentId, ct);
        action.ExecuteAfter = now;
        action.SentAt = now;
        try
        {
            await RunAsync(projectId, environmentId, kind, targetVersion, ct, fromUpgrade: upgradeId is not null);
            action.Status = UpgradeActionStatus.Sent;
            action.Outcome = SuccessOutcome(kind, targetVersion, environmentName);
        }
        catch (PlanValidationException ex)
        {
            action.Status = UpgradeActionStatus.Failed;
            action.Outcome = FailureOutcome(kind,
                ex.Errors.Values.FirstOrDefault() ?? "Business Central refused the change.", targetVersion);
            _db.OeEnvironmentUpgradeActions.Add(action);
            await _db.SaveChangesAsync(ct);
            throw;
        }

        _db.OeEnvironmentUpgradeActions.Add(action);
        await _db.SaveChangesAsync(ct);
        return UpgradeActionRow.From(action);
    }

    /// <summary>
    /// Stops waiting for the update a start set off, by hand: for a start Business Central
    /// accepted but never began - during an outage at Microsoft, say - which would otherwise
    /// read Booked until the worker gives up on it a day later, or for ever once it is past
    /// the worker's follow window. The row becomes <c>Failed</c> with
    /// <see cref="PlatformUpdateResult.Dismissed"/>, so the upgrade's line reads not updated
    /// and can be ticked, started again or left for a later upgrade. Nothing is sent to
    /// Business Central and nobody is notified. Gated like the start itself. Refused once
    /// the update has been seen to end, and - compare-and-set - when the worker settles it
    /// in the meantime. See <c>.design/environment-updates.md</c>, "Following a started update".
    /// </summary>
    public async Task StopWaitingForUpdateAsync(int actionId, CancellationToken ct = default)
    {
        RequireOrganizationId();

        var action = await _db.OeEnvironmentUpgradeActions.AsNoTracking()
            .Where(a => a.Id == actionId)
            .Select(a => new { a.Id, a.ProjectId, a.EnvironmentId, a.Kind, a.Status, a.UpdateResult, a.TargetVersion })
            .FirstOrDefaultAsync(ct)
            ?? throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = "That update no longer exists.",
            });

        await _access.EnsureCanManageEnvironmentUpdatesAsync(action.ProjectId, ct);

        if (action.Kind != UpgradeActionKind.RunNow || action.Status != UpgradeActionStatus.Sent || action.UpdateResult is not null)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = "This update isn't waiting for Business Central any more, so there is nothing to stop waiting for.",
            });
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        var by = await AuditActor.ResolveAsync(_db, _orgContext.CurrentUserId, ct);
        var to = string.IsNullOrWhiteSpace(action.TargetVersion) ? string.Empty : $" to {action.TargetVersion}";
        var outcome = $"{UpgradeActionRow.NameOf(by)} stopped waiting for the update{to}: Business Central hadn't begun it.";

        var updated = await _db.OeEnvironmentUpgradeActions
            .Where(a => a.Id == actionId && a.Status == UpgradeActionStatus.Sent && a.UpdateResult == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.UpdateResult, PlatformUpdateResult.Dismissed)
                .SetProperty(a => a.UpdateCheckedAt, now)
                .SetProperty(a => a.Status, UpgradeActionStatus.Failed)
                .SetProperty(a => a.Outcome, outcome), ct);

        if (updated == 0)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = "Business Central has just reported how this update went. Refresh to see it.",
            });
        }

        _logger.LogInformation(
            "User {UserId} stopped waiting for the update started by action {ActionId} on environment {EnvironmentId}.",
            _orgContext.CurrentUserId, actionId, action.EnvironmentId);
    }

    /// <summary>
    /// Cancels a scheduled action that hasn't fired. Refuses anything already sent,
    /// failed or cancelled, and — the race that matters — anything the worker has
    /// already claimed: the claim stamps <c>sent_at</c> while the row is still pending,
    /// so this compare-and-set finds nothing to update and the person is told the action
    /// already ran rather than being shown a cancel that quietly did nothing.
    /// </summary>
    public async Task CancelUpgradeActionAsync(int actionId, CancellationToken ct = default)
    {
        RequireOrganizationId();

        var action = await _db.OeEnvironmentUpgradeActions.AsNoTracking()
            .Where(a => a.Id == actionId)
            .Select(a => new { a.Id, a.ProjectId, a.Status, a.Kind, OwnerId = a.Project!.CreatedByUserId })
            .FirstOrDefaultAsync(ct)
            ?? throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = "That scheduled action no longer exists.",
            });

        // A booked restart, stop or start of an on-premises service tier is called off on its
        // environment's page, which takes the tier lock the sender takes; cancelling it here
        // could race the send and be overwritten.
        if (IsServiceTierAction(action.Kind))
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = "Cancel a booked service tier action on its environment's page.",
            });
        }

        // The gate matches the one that made the booking: an app install (an upload or an
        // AppSource update) is a manager's write, the platform-update moves are the update
        // team's. Whoever may book it may call it off.
        if (IsAppInstall(action.Kind))
        {
            await _access.EnsureCanManageAsync(action.ProjectId, action.OwnerId, ct);
        }
        else
        {
            await _access.EnsureCanManageEnvironmentUpdatesAsync(action.ProjectId, ct);
        }

        if (action.Status != UpgradeActionStatus.Pending)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = AlreadyOverMessage(action.Status),
            });
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        var cancelledBy = await AuditActor.ResolveAsync(_db, _orgContext.CurrentUserId, ct);
        var cancelledByUserId = _orgContext.CurrentUserId;

        var updated = await _db.OeEnvironmentUpgradeActions
            .Where(a => a.Id == actionId
                        && a.Status == UpgradeActionStatus.Pending
                        && a.SentAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Status, UpgradeActionStatus.Cancelled)
                // A cancelled upload has nothing left to send, so its package goes now.
                .SetProperty(a => a.PackageContent, (byte[]?)null)
                .SetProperty(a => a.CancelledAt, now)
                .SetProperty(a => a.CancelledBy, cancelledBy)
                .SetProperty(a => a.CancelledByUserId, cancelledByUserId), ct);

        if (updated == 0)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = "This action has already run, so there is nothing left to cancel.",
            });
        }

        _logger.LogInformation(
            "User {UserId} cancelled upgrade action {ActionId} on project {ProjectId}.",
            _orgContext.CurrentUserId, actionId, action.ProjectId);
    }

    /// <summary>
    /// Moves a booked install's slot to now - the "Install now" on the environment's
    /// Scheduled installs list, for an uploaded app or an AppSource update. The row is not sent from here: the worker sends it on
    /// its next sweep (within <see cref="UpgradeActionWorker.PollInterval"/>), so an
    /// install that takes minutes never runs inside a page request, and a batch keeps
    /// its order. For a row in a batch every row of the batch still waiting moves with
    /// it: an app cannot jump ahead of the one it was booked to follow.
    /// </summary>
    public async Task RunBookedInstallNowAsync(int actionId, CancellationToken ct = default)
    {
        RequireOrganizationId();

        var booking = await _db.OeEnvironmentUpgradeActions.AsNoTracking()
            .Where(a => a.Id == actionId)
            .Select(a => new { a.Id, a.ProjectId, a.Kind, a.Status, a.PackageFileName, a.AppName, a.BatchId, OwnerId = a.Project!.CreatedByUserId })
            .FirstOrDefaultAsync(ct)
            ?? throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = "That booked install no longer exists.",
            });

        var bookedInstall = booking.Kind == UpgradeActionKind.UpdateApp
                            || (booking.Kind == UpgradeActionKind.UploadApp && booking.PackageFileName is not null);
        if (!bookedInstall)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = "Only an app booked for a later install can be installed now.",
            });
        }
        if (booking.Status != UpgradeActionStatus.Pending)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Action"] = AlreadyOverMessage(booking.Status),
            });
        }

        // The same gate that made the booking: a manager's write.
        await _access.EnsureCanManageAsync(booking.ProjectId, booking.OwnerId, ct);

        var now = _clock.GetUtcNow().UtcDateTime;
        // The person has picked the time now, so no window holds these rows back any more:
        // the worker's window check (#1539) must not move them out again. Unmarked and
        // moved in one statement, so a failure part-way can't leave rows with their future
        // window slot but no longer held to the window, which could then install into the
        // working day (#1575); and no row is ever due while still held to a window.
        var moved = await _db.OeEnvironmentUpgradeActions
            .Where(a => a.Status == UpgradeActionStatus.Pending && a.SentAt == null)
            .Where(a => booking.BatchId != null ? a.BatchId == booking.BatchId : a.Id == actionId)
            .Where(a => a.ScheduledByWindow != null || a.ExecuteAfter > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.ScheduledByWindow, (UploadAppTiming?)null)
                .SetProperty(a => a.ExecuteAfter, a => a.ExecuteAfter > now ? now : a.ExecuteAfter), ct);

        _logger.LogInformation(
            "User {UserId} asked for booked install {ActionId} ({FileName}) now; {Moved} row(s) of its batch moved to the next sweep and no longer held to a window.",
            _orgContext.CurrentUserId, actionId, booking.PackageFileName ?? booking.AppName, moved);
    }

    // ── Reading ─────────────────────────────────────────────────────────

    /// <summary>
    /// One environment's history, newest first, capped at <see cref="FeedLimit"/>.
    /// Reading it needs only project visibility: the feed answers "what has been done to
    /// this customer?", which anyone who can see the customer may ask. Acting on it still
    /// needs the environment-updates grant.
    /// </summary>
    public async Task<List<UpgradeActionRow>> ListEnvironmentActivityAsync(
        int projectId, int environmentId, CancellationToken ct = default)
    {
        await _access.EnsureCanViewAsync(projectId, ct);

        var rows = await _db.OeEnvironmentUpgradeActions.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EnvironmentId == environmentId)
            .OrderByDescending(a => a.RequestedAt)
            .ThenByDescending(a => a.Id)
            .Take(FeedLimit)
            .Select(ToRow)
            .ToListAsync(ct);
        // A service tier action on an on-premises tier is a gateway command; how it went is
        // read from there (#1371).
        rows = await Gateways.ServiceTierActionOutcome.ApplyAsync(_db, rows, ct);
        // So is an app uploaded by hand to an on-premises tier (#1786).
        rows = await Gateways.OnPremisesUploadResult.ApplyAsync(_db, rows, ct);
        return await WithWhatTheyWaitForAsync(projectId, environmentId, rows, ct);
    }

    /// <summary>The kinds that are service tier actions on an on-premises environment, carried by a gateway command (#1371).</summary>
    public static bool IsServiceTierAction(UpgradeActionKind kind) =>
        kind is UpgradeActionKind.RestartServiceTier or UpgradeActionKind.RestartServiceTiers
            or UpgradeActionKind.StopServiceTier or UpgradeActionKind.StartServiceTier
            or UpgradeActionKind.ChangeServerSetting;

    /// <summary>
    /// Every action still waiting to fire across the projects this caller can see — what
    /// puts a "1 scheduled" marker on a fleet row, so reloading the page doesn't lose the
    /// slots someone just booked. One query for the whole fleet, joined through
    /// <see cref="ProjectAccess.VisibleProjectPredicate"/> like the fleet list itself.
    /// </summary>
    public async Task<List<UpgradeActionRow>> ListPendingAsync(CancellationToken ct = default)
    {
        var snapshot = await _access.GetSnapshotAsync(ct);
        var visible = ProjectAccess.VisibleProjectPredicate(snapshot);

        // Booked app installs are pending rows too, but they are not platform-update moves:
        // the Upgrades page must not report "something is already booked" for a vendor
        // app or an AppSource update waiting for tonight, nor skip that environment in a
        // bulk version change.
        return await _db.OeEnvironmentUpgradeActions.AsNoTracking()
            .Where(a => a.Status == UpgradeActionStatus.Pending
                        && a.Kind != UpgradeActionKind.UploadApp && a.Kind != UpgradeActionKind.UpdateApp)
            .Where(a => _db.OeProjects.Where(visible)
                .Any(p => p.Id == a.ProjectId && p.DeletedAt == null))
            .OrderBy(a => a.ExecuteAfter)
            .Select(ToRow)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Every app install still booked on one environment - uploads and AppSource updates -
    /// in the order it will go, for the environment's Scheduled installs. Not capped like the history: a booking must not
    /// drop off the list because the environment has been busy. Reading needs only
    /// visibility, as the history does.
    /// </summary>
    public async Task<List<UpgradeActionRow>> ListBookedInstallsAsync(
        int projectId, int environmentId, CancellationToken ct = default)
    {
        await _access.EnsureCanViewAsync(projectId, ct);

        var rows = await _db.OeEnvironmentUpgradeActions.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EnvironmentId == environmentId
                        && (a.Kind == UpgradeActionKind.UploadApp || a.Kind == UpgradeActionKind.UpdateApp)
                        && a.Status == UpgradeActionStatus.Pending)
            .OrderBy(a => a.ExecuteAfter).ThenBy(a => a.BatchOrder).ThenBy(a => a.Id)
            .Select(ToRow)
            .ToListAsync(ct);
        return await WithWhatTheyWaitForAsync(projectId, environmentId, rows, ct);
    }

    /// <summary>
    /// The installs that hold a later window booking on the same Business Central
    /// environment until they are sent (#1629): any install not sent yet that a window
    /// chose the time for, or whose own time has come. A booking a person set for later
    /// holds nothing until its time. The worker drops the rows these hold from a sweep;
    /// the environment page names them, so a held row does not read "Starting shortly"
    /// for as long as it waits.
    /// </summary>
    internal static IQueryable<OeEnvironmentUpgradeAction> EarlierBookingsThatHold(
        IQueryable<OeEnvironmentUpgradeAction> actions, DateTime now) =>
        actions.Where(a => a.Status == UpgradeActionStatus.Pending
                           && a.SentAt == null
                           && (a.Kind == UpgradeActionKind.UploadApp || a.Kind == UpgradeActionKind.UpdateApp)
                           && (a.ScheduledByWindow != null || a.ExecuteAfter <= now));

    /// <summary>
    /// Names, on each pending window booking of one environment, the earlier booking it
    /// waits for (<see cref="EarlierBookingsThatHold"/>), looked up across every solution
    /// connected to that environment in Business Central, as the worker looks.
    /// </summary>
    private async Task<List<UpgradeActionRow>> WithWhatTheyWaitForAsync(
        int projectId, int environmentId, List<UpgradeActionRow> rows, CancellationToken ct)
    {
        var candidates = rows.Where(r => r.IsPending && r.SentAt == null && IsAppInstall(r.Kind)).Select(r => r.Id).ToList();
        if (candidates.Count == 0) return rows;
        var windowed = await _db.OeEnvironmentUpgradeActions.AsNoTracking()
            .Where(a => candidates.Contains(a.Id) && a.ScheduledByWindow != null)
            .Select(a => a.Id)
            .ToListAsync(ct);
        if (windowed.Count == 0) return rows;

        var here = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.Id == environmentId && e.ProjectId == projectId)
            .Select(e => new { e.Project!.BcTenantId, e.Name })
            .FirstOrDefaultAsync(ct);
        if (here is null) return rows;
        var name = here.Name.ToUpperInvariant();

        var now = _clock.GetUtcNow().UtcDateTime;
        var holding = EarlierBookingsThatHold(_db.OeEnvironmentUpgradeActions.AsNoTracking(), now);
        // A shared environment's other solutions book on their own rows, matched by name
        // ignoring case (UpgradeActionWorker.EnvironmentKey); a solution with no tenant yet
        // counts as its own environment.
        holding = here.BcTenantId is { } tenant
            ? holding.Where(a => a.Project!.BcTenantId == tenant && a.Environment!.Name.ToUpper() == name)
            : holding.Where(a => a.ProjectId == projectId && a.Environment!.Name.ToUpper() == name);
        var holders = await holding
            .OrderBy(a => a.RequestedAt).ThenBy(a => a.BatchOrder ?? 0).ThenBy(a => a.Id)
            .Select(a => new { a.ProjectId, a.RequestedAt, Label = a.PackageFileName ?? a.AppName })
            .ToListAsync(ct);
        if (holders.Count == 0) return rows;

        // The earlier booking may be another solution's, and a Private one this person cannot
        // see: its app is named only when its solution is visible to them
        // (.design/teams-and-visibility.md).
        var holderProjects = holders.Select(h => h.ProjectId).Distinct().ToList();
        var snapshot = await _access.GetSnapshotAsync(ct);
        var visibleProjects = (await _db.OeProjects.AsNoTracking()
                .Where(ProjectAccess.VisibleProjectPredicate(snapshot))
                .Where(p => holderProjects.Contains(p.Id))
                .Select(p => p.Id)
                .ToListAsync(ct))
            .ToHashSet();

        var held = windowed.ToHashSet();
        return rows.Select(r =>
        {
            if (!held.Contains(r.Id)) return r;
            var first = holders.FirstOrDefault(h => h.RequestedAt < r.RequestedAt);
            if (first is null) return r;
            return r with
            {
                WaitsForEarlierBooking = true,
                WaitsFor = visibleProjects.Contains(first.ProjectId) ? first.Label : null,
            };
        }).ToList();
    }

    /// <summary>The one projection every read of the table shares, so a new column reaches every list at once.</summary>
    private static readonly System.Linq.Expressions.Expression<Func<OeEnvironmentUpgradeAction, UpgradeActionRow>> ToRow =
        a => new UpgradeActionRow(
            a.Id, a.ProjectId, a.EnvironmentId, a.Kind, a.Status,
            a.RequestedBy, a.RequestedAt, a.ExecuteAfter, a.SentAt, a.Outcome,
            a.CancelledBy, a.CancelledAt, a.TargetVersion,
            a.UpgradeId, a.Upgrade != null ? a.Upgrade.Name : null, a.PackageFileName, a.BatchId, a.BatchOrder,
            a.AppName, a.Kind == UpgradeActionKind.UpdateApp ? a.BcAppId : null, a.PrerequisiteAppIds,
            null, false, a.UpdateResult, a.UpdateCheckedAt, a.Automatic, a.GatewayCommandId);

    // ── Shared with the worker ──────────────────────────────────────────

    /// <summary>
    /// Performs one action against Business Central through the Stage 3 writes, which
    /// re-read the environment live, re-validate, re-mirror the cached row and record the
    /// audit entry. Used by both the immediate path here and
    /// <see cref="UpgradeActionWorker"/>, so a slot fired tonight does exactly what
    /// pressing the button would have done.
    /// <para>With <paramref name="fromUpgrade"/>, a start's <paramref name="targetVersion"/>
    /// is the upgrade's release, which the start selects if another update is next;
    /// otherwise it is the update a booking was made for, and anything else is refused.</para>
    /// </summary>
    internal async Task RunAsync(
        int projectId, int environmentId, UpgradeActionKind kind, string? targetVersion, CancellationToken ct,
        bool fromUpgrade = false)
    {
        switch (kind)
        {
            case UpgradeActionKind.PushDateToLatest:
                await _connections.PushUpdateDateToLatestAsync(projectId, environmentId, ct);
                break;
            case UpgradeActionKind.RunNow:
                // A booked start carries the version it was booked for, and refuses another (#1234).
                // One run from an upgrade starts the upgrade's release instead (see above).
                if (fromUpgrade && targetVersion is not null)
                {
                    await _connections.RunUpdateNowAsync(projectId, environmentId, ct, upgradeVersion: targetVersion);
                }
                else
                {
                    await _connections.RunUpdateNowAsync(projectId, environmentId, ct, targetVersion);
                }
                break;
            case UpgradeActionKind.SelectVersion:
                // The write itself also lets a solution manager through, which suits the
                // environment page, but every action here was booked on the
                // environment-updates grant. Held to the same grant now, so a person taken
                // off the update team since booking doesn't get the slot fired anyway.
                await _access.EnsureCanManageEnvironmentUpdatesAsync(projectId, ct);
                // SelectTargetVersionAsync re-reads the offer list live and refuses a version
                // no longer offered, so a mirror a sweep old can't send a stale pick.
                await _connections.SelectTargetVersionAsync(
                    projectId, environmentId,
                    targetVersion ?? throw new InvalidOperationException("A version change was run without a target version."),
                    ct);
                break;
            default:
                throw new InvalidOperationException($"{kind} is recorded, never run.");
        }
    }

    /// <summary>
    /// Sends a booked upload (<see cref="UpgradeActionKind.UploadApp"/> with a package on
    /// the row) when its slot arrives and waits for the install to finish. Only the
    /// worker calls this: every upload is booked through
    /// <see cref="ProjectConnectionService.InstallUploadedAppsAsync"/>, and none is sent
    /// from a page request.
    /// </summary>
    internal Task<BcAppOperationResult> RunUploadAsync(
        int projectId, int environmentId, string fileName, byte[] package,
        Func<BcAppOperation, CancellationToken, Task> accepted, CancellationToken ct, Action? progress = null) =>
        _connections.SendBookedUploadAsync(projectId, environmentId, package, fileName, accepted, ct, progress);

    /// <summary>
    /// Sends a booked AppSource update (<see cref="UpgradeActionKind.UpdateApp"/>) when its
    /// slot arrives and waits for it to finish. Only the worker calls this, as for an upload.
    /// </summary>
    internal Task<BcAppOperationResult> RunUpdateAsync(
        int projectId, int environmentId, Guid appId, string targetVersion, IReadOnlyCollection<Guid> agreedPrerequisiteAppIds,
        Func<BcAppOperation, CancellationToken, Task> accepted, CancellationToken ct, Action? progress = null) =>
        _connections.SendBookedUpdateAsync(projectId, environmentId, appId, targetVersion, agreedPrerequisiteAppIds, accepted, ct, progress);

    /// <summary>
    /// Asks Business Central again how a booked install it had already accepted ended
    /// (<see cref="UpgradeActionKind.UploadApp"/> or <see cref="UpgradeActionKind.UpdateApp"/>),
    /// and waits for it. Only the worker calls this, for an install it did not see finish.
    /// </summary>
    internal Task<BcAppOperationResult> ConfirmInstallAsync(
        int projectId, int environmentId, Guid appId, Guid operationId, CancellationToken ct, Action? progress = null) =>
        _connections.ConfirmBookedInstallAsync(projectId, environmentId, appId, operationId, ct, progress);

    /// <summary>
    /// True for the kinds that install an app - an upload or an AppSource update. They are
    /// booked by the solution's managers, take minutes, and the worker runs them one at a
    /// time in their own pass; the rest are the update team's platform-update moves.
    /// </summary>
    public static bool IsAppInstall(UpgradeActionKind kind) =>
        kind is UpgradeActionKind.UploadApp or UpgradeActionKind.UpdateApp;

    /// <summary>
    /// The kinds this service runs, and the version rule between them: a version change
    /// must say which version, and the date moves must not (they act on the update
    /// already chosen, so a version on them would be a claim the history can't honour).
    /// Returns the version trimmed, or null.
    /// </summary>
    private static string? ValidateKind(UpgradeActionKind kind, string? targetVersion)
    {
        var version = string.IsNullOrWhiteSpace(targetVersion) ? null : targetVersion.Trim();
        switch (kind)
        {
            case UpgradeActionKind.SelectVersion when version is null:
                throw new PlanValidationException(new Dictionary<string, string>
                {
                    ["TargetVersion"] = "Choose the version to update to.",
                });
            case UpgradeActionKind.SelectVersion when version.Length > 32:
                throw new PlanValidationException(new Dictionary<string, string>
                {
                    ["TargetVersion"] = "That isn't a Business Central version.",
                });
            case UpgradeActionKind.SelectVersion:
                return version;
            case UpgradeActionKind.PushDateToLatest or UpgradeActionKind.RunNow when version is not null:
                throw new PlanValidationException(new Dictionary<string, string>
                {
                    ["TargetVersion"] = "Only a version change takes a version; moving or starting an update acts on the one already chosen.",
                });
            case UpgradeActionKind.PushDateToLatest or UpgradeActionKind.RunNow:
                return null;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind,
                    "Only moving the date, starting the update and changing the version can be requested here.");
        }
    }

    private async Task<string?> EnvironmentNameAsync(int environmentId, CancellationToken ct) =>
        await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.Id == environmentId)
            .Select(e => e.Name)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// What the feed says about an action that worked. Plain words; the date moves name no
    /// version because they act on whichever is chosen, while a version change says which
    /// version it set, since that is the whole of what it did.
    /// </summary>
    /// <param name="fileName">The uploaded file, or for an AppSource update the app's name.</param>
    internal static string SuccessOutcome(UpgradeActionKind kind, string? targetVersion = null, string? environmentName = null, string? fileName = null) =>
        kind switch
        {
            UpgradeActionKind.UpdateApp => environmentName is { Length: > 0 }
                ? $"{fileName} was updated to {targetVersion} on {environmentName}."
                : $"{fileName} was updated to {targetVersion}.",
            UpgradeActionKind.PushDateToLatest => "The update date was moved out to the latest Business Central allows.",
            UpgradeActionKind.UploadApp => environmentName is { Length: > 0 }
                ? $"{fileName} was installed on {environmentName}."
                : $"{fileName} was installed.",
            UpgradeActionKind.SelectVersion => environmentName is { Length: > 0 }
                ? $"Set the next version to {targetVersion} on {environmentName}."
                : $"Set the next version to {targetVersion}.",
            _ => "Business Central was told to start the update, ignoring the environment's update window.",
        };

    /// <summary>
    /// What the feed says about an action that didn't work. The feed is read days later,
    /// so it has to be written in the past tense: the refusals themselves are worded for
    /// somebody standing at the form ("...right now. Try again once it finishes."), and
    /// left as they are they would claim, a week on, that an environment is still busy.
    ///
    /// <para>So the entry leads with what did not happen, and the refusal follows as what
    /// we were told <em>at the time</em> — which stays true however long ago it was.
    /// Advice aimed at the person standing at the form is dropped for the same reason:
    /// "try again once it finishes" is an instruction, and a history entry is not the
    /// place to be given one.</para>
    /// </summary>
    internal static string FailureOutcome(UpgradeActionKind kind, string reason, string? targetVersion = null, string? fileName = null)
    {
        var lead = kind switch
        {
            UpgradeActionKind.PushDateToLatest => "The update date wasn't moved.",
            UpgradeActionKind.UploadApp => $"{fileName} wasn't installed.",
            UpgradeActionKind.UpdateApp => $"{fileName} wasn't updated to {targetVersion}.",
            UpgradeActionKind.SelectVersion => $"The next version wasn't changed to {targetVersion}.",
            _ => "The update didn't start.",
        };
        var trimmed = WithoutLiveAdvice(reason).Trim();
        return trimmed.Length == 0 ? lead : $"{lead} Reason given at the time: {trimmed}";
    }

    /// <summary>
    /// Drops a trailing "Try again ..." / "Reopen ..." / "Re-enter ..." sentence from a
    /// refusal. Those are things to do <em>now</em>, and the feed is a record of what
    /// happened. Only a whole trailing sentence is removed, so a refusal that never had
    /// one comes back untouched.
    /// </summary>
    private static string WithoutLiveAdvice(string reason)
    {
        var sentences = reason.Split(". ", StringSplitOptions.RemoveEmptyEntries);
        if (sentences.Length < 2) return reason;

        var last = sentences[^1].TrimStart();
        var isAdvice = last.StartsWith("Try again", StringComparison.OrdinalIgnoreCase)
            || last.StartsWith("Reopen", StringComparison.OrdinalIgnoreCase)
            || last.StartsWith("Re-enter", StringComparison.OrdinalIgnoreCase)
            || last.StartsWith("Refresh", StringComparison.OrdinalIgnoreCase);
        if (!isAdvice) return reason;

        return string.Join(". ", sentences[..^1]).TrimEnd() is var kept && kept.EndsWith('.') ? kept : kept + ".";
    }

    private static string AlreadyOverMessage(UpgradeActionStatus status) => status switch
    {
        UpgradeActionStatus.Cancelled => "This action was already cancelled.",
        UpgradeActionStatus.Sent => "This action has already run, so there is nothing left to cancel.",
        _ => "This action has already finished, so there is nothing left to cancel.",
    };
}

/// <summary>
/// One entry in an environment's activity feed: what was asked for, by whom, when it is
/// due or was sent, and how it went.
/// </summary>
/// <param name="UpgradeId">The planned upgrade the action was run from; null for an ad hoc one (issue #984).</param>
/// <param name="UpgradeName">That upgrade's name ("28.5 in November 2026"), so the history can say which wave; null with it.</param>
public sealed record UpgradeActionRow(
    int Id,
    int ProjectId,
    int EnvironmentId,
    UpgradeActionKind Kind,
    UpgradeActionStatus Status,
    string RequestedBy,
    DateTime RequestedAt,
    DateTime ExecuteAfter,
    DateTime? SentAt,
    string? Outcome,
    string? CancelledBy,
    DateTime? CancelledAt,
    string? TargetVersion = null,
    int? UpgradeId = null,
    string? UpgradeName = null,
    /// <summary>The file a booked or sent upload carried, so the feed can name it. Null for every other kind.</summary>
    string? PackageFileName = null,
    /// <summary>The multi-app upload this row belongs to, and its place in it (from zero). Null for a single upload and every other kind.</summary>
    Guid? BatchId = null,
    int? BatchOrder = null,
    /// <summary>A booked AppSource update's app name. Null for every other kind and for the update records made before updates could be booked.</summary>
    string? AppName = null,
    /// <summary>The app a booked AppSource update moves. Null for every other kind.</summary>
    Guid? AppId = null,
    /// <summary>The apps a booked AppSource update was agreed to bring along. Null for every other kind.</summary>
    IReadOnlyList<Guid>? PrerequisiteAppIds = null,
    /// <summary>For a booked install that waits for one booked before it on the same environment (#1629), what that one installs: null when it is not waiting, or when the earlier booking is on a solution this person cannot see.</summary>
    string? WaitsFor = null,
    /// <summary>True when the install waits for one booked before it on the same environment (#1629), whether or not <see cref="WaitsFor"/> can name it.</summary>
    bool WaitsForEarlierBooking = false,
    /// <summary>How a sent start's platform update ended, once the worker saw it end (#1711). Null otherwise.</summary>
    PlatformUpdateResult? UpdateResult = null,
    /// <summary>When the worker last asked about a sent start's update: with <see cref="UpdateResult"/>, when it saw the update end.</summary>
    DateTime? UpdateCheckedAt = null,
    /// <summary>True for an action the workbench booked itself (the date move after a finished update).</summary>
    bool Automatic = false,
    /// <summary>The gateway command a service tier action on an on-premises environment rides on (#1371). Null for every other kind.</summary>
    long? GatewayCommandId = null,
    /// <summary>The service tier a service tier action named, <c>SERVER / INSTANCE</c>, read from its command. Null for every other kind.</summary>
    string? TierName = null,
    /// <summary>
    /// Where a service tier action's command stands while it is not finished: the gateway
    /// has not picked it up yet, or is running it. Null once it is finished, and for every
    /// other kind. Such a row reads as <see cref="UpgradeActionStatus.Pending"/> meanwhile,
    /// though nothing about it can be cancelled.
    /// </summary>
    ALDevToolbox.Services.Gateways.ServiceTierProgress? TierProgress = null,
    /// <summary>
    /// The database a service tier action's tier serves, <c>SERVER\INSTANCE / Database</c> as the
    /// gateway last read it, so a restart of every tier on it can name it. Null when not read,
    /// and for every other kind.
    /// </summary>
    string? TierDatabase = null,
    /// <summary>The server setting a settings change named (#1796), read from its command. Null for every other kind.</summary>
    string? SettingKey = null)
{
    /// <summary>True for a service tier action on an on-premises environment (#1371).</summary>
    public bool IsServiceTierAction => UpgradeActionService.IsServiceTierAction(Kind);

    /// <summary>What a held booking says instead of "Starting shortly"; null when it is not held.</summary>
    public string? WaitingText => !WaitsForEarlierBooking ? null
        : WaitsFor is { } first ? $"Waits for {first}, booked before it"
        : "Waits for an app booked before it on this environment";

    /// <summary>True while the action is still waiting for its slot — the only state with a Cancel.</summary>
    public bool IsPending => Status == UpgradeActionStatus.Pending;

    /// <summary>
    /// True when somebody booked this for a later slot rather than running it there and
    /// then. An immediate action fires when it is asked for, so its two timestamps match;
    /// a booking's fire time is deliberately later. The tolerance absorbs the moment
    /// between composing the row and saving it.
    ///
    /// <para>The distinction is what an entry's headline turns on: "Booked the update"
    /// and "Started the update" are opposite claims, and a booking that has been
    /// cancelled must still read as a booking.</para>
    /// </summary>
    public bool IsBooking => ExecuteAfter > RequestedAt.AddSeconds(30);

    /// <summary>
    /// The requester's name on its own. <see cref="RequestedBy"/> is the audit log's
    /// <c>"name &lt;email&gt;"</c> form, which is right for a log and noisy in a sentence
    /// somebody reads; the email goes on the tooltip instead.
    /// </summary>
    public string RequestedByName => NameOf(RequestedBy);

    /// <summary>The requester's email, or null when the stored string carries none.</summary>
    public string? RequestedByEmail => EmailOf(RequestedBy);

    /// <summary>The canceller's name on its own, or null when nobody cancelled this.</summary>
    public string? CancelledByName => CancelledBy is { Length: > 0 } who ? NameOf(who) : null;

    /// <summary>The canceller's email, or null.</summary>
    public string? CancelledByEmail => CancelledBy is { Length: > 0 } who ? EmailOf(who) : null;

    /// <summary>The name part of a stored <c>"name &lt;email&gt;"</c> actor string; the whole string when it carries no email.</summary>
    internal static string NameOf(string actor)
    {
        var bracket = actor.IndexOf(" <", StringComparison.Ordinal);
        return bracket > 0 ? actor[..bracket] : actor;
    }

    private static string? EmailOf(string actor)
    {
        var bracket = actor.IndexOf(" <", StringComparison.Ordinal);
        if (bracket < 0 || !actor.EndsWith('>')) return null;
        return actor[(bracket + 2)..^1];
    }

    internal static UpgradeActionRow From(OeEnvironmentUpgradeAction a) => new(
        a.Id, a.ProjectId, a.EnvironmentId, a.Kind, a.Status,
        a.RequestedBy, a.RequestedAt, a.ExecuteAfter, a.SentAt, a.Outcome,
        a.CancelledBy, a.CancelledAt, a.TargetVersion, a.UpgradeId, a.Upgrade?.Name,
        UpdateResult: a.UpdateResult, UpdateCheckedAt: a.UpdateCheckedAt, Automatic: a.Automatic);

    /// <summary>
    /// When the thing this row records went wrong or finished: for a start whose update the
    /// worker saw end, when it saw that (#1711); otherwise when it was sent, or asked for.
    /// </summary>
    public DateTime SettledAt => UpdateResult is not null && UpdateCheckedAt is { } ended ? ended : SentAt ?? RequestedAt;
}
