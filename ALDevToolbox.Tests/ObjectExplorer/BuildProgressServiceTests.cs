using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// <see cref="BuildProgressService.GetAsync"/> (#1939): where a queued or running build
/// stands, for the Builds list and the Repositories page.
/// </summary>
public sealed class BuildProgressServiceTests : IDisposable
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly TestDb _db = new();
    private readonly ProjectBuildQueue _queue = new();

    public BuildProgressServiceTests()
    {
        // Act as SiteAdmin so a Public solution needs no seeded user; the gating test turns it off.
        _db.OrgContext.IsSiteAdmin = true;
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_running_build_is_measured_against_the_median_of_the_pipelines_recent_builds()
    {
        var s = await SeedAsync();
        await AddFinishedAsync(s, minutes: 4, finishedHoursAgo: 3);
        await AddFinishedAsync(s, minutes: 6, finishedHoursAgo: 2);
        await AddFinishedAsync(s, minutes: 30, finishedHoursAgo: 1);
        var building = await AddRunningAsync(s, ProjectBuildStatus.Building, runningSince: Now.AddMinutes(-3));

        var progress = (await GetAsync(building)).Should().ContainSingle().Subject.Value;

        progress.Status.Should().Be(ProjectBuildStatus.Building);
        progress.RunningSince.Should().BeCloseTo(Now.AddMinutes(-3), TimeSpan.FromSeconds(1));
        progress.UsualDuration.Should().Be(TimeSpan.FromMinutes(6), "one slow build does not move a median");
        progress.WaitingAhead.Should().BeNull("a running build has no place in the line");
        progress.Fraction(Now).Should().BeApproximately(0.5, 0.01);
    }

    [Fact]
    public void A_running_build_past_its_usual_time_never_reads_as_done()
    {
        var progress = new BuildProgress(1, ProjectBuildStatus.Building, Now.AddHours(-1), Now.AddMinutes(-20), null, TimeSpan.FromMinutes(5));

        progress.Fraction(Now).Should().Be(0.95);
        (progress with { UsualDuration = null }).Fraction(Now).Should().BeNull("with nothing to go by the bar sweeps");
    }

    [Fact]
    public async Task A_queued_build_says_how_many_builds_will_start_before_it()
    {
        var s = await SeedAsync();
        var other = await SeedAsync();
        var ahead = await AddRunningAsync(other, ProjectBuildStatus.Queued);
        var queued = await AddRunningAsync(s, ProjectBuildStatus.Queued);
        _queue.Enqueue(Job(await ReleaseOfAsync(ahead), other.PipelineId));
        _queue.Enqueue(Job(await ReleaseOfAsync(queued), s.PipelineId));

        var progress = await GetAsync(queued, ahead);

        progress[queued].WaitingAhead.Should().Be(1);
        progress[queued].RunningSince.Should().BeNull();
        progress[queued].UsualDuration.Should().BeNull("the pipeline has no successful build to go by");
        progress[ahead].WaitingAhead.Should().Be(0);
    }

    [Fact]
    public async Task A_finished_build_and_one_whose_job_was_lost_have_no_progress()
    {
        var s = await SeedAsync();
        var finished = await AddFinishedAsync(s, minutes: 5, finishedHoursAgo: 1);
        // Nothing resets a build row whose job was lost; the startup sweep fails its release.
        var lost = await AddRunningAsync(s, ProjectBuildStatus.Building, runningSince: Now.AddHours(-5), releaseStatus: "failed");

        (await GetAsync(finished, lost)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_build_on_a_private_solution_the_viewer_is_not_on_is_left_out()
    {
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = await AddUserAsync();
        var s = await SeedAsync(ProjectVisibility.Private);
        var building = await AddRunningAsync(s, ProjectBuildStatus.Building, runningSince: Now);

        (await GetAsync(building)).Should().BeEmpty();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private sealed record Seeded(int ProjectId, int PipelineId);

    private async Task<Dictionary<int, BuildProgress>> GetAsync(params int[] buildIds)
    {
        await using var ctx = _db.NewContext();
        var service = new BuildProgressService(ctx, new ProjectAccess(ctx, _db.OrgContext), _queue);
        return await service.GetAsync(buildIds);
    }

    private static ReleaseImportJob Job(int releaseId, int pipelineId) =>
        new(releaseId, new AmbientOrganizationScope.OrganizationIdentity(TestDb.DefaultOrgId, null, false, false),
            new ReleaseImportSource.ProjectBuild(1),
            BuildOrder: ProjectBuildOrder.For(pipelineId, ProjectBuildTarget.Current, ProjectBuildTrigger.Push));

    private async Task<Seeded> SeedAsync(ProjectVisibility visibility = ProjectVisibility.Public)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS " + Guid.NewGuid().ToString("N")[..8],
            Visibility = visibility,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = project.Id,
            Name = "Production",
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return new Seeded(project.Id, pipeline.Id);
    }

    private async Task<int> AddFinishedAsync(Seeded s, int minutes, int finishedHoursAgo)
    {
        await using var ctx = _db.NewContext();
        var finished = Now.AddHours(-finishedHoursAgo);
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = s.ProjectId,
            PipelineId = s.PipelineId,
            Status = ProjectBuildStatus.Ready,
            Trigger = ProjectBuildTrigger.Manual,
            StartedAt = finished.AddMinutes(-minutes - 1),
            BuildingStartedAt = finished.AddMinutes(-minutes),
            FinishedAt = finished,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        return build.Id;
    }

    private async Task<int> AddRunningAsync(Seeded s, string status, DateTime? runningSince = null, string releaseStatus = "ingesting")
    {
        await using var ctx = _db.NewContext();
        var release = new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = "CRONUS " + Guid.NewGuid().ToString("N"),
            Kind = "project",
            Status = releaseStatus,
            ImportedAt = Now,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        ctx.OeReleases.Add(release);
        await ctx.SaveChangesAsync();
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = s.ProjectId,
            PipelineId = s.PipelineId,
            ReleaseId = release.Id,
            Status = status,
            Trigger = ProjectBuildTrigger.Push,
            StartedAt = (runningSince ?? Now).AddMinutes(-1),
            BuildingStartedAt = status == ProjectBuildStatus.Building ? runningSince : null,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        return build.Id;
    }

    private async Task<int> ReleaseOfAsync(int buildId)
    {
        await using var ctx = _db.NewContext();
        return ctx.OeProjectBuilds.Where(b => b.Id == buildId).Select(b => b.ReleaseId!.Value).Single();
    }

    private async Task<int> AddUserAsync()
    {
        await using var ctx = _db.NewContext();
        var user = new User
        {
            OrganizationId = TestDb.DefaultOrgId,
            Email = "consultant@cronus.example",
            DisplayName = "consultant@cronus.example",
            PasswordHash = "x",
            Role = UserRole.User,
            Status = UserStatus.Active,
            CreatedAt = Now,
        };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        return user.Id;
    }
}
