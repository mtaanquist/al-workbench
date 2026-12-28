using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Gateways;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALWorkbench.Gateway.Contracts;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.Testing;

/// <summary>
/// Test runs (v14): starting one by hand, queueing the automatic ones, handing queued runs
/// to a test host as <c>run-tests</c> gateway commands while a test container is free, and
/// taking in the results when the command ends. The <c>oe_test_runs</c> row is the queue,
/// so a run queued before a deploy is sent after it. Everything runs under the query
/// filter: the UI calls it inside a request, and <see cref="TestRunDispatcher"/> inside one
/// organisation's ambient scope at a time. See <c>.design/test-pipelines.md</c>, "Runs".
/// </summary>
public sealed class TestRunService
{
    /// <summary>Runs listed on a test pipeline.</summary>
    public const int ListLimit = 50;

    /// <summary>Nightly runs are queued from this hour (UTC), after the nightly preview checks.</summary>
    public const int NightlyHourUtc = 2;

    /// <summary>A build finished longer ago than this does not start an after-build run, so a new pipeline does not test old builds.</summary>
    public static readonly TimeSpan AfterBuildWindow = TimeSpan.FromHours(24);

    public const string NoBuildMessage = "The build pipeline has no successful build with test apps yet. Turn on \"Compile test apps\" on it and build it, then run the tests.";

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ProjectAccess _access;
    private readonly GatewayCommandService _commands;
    private readonly TestLicenceService _licence;
    private readonly BcArtifactService _artifacts;
    private readonly AlCompilerProvisioner _compiler;
    private readonly TimeProvider _clock;
    private readonly ILogger<TestRunService> _logger;

    public TestRunService(
        AppDbContext db,
        IOrganizationContext orgContext,
        ProjectAccess access,
        GatewayCommandService commands,
        TestLicenceService licence,
        BcArtifactService artifacts,
        AlCompilerProvisioner compiler,
        TimeProvider clock,
        ILogger<TestRunService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _access = access;
        _commands = commands;
        _licence = licence;
        _artifacts = artifacts;
        _compiler = compiler;
        _clock = clock;
        _logger = logger;
    }

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organisation in scope; test run call made outside an authenticated request or organisation scope.");

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    // ---------------------------------------------------------------- people

    /// <summary>
    /// Queues a run of <paramref name="testPipelineId"/> on its build pipeline's latest
    /// successful build with test apps. Anyone who may manage the solution may start one,
    /// also on a disabled pipeline. Returns the run's id.
    /// </summary>
    /// <exception cref="PlanValidationException">Keyed <c>build</c> when there is no build to test.</exception>
    public async Task<int> StartAsync(int testPipelineId, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var pipeline = await _db.OeTestPipelines.AsNoTracking()
            .Where(t => t.Id == testPipelineId && t.Project!.DeletedAt == null && t.ArchivedAt == null)
            .Select(t => new { t.Id, t.ProjectId, OwnerId = t.Project!.CreatedByUserId, t.BuildPipelineId, t.BcVersion })
            .FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException($"Test pipeline {testPipelineId} not found.");
        if (!await _access.CanManageAsync(pipeline.ProjectId, pipeline.OwnerId, ct))
        {
            throw new UnauthorizedAccessException("You can't start test runs on this solution.");
        }
        var buildId = await LatestTestableBuildIdAsync(pipeline.BuildPipelineId, ct)
            ?? throw new PlanValidationException(new Dictionary<string, string> { ["build"] = NoBuildMessage });

        var run = NewRun(orgId, pipeline.Id, buildId, TestRunTrigger.Manual, pipeline.BcVersion, _orgContext.CurrentUserId);
        _db.OeTestRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Queued test run {RunId} of test pipeline {TestPipelineId} on build {BuildId}, started by hand.", run.Id, pipeline.Id, buildId);
        return run.Id;
    }

    /// <summary>Whether the caller may start or cancel runs of <paramref name="testPipelineId"/>.</summary>
    public async Task<bool> CanStartAsync(int testPipelineId, CancellationToken ct = default)
    {
        var owner = await _db.OeTestPipelines.AsNoTracking()
            .Where(t => t.Id == testPipelineId && t.Project!.DeletedAt == null)
            .Select(t => new { t.ProjectId, OwnerId = t.Project!.CreatedByUserId })
            .FirstOrDefaultAsync(ct);
        return owner is not null && await _access.CanManageAsync(owner.ProjectId, owner.OwnerId, ct);
    }

