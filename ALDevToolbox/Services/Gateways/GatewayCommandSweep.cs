using ALDevToolbox.Services.Notifications;
using ALDevToolbox.Services.Workers;

namespace ALDevToolbox.Services.Gateways;

/// <summary>
/// The on-premises gateway sweep, every 30 seconds per organisation: expires queued
/// commands nobody collected by their claim deadline ("The gateway was offline"),
/// fails claimed or running ones nobody has reported on for ten minutes, clears
/// spent request tokens, prunes old machine readings, and tells the organisation's Admins when a gateway goes
/// offline or comes back.
///
/// <para>Like <see cref="ObjectExplorer.Delivery.DeliveryScheduler"/>, it visits one
/// organisation at a time inside that organisation's
/// <see cref="AmbientOrganizationScope"/>, so every read and write behaves exactly as
/// in a request and nothing here crosses the tenant fence. Opt out with
/// <c>DISABLE_GATEWAY_COMMAND_SWEEP=1</c>; commands then wait past their deadline
/// until it is back on. See <c>.design/on-prem-gateway.md</c>, "Commands".</para>
/// </summary>
public sealed class GatewayCommandSweep : PolledScheduler
{
    public const string DisableEnvVar = "DISABLE_GATEWAY_COMMAND_SWEEP";

    private readonly IServiceProvider _services;
    private readonly ILogger<GatewayCommandSweep> _logger;

    public GatewayCommandSweep(IServiceProvider services, ILogger<GatewayCommandSweep> logger, WorkerHeartbeatRegistry heartbeats,
        // Optional so the tests that build it by hand keep compiling; production DI
        // always supplies the singleton, so the base skips its ticks during a restore.
        Operations.MaintenanceModeState? maintenance = null)
        : base(logger, heartbeats, nameof(GatewayCommandSweep),
            pollInterval: TimeSpan.FromSeconds(30),
            // A tick is a handful of updates per organisation, and a few notifications.
            maxActiveDuration: TimeSpan.FromMinutes(5),
            maxIdleSilence: TimeSpan.FromMinutes(3),
            disableEnvVar: DisableEnvVar,
            maintenance: maintenance)
    {
        _services = services;
        _logger = logger;
    }

    /// <summary>
    /// When the loop first ran: silence before it says nothing about a gateway. Internal so
    /// a test can set it without the loop.
    /// </summary>
    internal DateTime? ListeningSince { get; set; }

    /// <summary>When machine readings were last pruned; null before the first pass.</summary>
    private DateTime? _metricsPrunedAt;

    protected override Task TickAsync(CancellationToken ct)
    {
        ListeningSince ??= (_services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        return SweepAsync(ct);
    }

    /// <summary>One pass over every organisation. Internal so a test can drive it without the loop.</summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        var now = (_services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var pruneMetrics = _metricsPrunedAt is not { } pruned || now - pruned >= GatewayMetricsService.PruneInterval;
        if (pruneMetrics) _metricsPrunedAt = now;
        foreach (var (orgId, isSystem) in await SweptOrganizations.ListAsync(_services, ct).ConfigureAwait(false))
        {
            try
            {
                using var ambient = AmbientOrganizationScope.Enter(
                    AmbientOrganizationScope.OrganizationIdentity.ForOrganization(orgId, isSystem));
                await using var scope = _services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<GatewayCommandService>().SweepAsync(ListeningSince, ct).ConfigureAwait(false);
                await scope.ServiceProvider.GetRequiredService<GatewayNotifier>().NotifyTransitionsAsync(ListeningSince, ct).ConfigureAwait(false);
                // Machine readings past their retention (#1809), once an hour.
                if (pruneMetrics) await scope.ServiceProvider.GetRequiredService<GatewayMetricsService>().PruneAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Gateway command sweep failed for organisation {OrganizationId}.", orgId);
            }
        }
    }
}
