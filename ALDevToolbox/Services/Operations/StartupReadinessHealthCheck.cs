using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ALDevToolbox.Services.Operations;

/// <summary>
/// Reports whether startup work (EF migrations, first-run seed, bootstrap
/// admin) has finished. Drives the <c>/readyz</c> endpoint so reverse proxies
/// only route traffic to a fully-initialised container, and goes red again
/// once shutdown has begun, so neither a proxy nor a paused page resuming
/// after a deploy (<c>ReconnectModal.razor.js</c>) lands on the process that
/// is on its way out.
/// </summary>
public sealed class StartupReadinessHealthCheck : IHealthCheck
{
    private readonly StartupReadinessState _state;
    private readonly IHostApplicationLifetime _lifetime;

    public StartupReadinessHealthCheck(StartupReadinessState state, IHostApplicationLifetime lifetime)
    {
        _state = state;
        _lifetime = lifetime;
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (_lifetime.ApplicationStopping.IsCancellationRequested)
            return Task.FromResult(HealthCheckResult.Unhealthy("The app is shutting down."));
        return Task.FromResult(_state.IsReady
            ? HealthCheckResult.Healthy("Startup work complete.")
            : HealthCheckResult.Unhealthy("Startup work has not finished."));
    }
}