    /// <summary>
    /// Whether this organisation has a test host: an approved gateway whose settings file
    /// has a <c>[test_host]</c> section, online or not. Without one, runs wait.
    /// </summary>
    public async Task<bool> HasTestHostAsync(CancellationToken ct = default)
    {
        var policies = await _db.Gateways.AsNoTracking()
            .Where(g => g.State == GatewayState.Approved && g.RevokedAt == null && g.EffectivePolicyJson != null)
            .Select(g => g.EffectivePolicyJson)
            .ToListAsync(ct);
        return policies.Any(p => OnPremisesDeployFacts.ParsePolicy(p)?.TestHost is not null);
    }

    /// <summary>The latest runs of a test pipeline, newest first.</summary>
    public async Task<List<TestRunRow>> ListAsync(int testPipelineId, CancellationToken ct = default)
    {
        var projectId = await _db.OeTestPipelines.AsNoTracking()
            .Where(t => t.Id == testPipelineId && t.Project!.DeletedAt == null)
            .Select(t => (int?)t.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (projectId is null) return [];
        await _access.EnsureCanViewAsync(projectId.Value, ct);
        return await _db.OeTestRuns.AsNoTracking()
            .Where(r => r.TestPipelineId == testPipelineId)
            .OrderByDescending(r => r.QueuedAt).ThenByDescending(r => r.Id)
            .Take(ListLimit)
            .Select(r => new TestRunRow(
                r.Id, r.Status, r.Trigger, r.ProjectBuildId, r.ProjectBuild!.Pipeline!.Name, r.ProjectBuild.Branch,
                r.BcVersion, r.QueuedAt, r.SentAt, r.FinishedAt, r.Passed, r.Failed, r.Skipped,
                r.StartedByUser != null ? r.StartedByUser.DisplayName : null))
            .ToListAsync(ct);
    }

    /// <summary>One run with its results, failures first, or null when it doesn't exist in this organisation.</summary>
    public async Task<TestRunDetail?> GetAsync(int runId, CancellationToken ct = default)
    {
        var head = await _db.OeTestRuns.AsNoTracking()
            .Where(r => r.Id == runId && r.TestPipeline!.Project!.DeletedAt == null)
            .Select(r => new
            {
                r.Id,
                r.TestPipelineId,
                PipelineName = r.TestPipeline!.Name,
                r.TestPipeline.ProjectId,
                ProjectName = r.TestPipeline.Project!.Name,
                r.Status,
                r.Trigger,
                r.BcTarget,
                r.ProjectBuildId,
                r.BcVersion,
                r.ArtifactUrl,
                GatewayName = r.Gateway != null ? r.Gateway.Name : null,
                StartedBy = r.StartedByUser != null ? r.StartedByUser.DisplayName : null,
                r.QueuedAt,
                r.SentAt,
                r.FinishedAt,
                r.Passed,
                r.Failed,
                r.Skipped,
                r.ResultsCut,
                r.FailureMessage,
                r.Log,
                r.GatewayCommandId,
            })
            .FirstOrDefaultAsync(ct);
        if (head is null) return null;
        await _access.EnsureCanViewAsync(head.ProjectId, ct);

        var log = head.Log;
        if (log is null && head.Status == TestRunStatus.Running && head.GatewayCommandId is { } commandId)
        {
            log = (await _commands.ReadProgressAsync(commandId, 0, ct))?.NewLog;
        }
        var results = await _db.OeTestRunResults.AsNoTracking()
            .Where(r => r.TestRunId == runId)
            .OrderBy(r => r.Status == GatewayTestStatuses.Failed ? 0 : r.Status == GatewayTestStatuses.Skipped ? 2 : 1)
            .ThenBy(r => r.CodeunitId).ThenBy(r => r.Id)
            .Select(r => new TestRunResultRow(r.CodeunitId, r.CodeunitName, r.Method, r.Status, r.Message, r.DurationMs))
            .ToListAsync(ct);
        return new TestRunDetail(
            head.Id, head.TestPipelineId, head.PipelineName, head.ProjectId, head.ProjectName, head.Status, head.Trigger, head.BcTarget,
            head.ProjectBuildId, head.BcVersion, head.ArtifactUrl, head.GatewayName, head.StartedBy, head.QueuedAt, head.SentAt, head.FinishedAt,
            head.Passed, head.Failed, head.Skipped, head.ResultsCut, head.FailureMessage, log, results);
    }

    /// <summary>
    /// Calls off a run no test host has taken yet. A run already sent cannot be: the test
    /// host has it, and it ends on its own. True when it was cancelled.
    /// </summary>
    public async Task<bool> CancelAsync(int runId, CancellationToken ct = default)
    {
        var run = await _db.OeTestRuns.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new { r.TestPipelineId })
            .FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException($"Test run {runId} not found.");
        if (!await CanStartAsync(run.TestPipelineId, ct)) throw new UnauthorizedAccessException("You can't cancel test runs on this solution.");
        var now = Now;
        var cancelled = await _db.OeTestRuns
            .Where(r => r.Id == runId && r.Status == TestRunStatus.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, TestRunStatus.Cancelled)
                .SetProperty(r => r.FinishedAt, now), ct);
        if (cancelled > 0) _logger.LogInformation("Test run {RunId} was cancelled before it was sent.", runId);
        return cancelled > 0;
    }

    // ---------------------------------------------------------------- the dispatcher's side

    /// <summary>
    /// Queues the runs nobody starts by hand: one after each successful build of an
    /// after-build pipeline's build pipeline (its latest, finished within a day and after
    /// the pipeline was set up), and one a night on the latest successful build for a
    /// nightly pipeline. Each is queued once. Returns how many it queued.
    /// </summary>
    public async Task<int> QueueAutomaticAsync(CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var now = Now;
        var pipelines = await _db.OeTestPipelines.AsNoTracking()
            .Where(t => t.DisabledAt == null && t.Project!.DeletedAt == null && t.BuildPipeline!.DeletedAt == null
                        && (t.RunsWhen == TestPipelineTrigger.AfterBuild || t.RunsWhen == TestPipelineTrigger.Nightly))
            .Select(t => new { t.Id, t.BuildPipelineId, t.RunsWhen, t.BcVersion, t.CreatedAt })
            .ToListAsync(ct);
        var queued = 0;
        var startOfDay = now.Date;
        foreach (var pipeline in pipelines)
        {
            if (pipeline.RunsWhen == TestPipelineTrigger.AfterBuild)
            {
                var since = Max(pipeline.CreatedAt, now - AfterBuildWindow);
                var build = await TestableBuilds(pipeline.BuildPipelineId)
                    .Where(b => b.FinishedAt >= since)
                    .Select(b => (int?)b.Id)
                    .FirstOrDefaultAsync(ct);
                if (build is null || await _db.OeTestRuns.AnyAsync(r => r.TestPipelineId == pipeline.Id && r.ProjectBuildId == build, ct)) continue;
                _db.OeTestRuns.Add(NewRun(orgId, pipeline.Id, build.Value, TestRunTrigger.AfterBuild, pipeline.BcVersion, null));
                queued++;
            }
            else if (now.Hour >= NightlyHourUtc
                     && !await _db.OeTestRuns.AnyAsync(r => r.TestPipelineId == pipeline.Id && r.Trigger == TestRunTrigger.Nightly && r.QueuedAt >= startOfDay, ct)
                     && await LatestTestableBuildIdAsync(pipeline.BuildPipelineId, ct) is { } build)
            {
                _db.OeTestRuns.Add(NewRun(orgId, pipeline.Id, build, TestRunTrigger.Nightly, pipeline.BcVersion, null));
                queued++;
            }
        }
        if (queued > 0)
        {
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Queued {Count} automatic test run(s) for organisation {OrganizationId}.", queued, orgId);
        }
        return queued;
    }

    /// <summary>
    /// Takes in every sent run whose gateway command has ended: its results, counts, log
    /// and how it ended. Returns how many runs are still out afterwards, which is what
    /// counts against "Test containers at once".
    /// </summary>
    public async Task<int> SettleAsync(CancellationToken ct = default)
    {
        RequireOrganizationId();
        var running = await _db.OeTestRuns.AsNoTracking()
            .Where(r => r.Status == TestRunStatus.Running)
            .Select(r => new { r.Id, r.GatewayCommandId })
            .ToListAsync(ct);
        var stillOut = 0;
        foreach (var run in running)
        {
            try
            {
                if (!await SettleOneAsync(run.Id, run.GatewayCommandId, ct)) stillOut++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One run that cannot be taken in must not hold up the others: it ends as
                // could-not-run, and the rest of the sweep goes on.
                _logger.LogError(ex, "Taking in test run {RunId} failed; it is ended as could not run.", run.Id);
                _db.ChangeTracker.Clear();
                await ForceErrorAsync(run.Id, "AL Workbench could not read what the test machine reported.", ct);
            }
        }
        return stillOut;
    }

    /// <summary>Takes in one sent run; false while its command is still going.</summary>
    private async Task<bool> SettleOneAsync(int runId, long? gatewayCommandId, CancellationToken ct)
    {
        var run = new { Id = runId, GatewayCommandId = gatewayCommandId };
        {
            var progress = run.GatewayCommandId is { } commandId ? await _commands.ReadProgressAsync(commandId, 0, ct) : null;
            if (progress is null)
            {
                await FinishAsync(run.Id, TestRunStatus.Error, "The test host's record of this run is gone.", null, null, ct);
                return true;
            }
            if (!progress.IsFinal) return false;
            var result = GatewayRunTestsResult.FromJson(progress.Result);
            if (progress.Status == GatewayCommandStatus.Succeeded && result is not null)
            {
                await FinishAsync(run.Id, result.Failed > 0 ? TestRunStatus.Failed : TestRunStatus.Passed, null, result, progress.NewLog, ct);
            }
            else
            {
                var message = progress.Status == GatewayCommandStatus.Expired
                    ? "The test host did not collect the run in time. Check that its gateway is running."
                    : progress.FailureMessage ?? "The test host gave no reason.";
                await FinishAsync(run.Id, TestRunStatus.Error, message, result, progress.NewLog, ct);
            }
            return true;
        }
    }

    private async Task ForceErrorAsync(int runId, string message, CancellationToken ct)
    {
        var now = Now;
        await _db.OeTestRuns
            .Where(r => r.Id == runId && (r.Status == TestRunStatus.Queued || r.Status == TestRunStatus.Running))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, TestRunStatus.Error)
                .SetProperty(r => r.FinishedAt, now)
                .SetProperty(r => r.FailureMessage, message), ct);
    }

    /// <summary>
    /// Sends up to <paramref name="budget"/> queued runs to this organisation's test hosts,
    /// people's runs first, then runs after a build, then nightly runs, oldest first in each.
    /// A run goes to an approved, online gateway that reports a <c>[test_host]</c> section
    /// and has a container free by its own count. A run that cannot be sent for a reason of
    /// its own (no build left, no artifact) ends as could-not-run; with no free test host it
    /// waits. Returns how many it sent.
    /// </summary>
    public async Task<int> DispatchAsync(int budget, CancellationToken ct = default)
    {
        RequireOrganizationId();
        if (budget <= 0) return 0;
        var queued = await _db.OeTestRuns.AsNoTracking()
            .Where(r => r.Status == TestRunStatus.Queued)
            .Select(r => new { r.Id, r.Trigger, r.QueuedAt })
            .ToListAsync(ct);
        if (queued.Count == 0) return 0;

        var hosts = await FreeTestHostsAsync(ct);
        var sent = 0;
        foreach (var run in queued.OrderBy(r => TestRunTrigger.Priority(r.Trigger)).ThenBy(r => r.QueuedAt).ThenBy(r => r.Id))
        {
            if (sent >= budget) break;
            var host = hosts.FirstOrDefault(h => h.Free > 0);
            if (host is null) break;
            bool wasSent;
            try
            {
                wasSent = await SendAsync(run.Id, host.GatewayId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // nuget.org or the artifact index unreachable, say: the run waits for the next tick.
                _logger.LogWarning(ex, "Test run {RunId} could not be sent; tried again on the next sweep.", run.Id);
                _db.ChangeTracker.Clear();
                continue;
            }
            if (wasSent)
            {
                host.Free--;
                sent++;
            }
        }
        return sent;
    }

    private sealed class FreeHost(int gatewayId, int free)
    {
        public int GatewayId { get; } = gatewayId;
        public int Free { get; set; } = free;
    }

    private async Task<List<FreeHost>> FreeTestHostsAsync(CancellationToken ct)
    {
        var onlineSince = Now - GatewayService.OnlineWindow;
        var gateways = await _db.Gateways.AsNoTracking()
            .Where(g => g.State == GatewayState.Approved && g.RevokedAt == null && g.LastSeenAt >= onlineSince && g.EffectivePolicyJson != null)
            .OrderBy(g => g.Id)
            .Select(g => new { g.Id, g.EffectivePolicyJson })
            .ToListAsync(ct);
        var busy = await _db.OeTestRuns.AsNoTracking()
            .Where(r => r.Status == TestRunStatus.Running && r.GatewayId != null)
            .GroupBy(r => r.GatewayId!.Value)
            .Select(g => new { GatewayId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.GatewayId, g => g.Count, ct);
        var hosts = new List<FreeHost>();
        foreach (var gateway in gateways)
        {
            if (OnPremisesDeployFacts.ParsePolicy(gateway.EffectivePolicyJson)?.TestHost is not { } testHost) continue;
            var free = testHost.Containers - busy.GetValueOrDefault(gateway.Id);
            if (free > 0) hosts.Add(new FreeHost(gateway.Id, free));
        }
        return hosts;
    }

    /// <summary>
    /// Builds and queues the <c>run-tests</c> command for one run, then marks the run sent,
    /// compare-and-set on its status so a run cancelled meanwhile takes its command back.
    /// </summary>
    private async Task<bool> SendAsync(int runId, int gatewayId, CancellationToken ct)
    {
        var run = await _db.OeTestRuns.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new
            {
                r.Id,
                r.BcTarget,
                r.StartedByUserId,
                r.ProjectBuildId,
                Build = r.ProjectBuild == null ? null : new
                {
                    r.ProjectBuild.Status,
                    r.ProjectBuild.BcArtifactVersion,
                    r.ProjectBuild.BcTarget,
                    Country = r.ProjectBuild.Project!.DefaultArtifactCountry,
                },
            })
            .FirstAsync(ct);
        if (run.Build is null || run.Build.Status != ProjectBuildStatus.Ready)
        {
            await FinishAsync(runId, TestRunStatus.Error, "The build this run was for is gone or did not succeed.", null, null, ct);
            return false;
        }

        GatewayCommandRequest request;
        string artifactUrl;
        try
        {
            artifactUrl = await ArtifactUrlAsync(run.BcTarget, run.Build.BcArtifactVersion, run.Build.BcTarget, run.Build.Country, ct);
            var apps = await _db.OeProjectBuildArtifacts.AsNoTracking()
                .Where(a => a.ProjectBuildId == run.ProjectBuildId)
                .OrderBy(a => a.Id)
                .Select(a => new { a.Id, a.FileName, a.AppId, a.AppName, a.AppVersion })
                .ToListAsync(ct);
            var tests = await _db.OeProjectBuildTestApps.AsNoTracking()
                .Where(a => a.ProjectBuildId == run.ProjectBuildId)
                .OrderBy(a => a.Id)
                .Select(a => new { a.FileName, a.AppId, a.AppName, a.AppVersion, a.Content })
                .ToListAsync(ct);
            if (tests.Count == 0) throw new TestRunRefusal("The build has no test apps. Turn on \"Compile test apps\" on its build pipeline and build again.");
            if (apps.Concat<object>(tests).Count() > GatewayRunTestsLimits.MaxApps)
            {
                throw new TestRunRefusal($"The build has more than {GatewayRunTestsLimits.MaxApps} apps, the most one test run publishes.");
            }

            var (toolVersion, toolHash) = await _compiler.ResolveTestToolAsync(ProjectBuildTarget.IsPreview(run.Build.BcTarget) || run.BcTarget != TestPipelineVersion.Build, ct);
            var licence = await _licence.ReadAsync(ct);
            var files = new List<GatewayCommandFileInput>();
            var listed = new List<GatewayRunTestsApp>();
            foreach (var app in apps)
            {
                files.Add(GatewayCommandFileInput.FromArtifact(app.FileName, app.Id));
                listed.Add(new GatewayRunTestsApp { File = app.FileName, Id = app.AppId ?? string.Empty, Name = app.AppName, Version = app.AppVersion });
            }
            foreach (var test in tests)
            {
                files.Add(new GatewayCommandFileInput(test.FileName, test.Content));
                listed.Add(new GatewayRunTestsApp { File = test.FileName, Id = test.AppId ?? string.Empty, Name = test.AppName, Version = test.AppVersion, IsTest = true });
            }
            string? licenceFile = null;
            if (licence is { } file)
            {
                licenceFile = file.FileName;
                files.Add(new GatewayCommandFileInput(file.FileName, file.Content));
            }
            var parameters = new GatewayRunTestsParameters
            {
                ArtifactUrl = artifactUrl,
                Apps = listed,
                LicenceFile = licenceFile,
                AlToolVersion = toolVersion,
                AlToolSha512 = toolHash,
            };
            request = new GatewayCommandRequest(gatewayId, GatewayVerb.RunTests, parameters.ToParameters(),
                RequestedByUserId: run.StartedByUserId, Files: files);
        }
        catch (TestRunRefusal ex)
        {
            await FinishAsync(runId, TestRunStatus.Error, ex.Message, null, null, ct);
            return false;
        }

        // The command and the run's move to running commit together: a crash between them
        // can neither leave a command no run knows of (sent again next tick, so two
        // containers) nor a run cancelled meanwhile whose command still goes out.
        long commandId;
        await using (var transaction = await _db.Database.BeginTransactionAsync(ct))
        {
            try
            {
                commandId = await _commands.EnqueueAsync(request, ct);
            }
            catch (PlanValidationException ex) when (!ex.Errors.ContainsKey("gateway"))
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                await FinishAsync(runId, TestRunStatus.Error, string.Join(" ", ex.Errors.Values), null, null, ct);
                return false;
            }
            var now = Now;
            var marked = await _db.OeTestRuns
                .Where(r => r.Id == runId && r.Status == TestRunStatus.Queued)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, TestRunStatus.Running)
                    .SetProperty(r => r.GatewayId, gatewayId)
                    .SetProperty(r => r.GatewayCommandId, commandId)
                    .SetProperty(r => r.ArtifactUrl, artifactUrl)
                    .SetProperty(r => r.SentAt, now), ct);
            if (marked == 0)
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                return false;
            }
            await transaction.CommitAsync(ct);
        }
        _db.ChangeTracker.Clear();
        _commands.Wake(gatewayId);
        _logger.LogInformation("Sent test run {RunId} to gateway {GatewayId} as command {CommandId} on {ArtifactUrl}.", runId, gatewayId, commandId, artifactUrl);
        return true;
    }

    /// <summary>
    /// The Microsoft artifact a run starts its container from: the build's own version on
    /// the channel it compiled against, or the next minor or major Microsoft has published
    /// for the solution's country.
    /// </summary>
    private async Task<string> ArtifactUrlAsync(string target, string? buildVersion, string buildTarget, string? country, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(country)) throw new TestRunRefusal("The solution has no country code. Set one under the solution's settings.");
        country = country.Trim().ToLowerInvariant();
        string url;
        if (target == TestPipelineVersion.Build)
        {
            if (string.IsNullOrWhiteSpace(buildVersion)) throw new TestRunRefusal("The build does not record which Business Central version it compiled against. Build it again.");
            var channel = ProjectBuildTarget.IsPreview(buildTarget) ? BcArtifactChannel.Preview : BcArtifactChannel.Release;
            url = BcArtifactIndex.BuildApplicationUrl(buildVersion, country, channel);
        }
        else
        {
            var next = target == TestPipelineVersion.NextMajor ? BcBuildTarget.NextMajor : BcBuildTarget.NextMinor;
            var resolved = await _artifacts.ResolveTargetAsync(country, next, ct)
                ?? throw new TestRunRefusal($"Microsoft has not published {TestPipelineVersion.Describe(target).ToLowerInvariant()} for country '{country}' yet.");
            url = resolved.ApplicationUrl;
        }
        if (!GatewayRunTestsLimits.IsArtifactUrl(url)) throw new TestRunRefusal("The Business Central artifact is not one a test host starts.");
        return url;
    }

    private async Task FinishAsync(int runId, string status, string? failure, GatewayRunTestsResult? result, string? log, CancellationToken ct)
    {
        var run = await _db.OeTestRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null || TestRunStatus.IsFinal(run.Status)) return;
        run.Status = status;
        run.FinishedAt = Now;
        run.FailureMessage = failure is null ? null : Cut(failure, 4000);
        run.Log = log is null ? null : Cut(log, GatewayCommandService.MaxLogLength + 100);
        if (result is not null)
        {
            run.BcVersion = result.BcVersion is null ? null : Cut(result.BcVersion, 50);
            run.Passed = result.Passed;
            run.Failed = result.Failed;
            run.Skipped = result.Skipped;
            run.ResultsCut = result.ResultsCut;
            foreach (var test in result.Results)
            {
                run.Results.Add(new OeTestRunResult
                {
                    OrganizationId = run.OrganizationId,
                    CodeunitId = test.CodeunitId,
                    CodeunitName = test.CodeunitName is null ? null : Cut(test.CodeunitName, 250),
                    AppId = test.AppId is { Length: <= 36 } appId ? appId : null,
                    Method = Cut(test.Method, 250),
                    Status = test.Status is GatewayTestStatuses.Passed or GatewayTestStatuses.Failed or GatewayTestStatuses.Skipped ? test.Status : GatewayTestStatuses.Failed,
                    Message = test.Message is null ? null : Cut(test.Message, 4000),
                    DurationMs = test.DurationMs,
                });
            }
        }
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Test run {RunId} ended {Status}: {Passed} passed, {Failed} failed, {Skipped} skipped.", runId, status, run.Passed, run.Failed, run.Skipped);
    }

    private IQueryable<OeProjectBuild> TestableBuilds(int buildPipelineId) => _db.OeProjectBuilds.AsNoTracking()
        .Where(b => b.PipelineId == buildPipelineId && b.Status == ProjectBuildStatus.Ready
                    && b.Trigger != ProjectBuildTrigger.PreviewCheck && b.TestApps.Any())
        .OrderByDescending(b => b.FinishedAt).ThenByDescending(b => b.Id);

    private Task<int?> LatestTestableBuildIdAsync(int buildPipelineId, CancellationToken ct) =>
        TestableBuilds(buildPipelineId).Select(b => (int?)b.Id).FirstOrDefaultAsync(ct);

    private OeTestRun NewRun(int orgId, int pipelineId, int buildId, string trigger, string target, int? userId) => new()
    {
        OrganizationId = orgId,
        TestPipelineId = pipelineId,
        ProjectBuildId = buildId,
        Status = TestRunStatus.Queued,
        Trigger = trigger,
        BcTarget = target,
        StartedByUserId = userId,
        QueuedAt = Now,
    };

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>Cut to <paramref name="length"/>, without the NUL characters Postgres refuses in text.</summary>
    private static string Cut(string? value, int length)
    {
        var clean = (value ?? string.Empty).Replace("\0", string.Empty, StringComparison.Ordinal);
        return clean.Length <= length ? clean : clean[..length];
    }

    /// <summary>A reason of the run's own that it cannot be sent; it ends as could-not-run with this message.</summary>
    private sealed class TestRunRefusal(string message) : Exception(message);
}

public sealed record TestRunRow(
    int Id, string Status, string Trigger, int? BuildId, string? BuildPipelineName, string? Branch, string? BcVersion,
    DateTime QueuedAt, DateTime? SentAt, DateTime? FinishedAt, int Passed, int Failed, int Skipped, string? StartedBy);

public sealed record TestRunResultRow(int CodeunitId, string? CodeunitName, string Method, string Status, string? Message, long DurationMs);

public sealed record TestRunDetail(
    int Id, int TestPipelineId, string TestPipelineName, int ProjectId, string ProjectName, string Status, string Trigger, string BcTarget,
    int? BuildId, string? BcVersion, string? ArtifactUrl, string? GatewayName, string? StartedBy,
    DateTime QueuedAt, DateTime? SentAt, DateTime? FinishedAt, int Passed, int Failed, int Skipped, bool ResultsCut,
    string? FailureMessage, string? Log, IReadOnlyList<TestRunResultRow> Results);
