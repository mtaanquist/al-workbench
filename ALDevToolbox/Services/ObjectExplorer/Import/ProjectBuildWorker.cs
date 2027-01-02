using ALDevToolbox.Data;
using ALDevToolbox.Services.Workers;

namespace ALDevToolbox.Services.ObjectExplorer.Import;

/// <summary>
/// One of the workers that run project and pull request builds from
/// <see cref="ProjectBuildQueue"/>. <see cref="ProjectBuildQueue.MaxConcurrency"/> of
/// them wait side by side (#1137) and the queue's limit decides how many build at once
/// (#1164), each one build at a time, with the same job code
/// <see cref="ReleaseImportWorker"/> runs for imports. Each has a heartbeat of its own,
/// so one stuck build shows as one stuck worker.
/// </summary>
public sealed class ProjectBuildWorker : ReleaseImportWorker
{
    private readonly ProjectBuildQueue _queue;
    private readonly IServiceProvider _services;

    public ProjectBuildWorker(
        int slot,
        ProjectBuildQueue queue,
        IServiceProvider services,
        ILogger<ReleaseImportWorker> logger,
        WorkerHeartbeatRegistry heartbeats,
        // Optional so the tests that build it by hand keep compiling; production DI
        // always supplies the singleton, so the base holds builds back during a restore.
        Operations.MaintenanceModeState? maintenance = null)
        : base(queue.Reader, services, logger, heartbeats, $"{nameof(ProjectBuildWorker)} {slot}", maintenance)
    {
        _queue = queue;
        _services = services;
    }

    /// <summary>
    /// A pull-request build is followed by clearing what a few earlier ones stored
    /// before they became compile-only (#1972). The build's place in the queue is
    /// given back first, so the build waiting behind it (usually the push build of
    /// the merge) starts at once instead of waiting for deletes nobody is waiting
    /// on; this worker stays busy with them, and there are more workers than places.
    /// </summary>
    protected override async Task RunJobAsync(ReleaseImportJob job, CancellationToken ct)
    {
        await base.RunJobAsync(job, ct).ConfigureAwait(false);
        if (job.Source is not ReleaseImportSource.PullRequestBuild) return;

        _queue.Complete(job);
        using var orgScope = AmbientOrganizationScope.Enter(job.Identity);
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Projects.PullRequestBuildCleanup>()
            .ClearStoredDataAsync(ct).ConfigureAwait(false);
    }

    protected override void OnJobFinished(ReleaseImportJob job) => _queue.Complete(job);
}
