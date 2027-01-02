using System.Collections.Concurrent;
using ALDevToolbox.Data;
using ALDevToolbox.Services.Workers;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// Asks again, every few minutes, whether the workbench's own open pull requests can be
/// merged (#1938). The merge is first tried the moment the workbench's build of a pull
/// request passes, but a repository's own workflows often finish later, and GitHub can
/// still be working out whether it merges cleanly; without a second look those pull
/// requests would never be merged.
///
/// <para>Walks the organisations that turned the setting on and have GitHub connected,
/// each under its own <see cref="AmbientOrganizationScope"/> (the organisations table has
/// no tenant filter, so listing it needs no bypass), and tries each branch the workbench
/// pushed to in the last <see cref="MaxAge"/>. A pull request that is merged or closed
/// drops out. Opt out with <c>DISABLE_WORKBENCH_PR_MERGE_SCHEDULER=1</c>.</para>
/// </summary>
public sealed class WorkbenchPullRequestMergeScheduler : PolledScheduler
{
    /// <summary>A branch the workbench has not pushed to for this long is left to people.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);

    /// <summary>
    /// Why each recorded branch head was last left open, by row id and pull request (a
    /// row is reused when the workbench opens a new pull request on the same branch). The sweep asks every
    /// few minutes and its attempts log at Debug, so without this nobody could see why a
    /// pull request never merges; with it each reason is logged once, when it changes.
    /// </summary>
    private readonly ConcurrentDictionary<(int Id, int PullRequestNumber), string> _lastReasons = new();

    private readonly IServiceProvider _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<WorkbenchPullRequestMergeScheduler> _logger;

    public WorkbenchPullRequestMergeScheduler(
        IServiceProvider services,
        TimeProvider clock,
        ILogger<WorkbenchPullRequestMergeScheduler> logger,
        WorkerHeartbeatRegistry heartbeats,
        Operations.MaintenanceModeState? maintenance = null)
        : base(logger, heartbeats, nameof(WorkbenchPullRequestMergeScheduler),
            pollInterval: TimeSpan.FromMinutes(5),
            maxActiveDuration: TimeSpan.FromMinutes(15),
            maxIdleSilence: TimeSpan.FromMinutes(15),
            disableEnvVar: "DISABLE_WORKBENCH_PR_MERGE_SCHEDULER",
            maintenance: maintenance)
    {
        _services = services;
        _clock = clock;
        _logger = logger;
    }

    protected override Task TickAsync(CancellationToken ct) => SweepAsync(ct);

    /// <summary>One pass over every organisation. Internal so a test can drive it. Returns how many were merged.</summary>
    internal async Task<int> SweepAsync(CancellationToken ct)
    {
        var merged = 0;
        foreach (var (orgId, isSystem) in await SweptOrganizations.ListAsync(_services, ct).ConfigureAwait(false))
        {
            try
            {
                merged += await SweepOrganizationAsync(orgId, isSystem, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "WorkbenchPullRequestMergeScheduler failed for org {OrgId}.", orgId);
            }
        }
        return merged;
    }

    private async Task<int> SweepOrganizationAsync(int orgId, bool isSystem, CancellationToken ct)
    {
        using var ambient = AmbientOrganizationScope.Enter(
            AmbientOrganizationScope.OrganizationIdentity.ForOrganization(orgId, isSystem));
        await using var scope = _services.CreateAsyncScope();
        var merges = scope.ServiceProvider.GetRequiredService<WorkbenchPullRequestMergeService>();
        var settings = await merges.GetSettingsAsync(ct).ConfigureAwait(false);
        if (!settings.VersionUpdates && !settings.WorkspaceFiles) return 0;

        var status = await scope.ServiceProvider.GetRequiredService<GitHubConnectionService>().GetStatusAsync(ct).ConfigureAwait(false);
        if (status.InstallationId is not long installationId) return 0;

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var since = _clock.GetUtcNow().UtcDateTime - MaxAge;
        // Old rows go first: nobody is waiting on them, and they would only be asked about forever.
        await db.GitHubWorkbenchBranchHeads.Where(h => h.UpdatedAt < since).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var heads = await db.GitHubWorkbenchBranchHeads.AsNoTracking()
            .Where(h => h.Trusted)
            .OrderBy(h => h.Id)
            .Select(h => new { h.Id, h.Repository, h.PullRequestNumber, h.HeadSha })
            .ToListAsync(ct).ConfigureAwait(false);

        var merged = 0;
        foreach (var head in heads)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await merges.TryMergeAsync(
                installationId, head.Repository, head.PullRequestNumber, head.HeadSha, ct, fromSweep: true).ConfigureAwait(false);
            if (outcome == WorkbenchMergeOutcome.Merged)
            {
                merged++;
                _lastReasons.TryRemove((head.Id, head.PullRequestNumber), out _);
            }
            else if (outcome is WorkbenchMergeOutcome.NotOpen or WorkbenchMergeOutcome.NotWorkbenchPullRequest)
            {
                // Merged by a person, closed, or no longer ours to merge: nothing to come back for.
                await db.GitHubWorkbenchBranchHeads.Where(h => h.Id == head.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                _lastReasons.TryRemove((head.Id, head.PullRequestNumber), out _);
            }
            else if (merges.LastSkipReason is { } reason
                     && (!_lastReasons.TryGetValue((head.Id, head.PullRequestNumber), out var previous) || previous != reason))
            {
                _lastReasons[(head.Id, head.PullRequestNumber)] = reason;
                _logger.LogInformation(
                    "Left the workbench's pull request #{PullRequestNumber} on {Repository} open: {Reason}. Asking again every few minutes.",
                    head.PullRequestNumber, head.Repository, reason);
            }
        }
        if (merged > 0)
        {
            _logger.LogInformation("Merged {Count} of the workbench's pull request(s) in organisation {OrgId}.", merged, orgId);
        }
        return merged;
    }
}
