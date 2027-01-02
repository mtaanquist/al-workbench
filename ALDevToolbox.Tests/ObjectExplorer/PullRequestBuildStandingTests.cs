using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// What a pull-request build finds when a worker reaches it, or when its run was
/// stopped: whether it was closed as stuck meanwhile, and whether a newer build of the
/// same commit was asked for (a Re-run on GitHub, or "Build a pull request again").
/// Either way it steps aside and leaves the check run to whoever owns it now.
/// </summary>
public sealed class PullRequestBuildStandingTests : IDisposable
{
    private const string Head = "abc1234abc1234abc1234abc1234abc1234abc12";

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_build_nothing_else_touched_runs()
    {
        var projectId = await SeedProjectAsync();
        var releaseId = await SeedBuildAsync(projectId, Head, ProjectBuildStatus.Queued, checkRunId: 555);

        var standing = await StandingAsync(releaseId);

        standing.Should().Be(new PullRequestBuildStanding(Closed: false, Replaced: false, CheckRunId: 555, FailureMessage: null));
    }

    [Fact]
    public async Task A_newer_build_of_the_same_commit_replaces_it()
    {
        var projectId = await SeedProjectAsync();
        var releaseId = await SeedBuildAsync(projectId, Head, ProjectBuildStatus.Queued, checkRunId: 555);
        await SeedBuildAsync(projectId, Head, ProjectBuildStatus.Queued, checkRunId: 556);

        (await StandingAsync(releaseId))!.Replaced.Should().BeTrue();
    }

    [Fact]
    public async Task A_newer_build_of_another_commit_does_not_replace_it()
    {
        // A newer commit is the supersession the webhook queue already handles.
        var projectId = await SeedProjectAsync();
        var releaseId = await SeedBuildAsync(projectId, Head, ProjectBuildStatus.Queued, checkRunId: 555);
        await SeedBuildAsync(projectId, "def5678def5678def5678def5678def5678def56", ProjectBuildStatus.Queued, checkRunId: 556);

        (await StandingAsync(releaseId))!.Replaced.Should().BeFalse();
    }

    [Fact]
    public async Task A_build_closed_while_it_waited_is_closed()
    {
        var projectId = await SeedProjectAsync();
        var releaseId = await SeedBuildAsync(projectId, Head, ProjectBuildStatus.Failed, checkRunId: 555);

        (await StandingAsync(releaseId))!.Closed.Should().BeTrue();
    }

    [Fact]
    public async Task A_build_closed_while_it_ran_keeps_the_answer_it_was_closed_with()
    {
        // The stuck-build sweep closed it while the run was indexing; the run's own
        // finish arrives second and must not overwrite that.
        var projectId = await SeedProjectAsync();
        var releaseId = await SeedBuildAsync(projectId, Head, ProjectBuildStatus.Building, checkRunId: 555);
        await using (var ctx = _db.NewContext())
        {
            (await NewService(ctx).MarkBuildFailedAsync(releaseId, "The build took too long.")).Should().BeTrue();
        }

        await using (var ctx = _db.NewContext())
        {
            var service = NewService(ctx);
            (await service.MarkBuildReadyAsync(releaseId, "27.1")).Should().BeFalse();
            (await service.MarkBuildFailedAsync(releaseId, "Something else.")).Should().BeFalse();
        }

        var standing = await StandingAsync(releaseId);
        standing!.Closed.Should().BeTrue();
        standing.FailureMessage.Should().Be("The build took too long.");
    }

    [Fact]
    public async Task A_build_closed_before_its_run_claimed_it_is_not_set_building_again()
    {
        // Its pull request closed between the worker reading where it stood and
        // claiming it. A tracked save wrote Building over the close.
        var projectId = await SeedProjectAsync();
        var releaseId = await SeedBuildAsync(projectId, Head, ProjectBuildStatus.Queued, checkRunId: 555);
        await using (var ctx = _db.NewContext())
        {
            (await NewService(ctx).MarkBuildFailedAsync(releaseId, "Stopped because the pull request was closed.")).Should().BeTrue();
        }

        await using (var ctx = _db.NewContext())
        {
            var build = () => NewService(ctx).BuildAsync(projectId, releaseId, ct: TestContext.Current.CancellationToken);
            await build.Should().ThrowAsync<ProjectBuildClosedException>();
        }

        var standing = await StandingAsync(releaseId);
        standing!.Closed.Should().BeTrue("the close stands");
        standing.FailureMessage.Should().Be("Stopped because the pull request was closed.");
    }

    private ProjectBuildService NewService(AppDbContext ctx) => new(
        ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
        null!, null!, null!, null!, null!, null!, null!, TimeProvider.System, NullLogger<ProjectBuildService>.Instance);

    private async Task<PullRequestBuildStanding?> StandingAsync(int releaseId)
    {
        await using var ctx = _db.NewContext();
        return await NewService(ctx).GetPullRequestBuildStandingAsync(releaseId, TestContext.Current.CancellationToken);
    }

    private async Task<int> SeedProjectAsync()
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS A/S customer app",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        return project.Id;
    }

    /// <summary>A pull-request build of pull request 7 at <paramref name="headSha"/>; answers its release id.</summary>
    private async Task<int> SeedBuildAsync(int projectId, string headSha, string status, long checkRunId)
    {
        await using var ctx = _db.NewContext();
        var release = new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = "CRONUS A/S customer app",
            Kind = "project",
            Status = "ingesting",
            ImportedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeReleases.Add(release);
        await ctx.SaveChangesAsync();
        ctx.OeProjectBuilds.Add(new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            ReleaseId = release.Id,
            Status = status,
            Trigger = ProjectBuildTrigger.PullRequest,
            PullRequestNumber = 7,
            HeadSha = headSha,
            CheckRunId = checkRunId,
            StartedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        return release.Id;
    }
}
