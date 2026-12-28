using ALDevToolbox.Services;
using ALDevToolbox.Services.Backups;

namespace ALDevToolbox.Startup;

/// <summary>
/// The polled schedulers. Queue-backed workers are registered next to the
/// services they drain (see Services/Workers/ for the shared base classes).
/// </summary>
public static class BackgroundWorkerRegistration
{
    /// <summary>Registers the scheduled background work.</summary>
    public static IServiceCollection AddBackgroundWorkers(this IServiceCollection services, bool singleTenantMode)
    {
        // Every scheduler below honours its own DISABLE_* opt-out inside the service
        // (see Services/Workers/PolledScheduler.cs), so registration is unconditional
        // except where a second condition applies.
        services.AddHostedService<BackupScheduler>();
        // Daily VACUUM over the Object Explorer content tables.
        services.AddHostedService<ALDevToolbox.Services.ObjectExplorer.Import.ObjectExplorerVacuumScheduler>();
        // Refreshes per-org storage snapshots so StorageBar reads a cached row rather
        // than counting every tenanted table on each navigation.
        // Single-tenant mode hides the StorageBar entirely, so there's nothing to feed —
        // skip the timer there too.
        if (!singleTenantMode)
        {
            services.AddHostedService<ALDevToolbox.Services.Organizations.UsageSnapshotScheduler>();
        }
        // Daily import of new Microsoft OnPrem releases for orgs that opted in
        // (OrganizationSettings.AutoImportReleasesEnabled); runs in single- and
        // multi-tenant alike.
        services.AddHostedService<ALDevToolbox.Services.ObjectExplorer.Import.ReleaseAutoImportScheduler>();
        // Enqueues scheduled SaaS deliveries when due, and fails restart-orphaned ones on its
        // first sweep.
        services.AddHostedService<ALDevToolbox.Services.ObjectExplorer.Delivery.DeliveryScheduler>();
        // Expires gateway commands nobody collected, fails ones a gateway went quiet on,
        // clears spent gateway request tokens and tells Admins when a gateway goes
        // offline or comes back. See .design/on-prem-gateway.md.
        services.AddHostedService<ALDevToolbox.Services.Gateways.GatewayCommandSweep>();
        // Sends service tier restarts booked for later when they come due, and tells the
        // person who booked one when it did not go through (#1788).
        services.AddHostedService<ALDevToolbox.Services.Gateways.ServiceTierBookingWorker>();
        // Sends queued test runs to the test hosts while a test container is free, queues
        // the after-build and nightly runs, and takes in results. See .design/test-pipelines.md.
        services.AddHostedService<ALDevToolbox.Services.Testing.TestRunDispatcher>();
        // Follows on-premises deployments once their run has handed them to a gateway
        // command: copies its progress into the deployment and finishes it when the
        // command ends. See .design/on-prem-gateway.md.
        services.AddHostedService<ALDevToolbox.Services.ObjectExplorer.Delivery.GatewayDeliveryFollower>();
        // Tells a solution's followers 30 and 7 days before an on-premises licence
        // expires, and when it has (#1369). See .design/on-prem-gateway.md, "Licences".
        services.AddHostedService<ALDevToolbox.Services.Notifications.LicenceExpiryScheduler>();
        // Nightly preview check: builds each opted-in pipeline against the next minor
        // and next major Business Central previews, as the person who turned it on.
        services.AddHostedService<ALDevToolbox.Services.ObjectExplorer.Projects.PreviewCheckScheduler>();
        // Nightly sweep that re-reads every BC-connected project's environments, keeping the
        // mirrored next-platform-update columns fresh for the fleet view.
        services.AddHostedService<ALDevToolbox.Services.ObjectExplorer.Bc.EnvironmentRefreshScheduler>();
        // Nightly pass over every GitHub-connected organisation's tracked repositories,
        // learning from the translation files that have changed since the last one.
        services.AddHostedService<ALDevToolbox.Services.Translation.TranslationMemoryIngestScheduler>();
        // Mirrors Microsoft's BCQuality knowledge base into Postgres for the MCP
        // tools: a first ingest shortly after startup, then daily. With the refresh
        // disabled the tools report an empty knowledge base rather than failing.
        // See .design/bcquality.md.
        services.AddHostedService<ALDevToolbox.Services.BcQuality.BcQualityRefreshScheduler>();
        // Daily sweep of each org's connected GitHub organisation for AL repositories
        // no solution tracks yet, so the Solutions page can offer them without probing
        // GitHub on a page render. See .design/github-integration-phase2.md.
        services.AddHostedService<ALDevToolbox.Services.GitHub.RepositoryDiscoveryScheduler>();
        // Asks GitHub to resend webhook deliveries the endpoint refused or never
        // answered, and closes pull-request builds a restart cut short (#1121).
        services.AddHostedService<ALDevToolbox.Services.GitHub.GitHubWebhookRecoveryScheduler>();
        // Reads the address ranges GitHub sends webhooks from, at start-up and daily,
        // so the webhook can refuse other senders before reading a body (#1201).
        services.AddHostedService<ALDevToolbox.Services.GitHub.GitHubHookAddressRefreshScheduler>();
        // Nightly drift check after the environment refresh: measures every tracked
        // repository against its solution's environment again, then opens the update
        // pull requests of the solutions that asked for that (#1104).
        services.AddHostedService<ALDevToolbox.Services.GitHub.DependencyDriftScheduler>();
        // Daily refresh of the modules copied from a GitHub repository, for the
        // repositories that send no pushes (#1415).
        services.AddHostedService<ALDevToolbox.Services.Templates.ModuleSourceRefreshScheduler>();
        // Periodic prune of old login_attempts rows so the table doesn't grow
        // unbounded (the rate-limiter only reads a ~15-minute window). See issue #403.
        services.AddHostedService<ALDevToolbox.Services.Account.LoginAttemptPruneScheduler>();
        // Writes the stored log lines for /site-admin/logs and deletes the ones past
        // the retention setting. The provider that feeds it is added in Program.cs.
        services.AddHostedService<ALDevToolbox.Services.Logging.StoredLogWriter>();
        // Adds the counted page views and assistant tool calls to the usage tables
        // and deletes rows past retention. The tally it drains is registered in
        // AddAppCore. See .design/usage.md.
        services.AddHostedService<ALDevToolbox.Services.Activity.ActivityWriter>();
        // Removes expired, revoked and redeemed OAuth tokens and the dead
        // authorizations behind them, which nothing else deletes. See #1259.
        services.AddHostedService<ALDevToolbox.Services.OAuth.OAuthTokenPruneScheduler>();
        // Sends the queued transactional email, retries what fails, and prunes
        // what it no longer needs to keep. See issue #790.
        services.AddHostedService<ALDevToolbox.Services.EmailOutboxScheduler>();
        // Sends the daily and weekly notification digests, and drops items that
        // waited too long. See .design/notifications.md.
        services.AddHostedService<ALDevToolbox.Services.Notifications.NotificationDigestScheduler>();
        // Closes expired Sealed links, tells senders theirs were opened, and deletes
        // closed ones after a month. See .design/sealed.md.
        services.AddHostedService<ALDevToolbox.Services.Sealed.SealedLinkScheduler>();
        // Adds each newly shipped Business Central release wave to every org's
        // application-version catalogue, read daily off the Microsoft symbol feed.
        services.AddHostedService<ALDevToolbox.Services.Templates.ApplicationVersionSyncScheduler>();
        // Warns when running pipeline builds are short of processor or memory, the sign
        // the build limit is set higher than the server can carry (#1169).
        services.AddHostedService<ALDevToolbox.Services.ObjectExplorer.Import.BuildResourceMonitor>();
        return services;
    }
}
