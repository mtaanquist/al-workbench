using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Explore;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.Mcp.Tools;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// Pins the one sanctioned leak of project builds into the user-facing Object
/// Explorer: <see cref="ObjectExplorerService.ListLatestPipelineBuildReleasesAsync"/>
/// returns exactly one row per pipeline — its newest <c>ready</c> build's
/// release — for the Solutions tab. Everything else about project builds
/// stays Artifacts-only (see the companion exclusion tests in
/// <see cref="ObjectExplorerServiceTests"/>). Also pins that the plain release
/// list carries the new <c>cal</c> kind.
/// </summary>
public sealed class LatestPipelineBuildReleasesTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private ObjectExplorerService NewQuery(AppDbContext ctx) =>
        new(ctx, new ReferenceQueryService(ctx, new ProjectAccess(ctx, _db.OrgContext), _db.OrgContext, NullLogger<ReferenceQueryService>.Instance),
            new ProjectAccess(ctx, _db.OrgContext),
            NullLogger<ObjectExplorerService>.Instance);

    [Fact]
    public async Task Returns_the_newest_ready_build_per_pipeline_with_project_and_pipeline_names()
    {
        int newestReadyRelease, otherPipelineRelease;
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed, "CRONUS");
            var pipelineA = await SeedPipelineAsync(seed, projectId, "Production");
            var pipelineB = await SeedPipelineAsync(seed, projectId, "Test");

            // Pipeline A: an older ready build, the newest ready build, and an
            // even newer build that failed — the newest *ready* one must win.
            var oldRelease = await SeedProjectReleaseAsync(seed, "CRONUS on BC 25.0");
            await SeedBuildAsync(seed, projectId, pipelineA, oldRelease,
                ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-2));
            newestReadyRelease = await SeedProjectReleaseAsync(seed, "CRONUS on BC 26.0");
            await SeedBuildAsync(seed, projectId, pipelineA, newestReadyRelease,
                ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-1));
            var failedRelease = await SeedProjectReleaseAsync(seed, "CRONUS on BC 26.1", status: "failed");
            await SeedBuildAsync(seed, projectId, pipelineA, failedRelease,
                ProjectBuildStatus.Failed, DateTime.UtcNow);

            otherPipelineRelease = await SeedProjectReleaseAsync(seed, "CRONUS Test on BC 26.0");
            await SeedBuildAsync(seed, projectId, pipelineB, otherPipelineRelease,
                ProjectBuildStatus.Ready, DateTime.UtcNow);
        }

        await using var read = _db.NewContext();
        var rows = await NewQuery(read).ListLatestPipelineBuildReleasesAsync();

        rows.Should().HaveCount(2, "one entry per pipeline, never per build");
        rows.Select(r => r.Id).Should().BeEquivalentTo(new[] { newestReadyRelease, otherPipelineRelease });
        var production = rows.Single(r => r.Id == newestReadyRelease);
        production.PipelineName.Should().Be("Production");
        production.ProjectName.Should().Be("CRONUS");
        production.Kind.Should().Be("project");
    }

    [Fact]
    public async Task Skips_builds_without_a_pipeline_and_releases_that_are_deleted_or_not_ready()
    {
        await using (var seed = _db.NewContext())
        {
            var projectId = await SeedProjectAsync(seed, "CRONUS");
            var pipeline = await SeedPipelineAsync(seed, projectId, "Production");

            // Legacy build with no pipeline link — invisible here.
            var orphanRelease = await SeedProjectReleaseAsync(seed, "CRONUS legacy");
            await SeedBuildAsync(seed, projectId, pipelineId: null, orphanRelease,
                ProjectBuildStatus.Ready, DateTime.UtcNow);

            // The pipeline's only ready build points at a soft-deleted release.
            var deletedRelease = await SeedProjectReleaseAsync(seed, "CRONUS deleted", deleted: true);
            await SeedBuildAsync(seed, projectId, pipeline, deletedRelease,
                ProjectBuildStatus.Ready, DateTime.UtcNow.AddHours(-1));

            // And a newer build that's still ingesting.
            var ingestingRelease = await SeedProjectReleaseAsync(seed, "CRONUS building", status: "ingesting");
            await SeedBuildAsync(seed, projectId, pipeline, ingestingRelease,
                ProjectBuildStatus.Building, DateTime.UtcNow);
        }

        await using var read = _db.NewContext();
        var rows = await NewQuery(read).ListLatestPipelineBuildReleasesAsync();
        rows.Should().BeEmpty();
    }

    [Fact]
    public async Task ListReleasesAsync_includes_cal_releases_and_still_excludes_project_ones()
    {
        await using (var seed = _db.NewContext())
        {
            seed.OeReleases.Add(new OeRelease
            {
                OrganizationId = TestDb.DefaultOrgId,
                Label = "CRONUS objects 2016",
                Kind = "cal",
                Status = "ready",
                ImportedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
            await SeedProjectReleaseAsync(seed, "CRONUS on BC 26.0");
        }

        await using var read = _db.NewContext();
        var rows = await NewQuery(read).ListReleasesAsync();
        rows.Should().ContainSingle(r => r.Kind == "cal")
            .Which.Label.Should().Be("CRONUS objects 2016");
        rows.Should().NotContain(r => r.Kind == "project");
    }

    [Fact]
    public async Task Lists_only_pipelines_that_build_the_default_branch()
    {
        int defaultRelease, namedDefaultRelease;
        await using (var seed = _db.NewContext())
        {
            var cronus = await SeedProjectAsync(seed, "CRONUS");
            var followsDefault = await SeedPipelineAsync(seed, cronus, "Default branch");
            var test = await SeedPipelineAsync(seed, cronus, "test", branch: "test");
            defaultRelease = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.0");
            await SeedBuildAsync(seed, cronus, followsDefault, defaultRelease, ProjectBuildStatus.Ready, DateTime.UtcNow,
                defaultBranch: "main");
            var testRelease = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.0");
            await SeedBuildAsync(seed, cronus, test, testRelease, ProjectBuildStatus.Ready, DateTime.UtcNow, branch: "test");

            // A pipeline that names the branch GitHub reports as the default counts too.
            var fabrikam = await SeedProjectAsync(seed, "Fabrikam");
            var repository = await SeedRepositoryAsync(seed, fabrikam, "fabrikam");
            await SeedDefaultBranchAsync(seed, repository, "main");
            var main = await SeedPipelineAsync(seed, fabrikam, "main", branch: "main");
            namedDefaultRelease = await SeedProjectReleaseAsync(seed, "Fabrikam on BC 28.0");
            await SeedBuildAsync(seed, fabrikam, main, namedDefaultRelease, ProjectBuildStatus.Ready, DateTime.UtcNow, branch: "main");
            var fabrikamTest = await SeedPipelineAsync(seed, fabrikam, "test", branch: "test");
            var fabrikamTestRelease = await SeedProjectReleaseAsync(seed, "Fabrikam on BC 28.0");
            await SeedBuildAsync(seed, fabrikam, fabrikamTest, fabrikamTestRelease, ProjectBuildStatus.Ready, DateTime.UtcNow, branch: "test");
        }

        await using var read = _db.NewContext();
        var rows = await NewQuery(read).ListLatestPipelineBuildReleasesAsync();

        rows.Select(r => r.Id).Should().BeEquivalentTo(new[] { defaultRelease, namedDefaultRelease });
    }

    [Fact]
    public async Task Keeps_a_named_branch_while_no_default_branch_is_known()
    {
        // An Azure DevOps repository, or one GitHub has sent no pushes for yet:
        // nothing says which branch is the default, so nothing is hidden.
        int release;
        await using (var seed = _db.NewContext())
        {
            var cronus = await SeedProjectAsync(seed, "CRONUS");
            var main = await SeedPipelineAsync(seed, cronus, "main", branch: "main");
            release = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.0");
            await SeedBuildAsync(seed, cronus, main, release, ProjectBuildStatus.Ready, DateTime.UtcNow, branch: "main");
        }

        await using var read = _db.NewContext();
        (await NewQuery(read).ListLatestPipelineBuildReleasesAsync()).Should().ContainSingle()
            .Which.Id.Should().Be(release);
    }

    [Fact]
    public async Task Goes_by_the_branch_a_build_took_not_the_pipelines_branch_now()
    {
        // The pipeline built test, then was moved to the default branch and has
        // not built since: its default-branch build from before is the one listed.
        int defaultRelease;
        await using (var seed = _db.NewContext())
        {
            var cronus = await SeedProjectAsync(seed, "CRONUS");
            var pipeline = await SeedPipelineAsync(seed, cronus, "Default branch");
            defaultRelease = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.0");
            await SeedBuildAsync(seed, cronus, pipeline, defaultRelease, ProjectBuildStatus.Ready,
                DateTime.UtcNow.AddDays(-2), defaultBranch: "main");
            var testRelease = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.1");
            await SeedBuildAsync(seed, cronus, pipeline, testRelease, ProjectBuildStatus.Ready,
                DateTime.UtcNow.AddDays(-1), branch: "test");
        }

        await using var read = _db.NewContext();
        (await NewQuery(read).ListLatestPipelineBuildReleasesAsync()).Should().ContainSingle()
            .Which.Id.Should().Be(defaultRelease);
    }

    [Fact]
    public async Task Carries_the_builds_version_repository_commit_and_author()
    {
        int projectId;
        const string sha = "0123456789abcdef0123456789abcdef01234567";
        await using (var seed = _db.NewContext())
        {
            projectId = await SeedProjectAsync(seed, "CRONUS");
            var first = await SeedRepositoryAsync(seed, projectId, "cronus-app");
            await SeedRepositoryAsync(seed, projectId, "cronus-tests");
            var pipeline = await SeedPipelineAsync(seed, projectId, "Default branch");

            // The commit was first listed by an earlier build's changelog.
            var earlier = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.0");
            var earlierBuild = await SeedBuildAsync(seed, projectId, pipeline, earlier, ProjectBuildStatus.Ready,
                DateTime.UtcNow.AddHours(-2), bcVersion: "28.0");
            seed.OeProjectBuildCommits.Add(new OeProjectBuildCommit
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = earlierBuild, ProjectRepositoryId = first,
                ShortHash = sha[..9], Message = "Add the thing", Author = "Jane Doe",
            });

            var latest = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.1");
            var latestBuild = await SeedBuildAsync(seed, projectId, pipeline, latest, ProjectBuildStatus.Ready,
                DateTime.UtcNow, bcVersion: "28.1");
            seed.OeProjectBuildRepoCommits.Add(new OeProjectBuildRepoCommit
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = latestBuild, ProjectRepositoryId = first,
                RepoUrl = "https://github.com/cronus/cronus-app.git", RepoDisplayName = "cronus-app", CommitHash = sha,
            });
            await seed.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var row = (await NewQuery(read).ListLatestPipelineBuildReleasesAsync()).Should().ContainSingle().Subject;

        row.BcVersion.Should().Be("28.1", "the release carries none; the build's app.json version stands in");
        row.Build.Should().NotBeNull();
        row.Build!.ProjectId.Should().Be(projectId);
        row.Build.IsSharedExtension.Should().BeFalse();
        row.Build.RepositoryName.Should().Be("cronus-app");
        row.Build.RepositoryWebUrl.Should().Be("https://github.com/cronus/cronus-app");
        row.Build.RepositoryCount.Should().Be(2);
        row.Build.CommitSha.Should().Be(sha);
        row.Build.CommitAuthor.Should().Be("Jane Doe");
    }

    [Fact]
    public async Task List_releases_names_shared_extension_builds_as_their_own_kind()
    {
        await using (var seed = _db.NewContext())
        {
            var customer = await SeedProjectAsync(seed, "CRONUS");
            var customerPipeline = await SeedPipelineAsync(seed, customer, "Default branch");
            var customerRelease = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.0");
            await SeedBuildAsync(seed, customer, customerPipeline, customerRelease, ProjectBuildStatus.Ready, DateTime.UtcNow);

            var shared = await SeedProjectAsync(seed, "Markdown Editor", ProjectKind.SharedExtension);
            var sharedPipeline = await SeedPipelineAsync(seed, shared, "Default branch");
            var sharedRelease = await SeedProjectReleaseAsync(seed, "Markdown Editor on BC 28.0");
            await SeedBuildAsync(seed, shared, sharedPipeline, sharedRelease, ProjectBuildStatus.Ready, DateTime.UtcNow);
        }

        await using var read = _db.NewContext();
        var tools = NewTools(read);

        (await tools.ListReleasesAsync(kind: "shared_extension")).Rows.Should().ContainSingle()
            .Which.SolutionName.Should().Be("Markdown Editor");
        (await tools.ListReleasesAsync(kind: "solution")).Rows.Should().ContainSingle()
            .Which.SolutionName.Should().Be("CRONUS");
    }

    // ── The MCP list_releases twin ───────────────────────────────────────

    private ObjectExplorerTools NewTools(AppDbContext ctx)
    {
        var access = new ProjectAccess(ctx, _db.OrgContext);
        var references = new ReferenceQueryService(ctx, access, _db.OrgContext, NullLogger<ReferenceQueryService>.Instance);
        return new ObjectExplorerTools(
            NewQuery(ctx),
            new ObjectSearchService(ctx, access),
            references,
            new TranslationQueryService(ctx),
            new ReleaseComparisonService(ctx, access, NullLogger<ReleaseComparisonService>.Instance));
    }

    [Fact]
    public async Task List_releases_finds_a_solutions_newest_build_by_the_customers_name()
    {
        // An agent asked about a customer's problem has only the customer's name.
        // The Releases page lists each pipeline's newest build; the tool has to as
        // well, or the agent goes looking for the code somewhere else.
        int newestRelease;
        await using (var seed = _db.NewContext())
        {
            await SeedFirstPartyAsync(seed, "BC 28.1");
            var projectId = await SeedProjectAsync(seed, "CRONUS Denmark");
            var pipeline = await SeedPipelineAsync(seed, projectId, "main");
            var older = await SeedProjectReleaseAsync(seed, "CRONUS Denmark on BC 28.0");
            await SeedBuildAsync(seed, projectId, pipeline, older, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-1));
            newestRelease = await SeedProjectReleaseAsync(seed, "CRONUS Denmark on BC 28.0");
            await SeedBuildAsync(seed, projectId, pipeline, newestRelease, ProjectBuildStatus.Ready, DateTime.UtcNow);
        }

        await using var read = _db.NewContext();
        var result = await NewTools(read).ListReleasesAsync(search: "cronus denmark");

        result.Truncated.Should().BeFalse();
        var row = result.Rows.Should().ContainSingle().Subject;
        row.Id.Should().Be(newestRelease);
        row.Kind.Should().Be("solution");
        row.SolutionName.Should().Be("CRONUS Denmark");
        row.PipelineName.Should().Be("main");

        // A name that matches nothing says where to look next, not just nothing.
        var none = await NewTools(read).ListReleasesAsync(search: "CRN");
        none.Rows.Should().BeEmpty();
        none.Note.Should().Contain("list_solutions");
    }

    [Fact]
    public async Task List_releases_filters_by_kind_and_refuses_an_unknown_one()
    {
        await using (var seed = _db.NewContext())
        {
            await SeedFirstPartyAsync(seed, "BC 28.1");
            var projectId = await SeedProjectAsync(seed, "CRONUS");
            var pipeline = await SeedPipelineAsync(seed, projectId, "main");
            var release = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.1");
            await SeedBuildAsync(seed, projectId, pipeline, release, ProjectBuildStatus.Ready, DateTime.UtcNow);
        }

        await using var read = _db.NewContext();
        var tools = NewTools(read);

        (await tools.ListReleasesAsync(kind: "solution")).Rows.Should().ContainSingle()
            .Which.Label.Should().Be("CRONUS on BC 28.1");
        (await tools.ListReleasesAsync(kind: "First_Party")).Rows.Should().ContainSingle()
            .Which.Label.Should().Be("BC 28.1");
        (await tools.Invoking(t => t.ListReleasesAsync(kind: "project"))
            .Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("first_party, third_party, cal, solution");
    }

    [Fact]
    public async Task List_releases_stops_at_the_limit_and_says_what_it_left_out()
    {
        await using (var seed = _db.NewContext())
        {
            for (var minor = 0; minor < 5; minor++)
            {
                await SeedFirstPartyAsync(seed, $"BC 28.{minor}", bcVersion: $"28.{minor}");
            }
            var projectId = await SeedProjectAsync(seed, "CRONUS");
            var pipeline = await SeedPipelineAsync(seed, projectId, "main");
            var release = await SeedProjectReleaseAsync(seed, "CRONUS on BC 28.4");
            await SeedBuildAsync(seed, projectId, pipeline, release, ProjectBuildStatus.Ready, DateTime.UtcNow);
        }

        await using var read = _db.NewContext();
        var result = await NewTools(read).ListReleasesAsync(limit: 3);

        result.Rows.Should().HaveCount(3);
        result.Truncated.Should().BeTrue();
        result.Note.Should().Contain("Showing 3 of 6").And.Contain("1 solution").And.Contain("search");

        (await NewTools(read).ListReleasesAsync()).Truncated.Should().BeFalse("six releases fit the default");
    }

    private static async Task SeedFirstPartyAsync(AppDbContext ctx, string label, string? bcVersion = null)
    {
        ctx.OeReleases.Add(new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = label,
            Kind = "first_party",
            Status = "ready",
            BcVersion = bcVersion,
            ImportedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    // ── Seed helpers ─────────────────────────────────────────────────────

    private static async Task<int> SeedProjectAsync(AppDbContext ctx, string name, ProjectKind kind = ProjectKind.Customer)
    {
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = name,
            Kind = kind,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        return project.Id;
    }

    private static async Task<int> SeedPipelineAsync(AppDbContext ctx, int projectId, string name, string? branch = null)
    {
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Name = name,
            Branch = branch,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return pipeline.Id;
    }

    private static async Task<int> SeedProjectReleaseAsync(
        AppDbContext ctx, string label, string status = "ready", bool deleted = false)
    {
        var release = new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = label,
            Kind = "project",
            Status = status,
            ImportedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            DeletedAt = deleted ? DateTime.UtcNow : null,
        };
        ctx.OeReleases.Add(release);
        await ctx.SaveChangesAsync();
        return release.Id;
    }

    private static async Task<int> SeedBuildAsync(
        AppDbContext ctx, int projectId, int? pipelineId, int releaseId, string status, DateTime startedAt,
        string? bcVersion = null, string? branch = null, string? defaultBranch = null)
    {
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            PipelineId = pipelineId,
            ReleaseId = releaseId,
            Status = status,
            StartedAt = startedAt,
            BcVersion = bcVersion,
            Branch = branch,
            DefaultBranch = defaultBranch,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        return build.Id;
    }

    private static async Task<int> SeedRepositoryAsync(AppDbContext ctx, int projectId, string name)
    {
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Provider = RepositoryProvider.GitHub,
            Url = $"https://github.com/cronus/{name}.git",
            DisplayName = name,
        };
        ctx.OeProjectRepositories.Add(repository);
        await ctx.SaveChangesAsync();
        return repository.Id;
    }

    private static async Task SeedDefaultBranchAsync(AppDbContext ctx, int repositoryId, string branch)
    {
        ctx.OeRepositoryBranchHeads.Add(new OeRepositoryBranchHead
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectRepositoryId = repositoryId,
            Branch = branch,
            HeadSha = new string('a', 40),
            PushedAt = DateTime.UtcNow,
            IsDefaultBranch = true,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }
}
