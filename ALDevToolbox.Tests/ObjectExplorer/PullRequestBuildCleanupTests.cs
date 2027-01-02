using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// <see cref="PullRequestBuildCleanup"/>: pull-request builds from before they became
/// compile-only (#1972) lose their .app files and indexed objects, a few at a time,
/// and nothing else does.
/// </summary>
public sealed class PullRequestBuildCleanupTests : IDisposable
{
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();

    private PullRequestBuildCleanup NewCleanup(AppDbContext ctx) =>
        new(ctx,
            new ReleaseManagementService(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
                NullLogger<ReleaseManagementService>.Instance),
            NullLogger<PullRequestBuildCleanup>.Instance);

    [Fact]
    public async Task Clears_the_app_files_and_indexed_objects_of_a_finished_pull_request_build_and_keeps_the_build()
    {
        int projectId, buildId, releaseId;
        await using (var seed = _db.NewContext())
        {
            projectId = await SeedProjectAsync(seed);
            (buildId, releaseId) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
        }

        int cleared;
        await using (var ctx = _db.NewContext())
        {
            cleared = await NewCleanup(ctx).ClearStoredDataAsync();
        }

        cleared.Should().Be(1);
        await using var read = _db.NewContext();
        (await read.OeProjectBuildArtifacts.AsNoTracking().AnyAsync(a => a.ProjectBuildId == buildId)).Should().BeFalse();
        (await read.OeModules.AsNoTracking().AnyAsync(m => m.ReleaseId == releaseId)).Should().BeFalse();
        var release = await read.OeReleases.AsNoTracking().SingleAsync(r => r.Id == releaseId);
        release.Status.Should().Be("ready");
        release.SourceFileCount.Should().Be(0, "holding no files is what takes it out of the Object Explorer's pickers");
        release.SourceContentLength.Should().Be(0);
        (await read.OeProjectBuilds.AsNoTracking().SingleAsync(b => b.Id == buildId)).Status.Should().Be(ProjectBuildStatus.Ready);
        (await read.OeProjectBuildResults.AsNoTracking().CountAsync(r => r.ReleaseId == releaseId))
            .Should().Be(1, "the results are what the check run was written from");
    }

    [Fact]
    public async Task Leaves_pipeline_builds_and_pull_request_builds_still_running_alone()
    {
        int manual, running;
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            (manual, _) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.Manual);
            (running, _) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest,
                status: ProjectBuildStatus.Building, releaseStatus: "ingesting");
        }

        int cleared;
        await using (var ctx = _db.NewContext())
        {
            cleared = await NewCleanup(ctx).ClearStoredDataAsync();
        }

        cleared.Should().Be(0);
        await using var read = _db.NewContext();
        (await read.OeProjectBuildArtifacts.AsNoTracking().Select(a => a.ProjectBuildId).ToListAsync())
            .Should().BeEquivalentTo([manual, running]);
        (await read.OeModules.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Clears_a_few_builds_per_call_oldest_first_until_none_are_left()
    {
        var builds = new List<int>();
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            for (var i = 0; i < PullRequestBuildCleanup.BatchSize + 1; i++)
            {
                builds.Add((await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest)).BuildId);
            }
        }

        await using (var ctx = _db.NewContext())
        {
            (await NewCleanup(ctx).ClearStoredDataAsync()).Should().Be(PullRequestBuildCleanup.BatchSize);
        }
        await using (var read = _db.NewContext())
        {
            (await read.OeProjectBuildArtifacts.AsNoTracking().Select(a => a.ProjectBuildId).ToListAsync())
                .Should().Equal(builds[^1]);
        }

        await using (var ctx = _db.NewContext())
        {
            (await NewCleanup(ctx).ClearStoredDataAsync()).Should().Be(1);
        }
        await using (var ctx = _db.NewContext())
        {
            (await NewCleanup(ctx).ClearStoredDataAsync()).Should().Be(0, "a cleared build is not picked up again");
        }
    }

    private static async Task<int> SeedProjectAsync(AppDbContext ctx)
    {
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        return project.Id;
    }

    /// <summary>A build as one from before #1972 left it: a release with a module in it, a result and one .app file.</summary>
    private static async Task<(int BuildId, int ReleaseId)> SeedBuildAsync(
        AppDbContext ctx, int projectId, string trigger,
        string status = ProjectBuildStatus.Ready, string releaseStatus = "ready")
    {
        var now = DateTime.UtcNow;
        var release = new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = "CRONUS on BC 28.2",
            Kind = "project",
            Status = releaseStatus,
            SourceFileCount = 4,
            SourceContentLength = 1024,
            ImportedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.OeReleases.Add(release);
        await ctx.SaveChangesAsync();

        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            ReleaseId = release.Id,
            Trigger = trigger,
            Status = status,
            StartedAt = now,
        };
        ctx.OeProjectBuilds.Add(build);
        ctx.OeModules.Add(new OeModule
        {
            OrganizationId = TestDb.DefaultOrgId,
            ReleaseId = release.Id,
            AppId = Guid.NewGuid(),
            Name = "CRONUS Core",
            Publisher = "CRONUS",
            Version = "1.0.0.0",
            CreatedAt = now,
        });
        ctx.OeProjectBuildResults.Add(new OeProjectBuildResult
        {
            OrganizationId = TestDb.DefaultOrgId,
            ReleaseId = release.Id,
            AppName = "CRONUS Core",
            AppId = Guid.NewGuid().ToString(),
            Status = ProjectBuildResultStatus.Ingested,
        });
        await ctx.SaveChangesAsync();

        ctx.OeProjectBuildArtifacts.Add(new OeProjectBuildArtifact
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectBuildId = build.Id,
            FileName = "CRONUS_CRONUS Core_1.0.0.0.app",
            AppName = "CRONUS Core",
            AppVersion = "1.0.0.0",
            SizeBytes = 3,
            Content = [1, 2, 3],
            CreatedAt = now,
        });
        await ctx.SaveChangesAsync();
        return (build.Id, release.Id);
    }
}
