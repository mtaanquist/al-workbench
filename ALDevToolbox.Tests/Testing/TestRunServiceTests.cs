using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Configuration;
using ALDevToolbox.Services.Gateways;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Testing;
using ALDevToolbox.Tests.Auth;
using ALDevToolbox.Tests.Infrastructure;
using ALWorkbench.Gateway.Contracts;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Testing;

/// <summary>
/// Test runs (v14, <c>.design/test-pipelines.md</c>, "Runs"): starting one, queueing the
/// automatic ones once, sending queued runs as <c>run-tests</c> commands only while a test
/// container is free and in the queue's order, and taking in what the test host reports.
/// </summary>
public sealed class TestRunServiceTests : IDisposable
{
    private const string ToolVersion = "18.1.43.24897";
    private const string ToolHash = "aGFzaA==";

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(DateTime.UtcNow.Date.AddHours(3), TimeSpan.Zero));
    private readonly NuGetIndex _nuget = new();

    public TestRunServiceTests()
    {
        _db.OrgContext.IsSiteAdmin = true;
    }

    public void Dispose() => _db.Dispose();

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task Starting_a_run_queues_it_on_the_latest_build_with_test_apps()
    {
        var seed = await SeedAsync();
        var older = await SeedBuildAsync(seed, finishedAgo: TimeSpan.FromHours(2));
        var latest = await SeedBuildAsync(seed, finishedAgo: TimeSpan.FromHours(1));
        await SeedBuildAsync(seed, finishedAgo: TimeSpan.FromMinutes(10), testApps: false);

        var id = await Service().StartAsync(seed.TestPipelineId);

        var run = await StoredRun(id);
        run.ProjectBuildId.Should().Be(latest).And.NotBe(older);
        run.Status.Should().Be(TestRunStatus.Queued);
        run.Trigger.Should().Be(TestRunTrigger.Manual);
    }

    [Fact]
    public async Task Without_a_build_with_test_apps_there_is_nothing_to_start()
    {
        var seed = await SeedAsync();
        await SeedBuildAsync(seed, testApps: false);

        var act = () => Service().StartAsync(seed.TestPipelineId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["build"].Should().Contain("Compile test apps");
    }

    [Fact]
    public async Task A_queued_run_goes_to_a_free_test_host_with_the_builds_apps_its_test_apps_and_the_licence()
    {
        var seed = await SeedAsync();
        var build = await SeedBuildAsync(seed);
        var gateway = await SeedGatewayAsync(containers: 1);
        await UploadLicenceAsync();
        var id = await Service().StartAsync(seed.TestPipelineId);

        (await Service().DispatchAsync(budget: 2)).Should().Be(1);

        var run = await StoredRun(id);
        run.Status.Should().Be(TestRunStatus.Running);
        run.GatewayId.Should().Be(gateway);
        run.ArtifactUrl.Should().Be("https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/onprem/29.1.40000.0/dk");
        await using var read = _db.NewContext();
        var command = await read.GatewayCommands.AsNoTracking().Include(c => c.Files).SingleAsync(c => c.Id == run.GatewayCommandId);
        command.Verb.Should().Be(GatewayVerb.RunTests);
        command.Files.Select(f => f.FileName).Should().BeEquivalentTo(["CRONUS_Core_1.0.0.0.app", "CRONUS_Core Tests_1.0.0.0.app", "CRONUS.bclicense"]);
        command.Files.Single(f => f.FileName == "CRONUS_Core_1.0.0.0.app").ProjectBuildArtifactId.Should().NotBeNull("the build's own app is sent by reference");
        var parameters = GatewayRunTestsParameters.FromCommand(JsonNode.Parse(command.ParametersJson) as JsonObject,
            command.Files.Select(f => new GatewayCommandFileMessage { Id = f.Id, Name = f.FileName }).ToList(), out var problem);
        problem.Should().BeNull();
        parameters!.AlToolVersion.Should().Be(ToolVersion);
        parameters.AlToolSha512.Should().Be(ToolHash);
        parameters.LicenceFile.Should().Be("CRONUS.bclicense");
        parameters.Apps.Single(a => a.IsTest).Name.Should().Be("CRONUS Core Tests");
        build.Should().Be(run.ProjectBuildId);
    }

    [Fact]
    public async Task Runs_wait_while_the_test_hosts_containers_are_busy_or_the_site_limit_is_reached()
    {
        var seed = await SeedAsync();
        await SeedBuildAsync(seed);
        await SeedGatewayAsync(containers: 1);
        var first = await Service().StartAsync(seed.TestPipelineId);
        var second = await Service().StartAsync(seed.TestPipelineId);

        (await Service().DispatchAsync(budget: 0)).Should().Be(0, "the site limit is used up elsewhere");
        (await Service().DispatchAsync(budget: 5)).Should().Be(1, "the gateway runs one container");
        (await Service().DispatchAsync(budget: 5)).Should().Be(0);

        (await StoredRun(first)).Status.Should().Be(TestRunStatus.Running);
        (await StoredRun(second)).Status.Should().Be(TestRunStatus.Queued);
    }

    [Fact]
    public async Task A_gateway_that_is_not_a_test_host_or_is_offline_gets_no_runs()
    {
        var seed = await SeedAsync();
        await SeedBuildAsync(seed);
        await SeedGatewayAsync(containers: null);
        await SeedGatewayAsync(containers: 2, lastSeenAgo: TimeSpan.FromHours(1));
        await Service().StartAsync(seed.TestPipelineId);

        (await Service().DispatchAsync(budget: 5)).Should().Be(0);
        (await Service().HasTestHostAsync()).Should().BeTrue("an offline test host is still the organisation's test host");
    }

    [Fact]
    public async Task People_go_first_then_runs_after_a_build_then_nightly_runs()
    {
        var seed = await SeedAsync();
        var build = await SeedBuildAsync(seed);
        await SeedGatewayAsync(containers: 1);
        var nightly = await SeedRunAsync(seed, build, TestRunTrigger.Nightly, queuedAgo: TimeSpan.FromHours(3));
        var after = await SeedRunAsync(seed, build, TestRunTrigger.AfterBuild, queuedAgo: TimeSpan.FromHours(2));
        var manual = await SeedRunAsync(seed, build, TestRunTrigger.Manual, queuedAgo: TimeSpan.FromHours(1));

        await Service().DispatchAsync(budget: 1);

        (await StoredRun(manual)).Status.Should().Be(TestRunStatus.Running);
        (await StoredRun(after)).Status.Should().Be(TestRunStatus.Queued);
        (await StoredRun(nightly)).Status.Should().Be(TestRunStatus.Queued);
    }

    [Fact]
    public async Task A_finished_command_ends_the_run_with_its_results_and_log()
    {
        var seed = await SeedAsync();
        await SeedBuildAsync(seed);
        await SeedGatewayAsync(containers: 2);
        var passing = await Service().StartAsync(seed.TestPipelineId);
        var failing = await Service().StartAsync(seed.TestPipelineId);
        var broken = await Service().StartAsync(seed.TestPipelineId);
        await Service().DispatchAsync(budget: 2);
        (await Service().SettleAsync()).Should().Be(2, "both runs are still out");

        await CompleteAsync(passing, succeeded: true, Result(passed: 2, failed: 0));
        await CompleteAsync(failing, succeeded: true, Result(passed: 1, failed: 1));

        (await Service().SettleAsync()).Should().Be(0);
        var passed = (await Service().GetAsync(passing))!;
        passed.Status.Should().Be(TestRunStatus.Passed);
        passed.BcVersion.Should().Be("29.1.40000.0");
        passed.Log.Should().Contain("Tests finished");
        var failed = (await Service().GetAsync(failing))!;
        failed.Status.Should().Be(TestRunStatus.Failed);
        failed.Results.Select(r => r.Status).Should().Equal(GatewayTestStatuses.Failed, GatewayTestStatuses.Passed);
        failed.Results[0].Message.Should().Be("Assert.AreEqual failed.");

        await Service().DispatchAsync(budget: 2);
        await CompleteAsync(broken, succeeded: false, new GatewayRunTestsResult { Step = GatewayTestRunSteps.PublishApps }.ToJson(),
            failure: "CRONUS Core could not be published: Table 50100 conflicts.");
        await Service().SettleAsync();
        var error = (await Service().GetAsync(broken))!;
        error.Status.Should().Be(TestRunStatus.Error);
        error.FailureMessage.Should().Be("CRONUS Core could not be published: Table 50100 conflicts.");
    }

    [Fact]
    public async Task After_build_and_nightly_runs_are_queued_once()
    {
        var seed = await SeedAsync(TestPipelineTrigger.AfterBuild);
        var nightly = await SeedTestPipelineAsync(seed.ProjectId, seed.BuildPipelineId, TestPipelineTrigger.Nightly, createdAgo: TimeSpan.FromDays(3));
        await SeedTestPipelineAsync(seed.ProjectId, seed.BuildPipelineId, TestPipelineTrigger.Manual, createdAgo: TimeSpan.FromDays(3));
        await SeedBuildAsync(seed, finishedAgo: TimeSpan.FromDays(2));
        var recent = await SeedBuildAsync(seed, finishedAgo: TimeSpan.FromMinutes(30));

        (await Service().QueueAutomaticAsync()).Should().Be(2);
        (await Service().QueueAutomaticAsync()).Should().Be(0, "each build is tested once and each night once");

        await using var read = _db.NewContext();
        var runs = await read.OeTestRuns.AsNoTracking().ToListAsync();
        runs.Should().HaveCount(2);
        runs.Should().OnlyContain(r => r.ProjectBuildId == recent);
        runs.Single(r => r.TestPipelineId == nightly).Trigger.Should().Be(TestRunTrigger.Nightly);
    }

    [Fact]
    public async Task Only_a_run_that_has_not_been_sent_can_be_cancelled()
    {
        var seed = await SeedAsync();
        await SeedBuildAsync(seed);
        await SeedGatewayAsync(containers: 1);
        var sent = await Service().StartAsync(seed.TestPipelineId);
        await Service().DispatchAsync(budget: 1);
        var waiting = await Service().StartAsync(seed.TestPipelineId);

        (await Service().CancelAsync(sent)).Should().BeFalse();
        (await Service().CancelAsync(waiting)).Should().BeTrue();
        (await StoredRun(waiting)).Status.Should().Be(TestRunStatus.Cancelled);
        (await Service().DispatchAsync(budget: 5)).Should().Be(0);
    }

    [Fact]
    public async Task Someone_who_cannot_manage_the_solution_cannot_start_a_run_and_another_organisation_sees_none()
    {
        var seed = await SeedAsync(visibility: ProjectVisibility.ReadOnly);
        await SeedBuildAsync(seed);
        var id = await Service().StartAsync(seed.TestPipelineId);
        var user = await GatewayTestKit.SeedUserAsync(_db, TestDb.DefaultOrgId, UserRole.User, "user@cronus.example");
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = user.Id;

        var start = () => Service().StartAsync(seed.TestPipelineId);
        await start.Should().ThrowAsync<UnauthorizedAccessException>();
        (await Service().ListAsync(seed.TestPipelineId)).Should().ContainSingle("a read-only solution's runs can still be read");

        _db.OrgContext.IsSiteAdmin = true;
        _db.OrgContext.CurrentOrganizationId = TestDb.OtherOrgId;
        (await Service().GetAsync(id)).Should().BeNull();
        (await Service().ListAsync(seed.TestPipelineId)).Should().BeEmpty();
    }

    // ---------------------------------------------------------------- helpers

    private static JsonObject Result(int passed, int failed)
    {
        var results = new List<GatewayTestResult>();
        for (var i = 0; i < failed; i++) results.Add(new GatewayTestResult { CodeunitId = 60000, CodeunitName = "CRONUS Tests", Method = "Fails" + i, Status = GatewayTestStatuses.Failed, Message = "Assert.AreEqual failed.", DurationMs = 5 });
        for (var i = 0; i < passed; i++) results.Add(new GatewayTestResult { CodeunitId = 60000, CodeunitName = "CRONUS Tests", Method = "Passes" + i, Status = GatewayTestStatuses.Passed, DurationMs = 5 });
        return new GatewayRunTestsResult { BcVersion = "29.1.40000.0", Step = GatewayTestRunSteps.Done, Passed = passed, Failed = failed, Results = results }.ToJson();
    }

    private async Task CompleteAsync(int runId, bool succeeded, JsonObject result, string? failure = null)
    {
        var commandId = (await StoredRun(runId)).GatewayCommandId!.Value;
        await using var ctx = _db.NewContext();
        var json = result.ToJsonString();
        await ctx.GatewayCommands.Where(c => c.Id == commandId).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Status, succeeded ? GatewayCommandStatus.Succeeded : GatewayCommandStatus.Failed)
            .SetProperty(c => c.ResultJson, json)
            .SetProperty(c => c.FailureMessage, failure)
            .SetProperty(c => c.Log, "Starting...\nTests finished.\n"));
    }

    private TestRunService Service()
    {
        var ctx = _db.NewContext();
        return new TestRunService(
            ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
            new GatewayCommandService(ctx, _db.OrgContext, new GatewayCommandSignal(), _clock, NullLogger<GatewayCommandService>.Instance),
            Licences(ctx),
            new BcArtifactService(_nuget, ctx, _db.OrgContext, NullLogger<BcArtifactService>.Instance),
            new AlCompilerProvisioner(_nuget, NullLogger<AlCompilerProvisioner>.Instance,
                new AlCompilerOptions { ExplicitAlcPath = Path.Combine(Path.GetTempPath(), "no-alc-" + Guid.NewGuid().ToString("N")) }),
            _clock, NullLogger<TestRunService>.Instance);
    }

    private TestLicenceService Licences(ALDevToolbox.Data.AppDbContext ctx) =>
        new(ctx, _db.OrgContext, _db.DataProtectionProvider, _clock, NullLogger<TestLicenceService>.Instance);

    private async Task UploadLicenceAsync()
    {
        await using var ctx = _db.NewContext();
        await Licences(ctx).UploadAsync("CRONUS.bclicense", "licence"u8.ToArray());
    }

    private async Task<OeTestRun> StoredRun(int id)
    {
        await using var read = _db.NewContext();
        return await read.OeTestRuns.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private sealed record Seed(int ProjectId, int BuildPipelineId, int TestPipelineId);

    private async Task<Seed> SeedAsync(string runsWhen = TestPipelineTrigger.Manual, ProjectVisibility visibility = ProjectVisibility.Public)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS " + Guid.NewGuid().ToString("N"),
            Visibility = visibility,
            DefaultArtifactCountry = "dk",
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = project.Id,
            Name = "Build " + Guid.NewGuid().ToString("N"),
            CompileTestApps = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        var testPipeline = await SeedTestPipelineAsync(project.Id, pipeline.Id, runsWhen, createdAgo: TimeSpan.FromDays(3));
        return new Seed(project.Id, pipeline.Id, testPipeline);
    }

    private async Task<int> SeedTestPipelineAsync(int projectId, int buildPipelineId, string runsWhen, TimeSpan createdAgo)
    {
        await using var ctx = _db.NewContext();
        var tp = new OeTestPipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            BuildPipelineId = buildPipelineId,
            Name = "Tests " + Guid.NewGuid().ToString("N"),
            BcVersion = TestPipelineVersion.Build,
            RunsWhen = runsWhen,
            CreatedAt = Now - createdAgo,
            UpdatedAt = Now - createdAgo,
        };
        ctx.OeTestPipelines.Add(tp);
        await ctx.SaveChangesAsync();
        return tp.Id;
    }

    private async Task<int> SeedBuildAsync(Seed seed, TimeSpan? finishedAgo = null, bool testApps = true)
    {
        await using var ctx = _db.NewContext();
        var finished = Now - (finishedAgo ?? TimeSpan.FromMinutes(5));
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = seed.ProjectId,
            PipelineId = seed.BuildPipelineId,
            Status = ProjectBuildStatus.Ready,
            Trigger = ProjectBuildTrigger.Manual,
            BcArtifactVersion = "29.1.40000.0",
            StartedAt = finished.AddMinutes(-3),
            FinishedAt = finished,
        };
        build.Artifacts.Add(new OeProjectBuildArtifact
        {
            OrganizationId = TestDb.DefaultOrgId,
            FileName = "CRONUS_Core_1.0.0.0.app",
            AppId = Guid.NewGuid().ToString(),
            AppName = "CRONUS Core",
            AppVersion = "1.0.0.0",
            Content = "core"u8.ToArray(),
            SizeBytes = 4,
            CreatedAt = finished,
        });
        if (testApps)
        {
            build.TestApps.Add(new OeProjectBuildTestApp
            {
                OrganizationId = TestDb.DefaultOrgId,
                FileName = "CRONUS_Core Tests_1.0.0.0.app",
                AppId = Guid.NewGuid().ToString(),
                AppName = "CRONUS Core Tests",
                AppVersion = "1.0.0.0",
                Content = "tests"u8.ToArray(),
                SizeBytes = 5,
                CreatedAt = finished,
            });
        }
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        return build.Id;
    }

    private async Task<int> SeedRunAsync(Seed seed, int buildId, string trigger, TimeSpan queuedAgo)
    {
        await using var ctx = _db.NewContext();
        var run = new OeTestRun
        {
            OrganizationId = TestDb.DefaultOrgId,
            TestPipelineId = seed.TestPipelineId,
            ProjectBuildId = buildId,
            Trigger = trigger,
            QueuedAt = Now - queuedAgo,
        };
        ctx.OeTestRuns.Add(run);
        await ctx.SaveChangesAsync();
        return run.Id;
    }

    /// <summary>An approved gateway; a test host with <paramref name="containers"/> when that is set.</summary>
    private async Task<int> SeedGatewayAsync(int? containers, TimeSpan? lastSeenAgo = null)
    {
        await using var ctx = _db.NewContext();
        var report = new GatewayPolicyReport
        {
            TestHost = containers is { } n ? new GatewayPolicyTestHost { Containers = n, Image = "mcr.microsoft.com/businesscentral:ltsc2022", Memory = "8G" } : null,
        };
        var gateway = new Gateway
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS-TEST" + Guid.NewGuid().ToString("N")[..6],
            MachineName = "CRONUS-TEST01",
            PublicKey = [1, 2, 3],
            KeyFingerprint = Guid.NewGuid().ToString("N"),
            State = GatewayState.Approved,
            RegisteredAt = Now.AddDays(-1),
            KeyRegisteredAt = Now.AddDays(-1),
            ApprovedAt = Now.AddDays(-1),
            LastSeenAt = Now - (lastSeenAgo ?? TimeSpan.FromSeconds(20)),
            EffectivePolicyJson = JsonSerializer.Serialize(report),
        };
        ctx.Gateways.Add(gateway);
        await ctx.SaveChangesAsync();
        return gateway.Id;
    }

    /// <summary>nuget.org as the AL tool lookup reads it: the version list, its registration leaf and catalog entry.</summary>
    private sealed class NuGetIndex : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            string body;
            if (url.EndsWith("/index.json", StringComparison.Ordinal)) body = $$"""{"versions":["17.0.1","{{ToolVersion}}"]}""";
            else if (url.Contains("registration5-gz-semver2", StringComparison.Ordinal)) body = """{"catalogEntry":"https://api.nuget.org/v3/catalog0/data/tools.json"}""";
            else if (url.Contains("/catalog0/", StringComparison.Ordinal)) body = $$"""{"packageHashAlgorithm":"SHA512","packageHash":"{{ToolHash}}"}""";
            else return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
