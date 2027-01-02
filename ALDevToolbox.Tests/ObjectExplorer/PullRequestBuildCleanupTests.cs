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
    private readonly PullRequestBuildCleanupSkips _skips = new();
    public void Dispose() => _db.Dispose();

    private PullRequestBuildCleanup NewCleanup(AppDbContext ctx, TimeProvider? clock = null) =>
        new(ctx, _db.OrgContext,
            new ReleaseManagementService(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
                NullLogger<ReleaseManagementService>.Instance),
            _skips, clock ?? TimeProvider.System,
            NullLogger<PullRequestBuildCleanup>.Instance);

    private async Task<int> ClearAsync(TimeProvider? clock = null)
    {
        await using var ctx = _db.NewContext();
        return await NewCleanup(ctx, clock).ClearStoredDataAsync();
    }

    [Fact]
    public async Task Clears_the_app_files_and_indexed_objects_of_a_finished_pull_request_build_and_keeps_the_build()
    {
        int buildId, releaseId;
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            (buildId, releaseId) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
        }

        (await ClearAsync()).Should().Be(1);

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
    public async Task Clears_the_partial_index_a_failed_pull_request_build_left()
    {
        int releaseId;
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            // Failed part-way through its ingest: modules saved, no files counted, no .app kept.
            (_, releaseId) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest,
                status: ProjectBuildStatus.Failed, releaseStatus: "failed", sourceFileCount: 0, withArtifact: false);
        }

        (await ClearAsync()).Should().Be(1);

        await using var read = _db.NewContext();
        (await read.OeModules.AsNoTracking().AnyAsync(m => m.ReleaseId == releaseId)).Should().BeFalse();
        (await read.OeReleases.AsNoTracking().SingleAsync(r => r.Id == releaseId)).Status.Should().Be("failed");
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

        (await ClearAsync()).Should().Be(0);

        await using var read = _db.NewContext();
        (await read.OeProjectBuildArtifacts.AsNoTracking().Select(a => a.ProjectBuildId).ToListAsync())
            .Should().BeEquivalentTo([manual, running]);
        (await read.OeModules.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Leaves_a_finished_build_whose_release_is_being_ingested_again()
    {
        int buildId, releaseId;
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            (buildId, releaseId) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest,
                status: ProjectBuildStatus.Failed, releaseStatus: "ingesting");
        }

        (await ClearAsync()).Should().Be(0);

        await using var read = _db.NewContext();
        (await read.OeProjectBuildArtifacts.AsNoTracking().AnyAsync(a => a.ProjectBuildId == buildId)).Should().BeTrue();
        (await read.OeModules.AsNoTracking().AnyAsync(m => m.ReleaseId == releaseId)).Should().BeTrue();
        (await read.OeReleases.AsNoTracking().SingleAsync(r => r.Id == releaseId)).SourceFileCount.Should().Be(4);
    }

    [Fact]
    public async Task Leaves_another_organisations_pull_request_build_alone()
    {
        int theirs, theirRelease;
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed, TestDb.OtherOrgId);
            (theirs, theirRelease) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest, organizationId: TestDb.OtherOrgId);
        }

        (await ClearAsync()).Should().Be(0);

        await using var read = _db.NewContext();
        (await read.OeProjectBuildArtifacts.IgnoreQueryFilters().AsNoTracking().AnyAsync(a => a.ProjectBuildId == theirs)).Should().BeTrue();
        (await read.OeModules.IgnoreQueryFilters().AsNoTracking().AnyAsync(m => m.ReleaseId == theirRelease)).Should().BeTrue();
        (await read.OeReleases.IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.Id == theirRelease))
            .SourceFileCount.Should().Be(4);
    }

    [Fact]
    public async Task Keeps_a_source_blob_another_release_still_uses_and_reclaims_one_nothing_else_does()
    {
        const string Shared = "shared-hash";
        const string Own = "own-hash";
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            var (_, pullRequestRelease) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
            var (_, pipelineRelease) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.Manual);
            seed.OeFileContents.Add(new OeFileContent { ContentHash = Shared, Content = "codeunit 50100 Shared { }", ContentLength = 25, LineCount = 1 });
            seed.OeFileContents.Add(new OeFileContent { ContentHash = Own, Content = "codeunit 50101 Own { }", ContentLength = 22, LineCount = 1 });
            await seed.SaveChangesAsync();
            var pullRequestModule = await seed.OeModules.Where(m => m.ReleaseId == pullRequestRelease).Select(m => m.Id).SingleAsync();
            var pipelineModule = await seed.OeModules.Where(m => m.ReleaseId == pipelineRelease).Select(m => m.Id).SingleAsync();
            seed.OeModuleFiles.Add(File(pullRequestModule, "src/Shared.Codeunit.al", Shared));
            seed.OeModuleFiles.Add(File(pullRequestModule, "src/Own.Codeunit.al", Own));
            seed.OeModuleFiles.Add(File(pipelineModule, "src/Shared.Codeunit.al", Shared));
            await seed.SaveChangesAsync();
        }

        (await ClearAsync()).Should().Be(1);

        await using var read = _db.NewContext();
        (await read.OeFileContents.AsNoTracking().Select(c => c.ContentHash).ToListAsync())
            .Should().Equal([Shared], "the pipeline build's release still shows that file");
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

        (await ClearAsync()).Should().Be(PullRequestBuildCleanup.BatchSize);
        await using (var read = _db.NewContext())
        {
            (await read.OeProjectBuildArtifacts.AsNoTracking().Select(a => a.ProjectBuildId).ToListAsync())
                .Should().Equal(builds[^1]);
        }

        (await ClearAsync()).Should().Be(1);
        (await ClearAsync()).Should().Be(0, "a cleared build is not picked up again");
    }

    [Fact]
    public async Task Starts_no_further_build_once_its_time_is_used_up()
    {
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
            await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
        }

        // Every look at the clock finds the whole budget gone.
        (await ClearAsync(new LeapingClock(PullRequestBuildCleanup.Budget))).Should().Be(1);
        (await ClearAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Does_nothing_while_another_cleanup_runs_for_the_organisation()
    {
        int buildId;
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            (buildId, _) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
        }

        await using (var other = _db.NewContext())
        {
            await other.Database.OpenConnectionAsync();
            await other.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_lock({PullRequestBuildCleanup.CleanupLockClass}, {TestDb.DefaultOrgId})");

            (await ClearAsync()).Should().Be(0);

            await using var read = _db.NewContext();
            (await read.OeProjectBuildArtifacts.AsNoTracking().AnyAsync(a => a.ProjectBuildId == buildId)).Should().BeTrue();

            await other.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_unlock({PullRequestBuildCleanup.CleanupLockClass}, {TestDb.DefaultOrgId})");
        }

        (await ClearAsync()).Should().Be(1, "the other cleanup has finished");
        (await ClearAsync()).Should().Be(0);
        await using var after = _db.NewContext();
        await after.Database.OpenConnectionAsync();
        (await after.Database.SqlQuery<bool>(
                $"SELECT pg_try_advisory_lock({PullRequestBuildCleanup.CleanupLockClass}, {TestDb.DefaultOrgId}) AS \"Value\"").SingleAsync())
            .Should().BeTrue("a cleanup gives the lock back when it is done");
        await after.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_unlock({PullRequestBuildCleanup.CleanupLockClass}, {TestDb.DefaultOrgId})");
    }

    [Fact]
    public async Task A_build_that_cannot_be_cleared_is_logged_not_thrown_and_does_not_hold_up_the_next()
    {
        int stuck, stuckRelease, next;
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            (stuck, stuckRelease) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
            (next, _) = await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
            // Stands in for a delete that times out: this release's modules refuse to go.
            // DDL takes no parameters; the id is an int the test just seeded.
            var refuse = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"CREATE FUNCTION refuse_module_delete() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$ LANGUAGE plpgsql; CREATE TRIGGER refuse_module_delete BEFORE DELETE ON oe_modules FOR EACH ROW WHEN (OLD.release_id = {stuckRelease}) EXECUTE FUNCTION refuse_module_delete();");
            await seed.Database.ExecuteSqlRawAsync(refuse);
        }

        (await ClearAsync()).Should().Be(1, "the build behind the stuck one is still cleared");

        await using (var read = _db.NewContext())
        {
            (await read.OeModules.AsNoTracking().Select(m => m.ReleaseId).ToListAsync()).Should().Equal(stuckRelease);
            (await read.OeProjectBuildArtifacts.AsNoTracking().AnyAsync(a => a.ProjectBuildId == next)).Should().BeFalse();
            (await read.OeReleases.AsNoTracking().SingleAsync(r => r.Id == stuckRelease)).SourceFileCount
                .Should().Be(0, "its counts went first, so it is not on show while its objects wait");
        }

        await using (var drop = _db.NewContext())
        {
            await drop.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse_module_delete ON oe_modules");
        }
        (await ClearAsync()).Should().Be(0, "a build that failed is left alone for the rest of this run of the app");
        _skips.For(TestDb.DefaultOrgId).Should().Equal(stuck);
    }

    [Fact]
    public async Task A_failure_before_any_build_is_swallowed()
    {
        await using var ctx = _db.NewContext();
        var noOrganisation = new TestOrganizationContext { CurrentOrganizationId = null };
        var cleanup = new PullRequestBuildCleanup(ctx, noOrganisation,
            new ReleaseManagementService(ctx, noOrganisation, new ProjectAccess(ctx, noOrganisation),
                NullLogger<ReleaseManagementService>.Instance),
            _skips, TimeProvider.System, NullLogger<PullRequestBuildCleanup>.Instance);

        (await cleanup.ClearStoredDataAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_cancellation_the_caller_asked_for_is_thrown()
    {
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed);
            await SeedBuildAsync(seed, projectId, ProjectBuildTrigger.PullRequest);
        }
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await using var ctx = _db.NewContext();
        var act = () => NewCleanup(ctx).ClearStoredDataAsync(cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>A clock on which <paramref name="step"/> passes between any two readings.</summary>
    private sealed class LeapingClock(TimeSpan step) : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks += step.Ticks;
    }

    private static OeModuleFile File(long moduleId, string path, string hash) => new()
    {
        OrganizationId = TestDb.DefaultOrgId,
        ModuleId = moduleId,
        Path = path,
        ContentHash = hash,
        LineCount = 1,
    };

    private static async Task<int> SeedProjectAsync(AppDbContext ctx, int organizationId = TestDb.DefaultOrgId)
    {
        var project = new OeProject
        {
            OrganizationId = organizationId,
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
        string status = ProjectBuildStatus.Ready, string releaseStatus = "ready",
        int organizationId = TestDb.DefaultOrgId, int sourceFileCount = 4, bool withArtifact = true)
    {
        var now = DateTime.UtcNow;
        var release = new OeRelease
        {
            OrganizationId = organizationId,
            Label = "CRONUS on BC 28.2",
            Kind = "project",
            Status = releaseStatus,
            SourceFileCount = sourceFileCount,
            SourceContentLength = sourceFileCount * 256,
            ImportedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.OeReleases.Add(release);
        await ctx.SaveChangesAsync();

        var build = new OeProjectBuild
        {
            OrganizationId = organizationId,
            ProjectId = projectId,
            ReleaseId = release.Id,
            Trigger = trigger,
            Status = status,
            StartedAt = now,
        };
        ctx.OeProjectBuilds.Add(build);
        ctx.OeModules.Add(new OeModule
        {
            OrganizationId = organizationId,
            ReleaseId = release.Id,
            AppId = Guid.NewGuid(),
            Name = "CRONUS Core",
            Publisher = "CRONUS",
            Version = "1.0.0.0",
            CreatedAt = now,
        });
        ctx.OeProjectBuildResults.Add(new OeProjectBuildResult
        {
            OrganizationId = organizationId,
            ReleaseId = release.Id,
            AppName = "CRONUS Core",
            AppId = Guid.NewGuid().ToString(),
            Status = ProjectBuildResultStatus.Ingested,
        });
        await ctx.SaveChangesAsync();

        if (withArtifact)
        {
            ctx.OeProjectBuildArtifacts.Add(new OeProjectBuildArtifact
            {
                OrganizationId = organizationId,
                ProjectBuildId = build.Id,
                FileName = "CRONUS_CRONUS Core_1.0.0.0.app",
                AppName = "CRONUS Core",
                AppVersion = "1.0.0.0",
                SizeBytes = 3,
                Content = [1, 2, 3],
                CreatedAt = now,
            });
            await ctx.SaveChangesAsync();
        }
        return (build.Id, release.Id);
    }
}
