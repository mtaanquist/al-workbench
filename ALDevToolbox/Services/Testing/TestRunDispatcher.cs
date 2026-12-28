using ALDevToolbox.Data;
using ALDevToolbox.Services.Workers;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.Testing;

/// <summary>
/// Moves test runs along (v14): takes in the runs whose test host has finished, queues the
/// after-build and nightly runs, and sends queued runs while fewer than "Test containers
/// at once" are out across the site. Each organisation is visited in its own
/// <see cref="AmbientOrganizationScope"/> and only its own gateways run its tests, so
/// nothing here crosses the tenant fence; the site-wide limit is summed from those visits.
/// Opt out with <c>DISABLE_TEST_RUNS=1</c>; queued runs then wait. See
/// <c>.design/test-pipelines.md</c>, "Runs".
/// </summary>
public sealed class TestRunDispatcher : PolledScheduler
{
    public const string DisableEnvVar = "DISABLE_TEST_RUNS";

    private readonly IServiceProvider _services;
    private readonly ILogger<TestRunDispatcher> _logger;

    public TestRunDispatcher(IServiceProvider services, ILogger<TestRunDispatcher> logger, WorkerHeartbeatRegistry heartbeats,
        Operations.MaintenanceModeState? maintenance = null)
        : base(logger, heartbeats, nameof(TestRunDispatcher),
            pollInterval: TimeSpan.FromSeconds(30),
            // A tick reads command rows and queues a few commands; it never waits on a test host.
            maxActiveDuration: TimeSpan.FromMinutes(5),
            maxIdleSilence: TimeSpan.FromMinutes(3),
            disableEnvVar: DisableEnvVar,
            maintenance: maintenance)
    {
        _services = services;
        _logger = logger;
    }

    protected override Task TickAsync(CancellationToken ct) => SweepAsync(ct);

    /// <summary>One pass over every organisation. Internal so a test can drive it without the loop.</summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        var organizations = await SweptOrganizations.ListAsync(_services, ct).ConfigureAwait(false);
        var limit = await ContainerLimitAsync(ct).ConfigureAwait(false);

        // First every organisation's runs that ended, so the count of runs out is current.
        var running = 0;
        var waiting = new List<(int Id, bool IsSystem)>();
        foreach (var (orgId, isSystem) in organizations)
        {
            try
            {
                using var ambient = AmbientOrganizationScope.Enter(AmbientOrganizationScope.OrganizationIdentity.ForOrganization(orgId, isSystem));
                await using var scope = _services.CreateAsyncScope();
                var runs = scope.ServiceProvider.GetRequiredService<TestRunService>();
                running += await runs.SettleAsync(ct).ConfigureAwait(false);
                await runs.QueueAutomaticAsync(ct).ConfigureAwait(false);
                waiting.Add((orgId, isSystem));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Test run sweep failed for organisation {OrganizationId}; tried again on the next sweep.", orgId);
            }
        }

        // Then send what fits under the site-wide limit.
        var budget = limit - running;
        foreach (var (orgId, isSystem) in waiting)
        {
            if (budget <= 0 || ct.IsCancellationRequested) break;
            try
            {
                using var ambient = AmbientOrganizationScope.Enter(AmbientOrganizationScope.OrganizationIdentity.ForOrganization(orgId, isSystem));
                await using var scope = _services.CreateAsyncScope();
                budget -= await scope.ServiceProvider.GetRequiredService<TestRunService>().DispatchAsync(budget, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Sending test runs failed for organisation {OrganizationId}; tried again on the next sweep.", orgId);
            }
        }
    }

    /// <summary>"Test containers at once" from the site settings, else the default.</summary>
    private async Task<int> ContainerLimitAsync(CancellationToken ct)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // system_settings is a singleton with no tenant filter.
        var stored = await db.SystemSettings.AsNoTracking().Select(s => s.TestContainerConcurrency).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return stored is int value && value >= TestPipelineLimits.MinContainers ? Math.Min(value, TestPipelineLimits.MaxContainers) : TestPipelineLimits.DefaultContainers;
    }
}
