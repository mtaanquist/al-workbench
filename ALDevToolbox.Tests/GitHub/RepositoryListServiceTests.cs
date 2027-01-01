using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.Templates;
using ALDevToolbox.Tests.Builders;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// The rows behind the Repositories list (issue #1719): one per repository on a
/// solution the viewer may see, with its last build, what the customer runs and what
/// its app.json asks for - all from the database, so the page never waits on GitHub.
/// </summary>
public sealed class RepositoryListServiceTests : IDisposable
{
    private const int UserId = 6330;
    private const string RepoA = "cronus-dk/payment-import";
    private const string RepoB = "cronus-dk/warehouse-ext";

    private readonly TestDb _db = new();

    public RepositoryListServiceTests()
    {
        using var ctx = _db.NewContext();
        ctx.Users.Add(new User
        {
            Id = UserId,
            OrganizationId = TestDb.DefaultOrgId,
            Email = "lead@cronus.example",
            DisplayName = "lead@cronus.example",
            PasswordHash = "x",
            Role = UserRole.User,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        });
        ctx.SaveChanges();
        _db.OrgContext.CurrentUserId = UserId;
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_repository_behind_its_customer_says_what_it_is_on_and_what_would_move()
    {
        var (projectId, repositoryId) = await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: "28.2.45123.0");
        await SeedCheckAsync(RepoA, "27.0");
        await SeedDriftAsync(RepoA, "application", "27.0.0.0", "28.2.0.0");
        var buildId = await SeedBuildAsync(projectId, repositoryId, ProjectBuildStatus.Failed);

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.Repository.Should().Be(RepoA);
        row.HtmlUrl.Should().Be($"https://github.com/{RepoA}");
        row.CloneUrl.Should().Be($"https://github.com/{RepoA}.git");
        row.SolutionName.Should().Be("CRONUS A/S payments");
        row.BcVersion.Should().Be("28.2");
        row.Environment!.Name.Should().Be("Production");
        row.AppJsonApplication.Should().Be("27.0");
        row.HasAppJsonUpdate.Should().BeTrue();
        row.Changes.Should().ContainSingle(c => c.Current == "27.0.0.0" && c.Proposed == "28.2.0.0");
        row.LastBuild!.Id.Should().Be(buildId);
        row.LastBuild.Status.Should().Be(ProjectBuildStatus.Failed);
        row.PullRequest.Should().BeNull();
    }

    [Fact]
    public async Task An_app_that_numbers_itself_is_an_offer_not_a_change()
    {
        await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: "28.2.45123.0");
        await SeedDriftAsync(RepoA, "application", "27.0.0.0", "28.2.0.0");
        await SeedDriftAsync(RepoA, DependencyDriftService.AdoptVersionField, "1.3.0.0", "28.2.0.0");

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.Changes.Should().ContainSingle(c => c.Field == "application");
        row.Offers.Should().ContainSingle().Which.Should().Be(new AppVersionOffer("payment-import", "1.3.0.0", "28.2.0.0"));
    }

    [Theory]
    [InlineData("app.json", "payment-import")]
    [InlineData("Payments/app.json", "Payments")]
    [InlineData("src/Payments/app.json", "Payments")]
    public void An_extension_is_named_by_its_folder_or_the_repository(string path, string expected) =>
        RepositoryListService.ExtensionName(path, "cronus-dk/payment-import").Should().Be(expected);

    [Fact]
    public async Task An_up_to_date_repository_still_shows_its_version_with_nothing_to_update()
    {
        await SeedSolutionAsync(RepoB, "CRONUS A/S warehouse", production: "28.2.45123.0");
        await SeedCheckAsync(RepoB, "28.2");

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.AppJsonApplication.Should().Be("28.2");
        row.HasAppJsonUpdate.Should().BeFalse();
        row.LastBuild.Should().BeNull();
    }

    [Fact]
    public async Task An_update_pull_request_already_open_for_the_version_is_linked()
    {
        await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: "28.2.45123.0");
        await SeedDriftAsync(RepoA, "application", "27.0.0.0", "28.2.0.0");
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubUpdatePullRequests.Add(new GitHubUpdatePullRequest
            {
                OrganizationId = TestDb.DefaultOrgId,
                Repository = RepoA,
                Version = "28.2",
                PullRequestNumber = 12,
                HtmlUrl = $"https://github.com/{RepoA}/pull/12",
                OpenedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.PullRequest.Should().Be(new RepositoryListPullRequest(12, $"https://github.com/{RepoA}/pull/12"));
    }

    [Fact]
    public async Task A_solution_with_no_environment_has_no_bc_version_to_compare_with()
    {
        await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: null);

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.Environment.Should().BeNull();
        row.BcVersion.Should().BeNull();
    }

    [Fact]
    public async Task An_on_premises_solution_shows_the_version_set_by_hand()
    {
        var (projectId, _) = await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: "25.2.29365.0");
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Id == projectId).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.HostingType, ProjectHostingType.OurCloud)
                .SetProperty(p => p.BcVersionOverride, "25.3"));
        }

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.SolutionOnPremises.Should().BeTrue();
        row.Environment!.SetByHand.Should().BeTrue();
        row.BcVersion.Should().Be("25.3");
    }

    [Fact]
    public async Task A_private_solutions_repository_is_not_listed_to_someone_who_is_not_on_it()
    {
        await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: "28.2.45123.0", visibility: ProjectVisibility.Private);
        await SeedSolutionAsync(RepoB, "CRONUS A/S warehouse", production: "28.2.45123.0");

        (await ListAsync()).Select(r => r.Repository).Should().Equal(RepoB);
    }

    [Fact]
    public async Task A_pull_request_build_is_not_the_last_build_of_the_branch()
    {
        var (projectId, repositoryId) = await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: null);
        var branchBuild = await SeedBuildAsync(projectId, repositoryId, ProjectBuildStatus.Ready, startedAt: DateTime.UtcNow.AddHours(-2));
        await SeedBuildAsync(projectId, repositoryId, ProjectBuildStatus.Failed, trigger: ProjectBuildTrigger.PullRequest);

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.LastBuild!.Id.Should().Be(branchBuild);
    }

    [Fact]
    public async Task A_build_still_waiting_to_clone_is_the_last_build_of_every_repository_of_its_solution()
    {
        // A queued build has recorded no commits yet, so it is found by its solution (#1939).
        var (projectId, repositoryId) = await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: null);
        await SeedBuildAsync(projectId, repositoryId, ProjectBuildStatus.Ready, startedAt: DateTime.UtcNow.AddHours(-2));
        var queued = await SeedRunningBuildAsync(projectId, ProjectBuildStatus.Queued);

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.LastBuild!.Id.Should().Be(queued);
        row.LastBuild.Status.Should().Be(ProjectBuildStatus.Queued);
        (await LastBuildsAsync()).Should().ContainKey(repositoryId).WhoseValue.Should().Be(row.LastBuild);
    }

    [Fact]
    public async Task A_lost_build_or_a_pull_request_check_in_flight_does_not_replace_the_last_build()
    {
        var (projectId, repositoryId) = await SeedSolutionAsync(RepoA, "CRONUS A/S payments", production: null);
        var built = await SeedBuildAsync(projectId, repositoryId, ProjectBuildStatus.Ready, startedAt: DateTime.UtcNow.AddHours(-2));
        // Nothing resets a build row whose job was lost; the startup sweep fails its release.
        await SeedRunningBuildAsync(projectId, ProjectBuildStatus.Building, releaseStatus: "failed");
        await SeedRunningBuildAsync(projectId, ProjectBuildStatus.Queued, trigger: ProjectBuildTrigger.PullRequest);

        var row = (await ListAsync()).Should().ContainSingle().Subject;

        row.LastBuild!.Id.Should().Be(built);
    }

    [Fact]
    public async Task The_template_a_repository_is_on_shows_by_its_name()
    {
        await using (var ctx = _db.NewContext())
        {
            var onPrem = TemplateBuilder.Default("runtime-onprem");
            onPrem.Name = "CRONUS on-premises";
            ctx.RuntimeTemplates.Add(onPrem);
            await ctx.SaveChangesAsync();
        }
        await SeedSolutionAsync(RepoA, "CRONUS A/S", production: null);
        await SeedSolutionAsync(RepoB, "CRONUS A/S warehouse", production: null);
        await SeedFileCheckAsync(RepoA, DateTime.UtcNow, templateKey: "runtime-onprem");
        await SeedFileCheckAsync(RepoB, DateTime.UtcNow, templateKey: "runtime-gone");

        var rows = await ListAsync();

        var a = rows.Single(r => r.FullName == RepoA).Files!;
        a.TemplateKey.Should().Be("runtime-onprem");
        a.TemplateName.Should().Be("CRONUS on-premises");
        rows.Single(r => r.FullName == RepoB).Files!.TemplateName
            .Should().Be("runtime-gone", "a template the organisation no longer has still says which one it was");
    }

    [Fact]
    public async Task A_repository_checked_without_a_template_shows_none()
    {
        await SeedSolutionAsync(RepoA, "CRONUS A/S", production: null);
        await SeedSolutionAsync(RepoB, "CRONUS A/S warehouse", production: null);
        await SeedFileCheckAsync(RepoA, DateTime.UtcNow, templateKey: "");
        await SeedFileCheckAsync(RepoB, DateTime.UtcNow);

        var rows = await ListAsync();

        var none = rows.Single(r => r.FullName == RepoA).Files!;
        none.TemplateKey.Should().BeEmpty();
        none.TemplateName.Should().BeNull();
        rows.Single(r => r.FullName == RepoB).Files!.TemplateKey
            .Should().BeNull("a check from before templates were recorded has not read one yet");
    }

    [Fact]
    public async Task An_always_included_file_saved_after_the_last_check_asks_for_a_new_check()
    {
        // Just after the seeded files and standards, which a fresh database already holds.
        var checkedAt = DateTime.UtcNow.AddMinutes(1);
        await SeedFileCheckAsync(RepoA, checkedAt);
        (await FilesChangedAsync()).Should().BeFalse();

        await using (var ctx = _db.NewContext())
        {
            ctx.OrganizationFiles.Add(new OrganizationFile
            {
                OrganizationId = TestDb.DefaultOrgId,
                Path = "AGENTS.md",
                Content = "# Agents",
                Ordering = 99,
                UpdatedAt = checkedAt.AddMinutes(5),
            });
            await ctx.SaveChangesAsync();
        }

        (await FilesChangedAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_standard_saved_after_only_some_checks_still_asks_for_a_new_check()
    {
        var now = DateTime.UtcNow;
        await SeedFileCheckAsync(RepoA, now.AddHours(-2));
        await SeedFileCheckAsync(RepoB, now.AddMinutes(1));
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryStandardFiles.Add(new GitHubRepositoryStandardFile
            {
                OrganizationId = TestDb.DefaultOrgId,
                Path = "CLAUDE.md",
                Content = "# Claude",
                UpdatedAt = now.AddHours(-1),
            });
            await ctx.SaveChangesAsync();
        }

        (await FilesChangedAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Nothing_checked_yet_is_not_a_change_since_the_last_check()
    {
        await using (var ctx = _db.NewContext())
        {
            ctx.OrganizationFiles.Add(new OrganizationFile
            {
                OrganizationId = TestDb.DefaultOrgId,
                Path = "AGENTS.md",
                Content = "# Agents",
                Ordering = 99,
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        (await FilesChangedAsync()).Should().BeFalse();
    }

    // ── Fixtures ─────────────────────────────────────────────────────────

    private async Task<List<RepositoryListRow>> ListAsync()
    {
        await using var ctx = _db.NewContext();
        var client = _db.NewGitHubAppClient(ctx, new FakeGitHubApi());
        var access = _db.NewGitHubAccessService(ctx, client);
        var drift = _db.NewDependencyDriftService(ctx, client, access);
        var service = new RepositoryListService(
            ctx,
            new ALDevToolbox.Services.ObjectExplorer.ProjectAccess(ctx, _db.OrgContext),
            drift,
            new CatalogService(ctx, NullLogger<CatalogService>.Instance, _db.OrgContext),
            _db.OrgContext);
        return await service.GetAsync();
    }

    private async Task<Dictionary<int, RepositoryListBuild>> LastBuildsAsync()
    {
        await using var ctx = _db.NewContext();
        var client = _db.NewGitHubAppClient(ctx, new FakeGitHubApi());
        var access = _db.NewGitHubAccessService(ctx, client);
        var drift = _db.NewDependencyDriftService(ctx, client, access);
        var service = new RepositoryListService(
            ctx,
            new ALDevToolbox.Services.ObjectExplorer.ProjectAccess(ctx, _db.OrgContext),
            drift,
            new CatalogService(ctx, NullLogger<CatalogService>.Instance, _db.OrgContext),
            _db.OrgContext);
        return await service.GetLastBuildsAsync();
    }

    private async Task<int> SeedRunningBuildAsync(
        int projectId, string status, string trigger = ProjectBuildTrigger.Push, string releaseStatus = "ingesting")
    {
        await using var ctx = _db.NewContext();
        var release = new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = "CRONUS " + Guid.NewGuid().ToString("N"),
            Kind = "project",
            Status = releaseStatus,
            ImportedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeReleases.Add(release);
        await ctx.SaveChangesAsync();
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            ReleaseId = release.Id,
            Status = status,
            Trigger = trigger,
            StartedAt = DateTime.UtcNow,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        return build.Id;
    }

    private async Task<bool> FilesChangedAsync()
    {
        await using var ctx = _db.NewContext();
        var client = _db.NewGitHubAppClient(ctx, new FakeGitHubApi());
        var access = _db.NewGitHubAccessService(ctx, client);
        var drift = _db.NewDependencyDriftService(ctx, client, access);
        var service = new RepositoryListService(
            ctx,
            new ALDevToolbox.Services.ObjectExplorer.ProjectAccess(ctx, _db.OrgContext),
            drift,
            new CatalogService(ctx, NullLogger<CatalogService>.Instance, _db.OrgContext),
            _db.OrgContext);
        return await service.WorkspaceFilesChangedSinceCheckAsync();
    }

    private async Task SeedFileCheckAsync(string fullName, DateTime checkedAt, string? templateKey = null)
    {
        await using var ctx = _db.NewContext();
        ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
        {
            OrganizationId = TestDb.DefaultOrgId,
            Repository = fullName,
            TemplateKey = templateKey,
            CheckedAt = checkedAt,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task<(int ProjectId, int RepositoryId)> SeedSolutionAsync(
        string fullName, string name, string? production, ProjectVisibility visibility = ProjectVisibility.Public)
    {
        await using var ctx = _db.NewContext();
        var now = DateTime.UtcNow;
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId,
            Provider = RepositoryProvider.GitHub,
            Url = $"https://github.com/{fullName}.git",
            DisplayName = fullName.Split('/')[^1],
            AccessConfirmedAt = now,
        };
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = name,
            DefaultArtifactCountry = "dk",
            Visibility = visibility,
            CreatedByUserId = visibility == ProjectVisibility.Private ? null : UserId,
            CreatedAt = now,
            UpdatedAt = now,
            Repositories = [repository],
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        if (production is not null)
        {
            ctx.OeProjectEnvironments.Add(new OeProjectEnvironment
            {
                OrganizationId = TestDb.DefaultOrgId,
                ProjectId = project.Id,
                Name = "Production",
                Type = "Production",
                Version = production,
                FetchedAt = now,
            });
            await ctx.SaveChangesAsync();
        }
        return (project.Id, repository.Id);
    }

    private async Task SeedCheckAsync(string fullName, string application)
    {
        await using var ctx = _db.NewContext();
        ctx.GitHubRepositoryChecks.Add(new GitHubRepositoryCheck
        {
            OrganizationId = TestDb.DefaultOrgId,
            Repository = fullName.ToLowerInvariant(),
            Application = application,
            CheckedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task SeedDriftAsync(string fullName, string field, string current, string proposed)
    {
        await using var ctx = _db.NewContext();
        var now = DateTime.UtcNow;
        var release = new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = "Business Central 28.2 (DK)",
            Kind = "first_party",
            Status = "ready",
            BcVersion = "28.2.50931.51727",
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.OeReleases.Add(release);
        await ctx.SaveChangesAsync();
        ctx.GitHubRepositoryDrift.Add(new GitHubRepositoryDrift
        {
            OrganizationId = TestDb.DefaultOrgId,
            Repository = fullName,
            Path = "app.json",
            Field = field,
            Current = current,
            Proposed = proposed,
            ReleaseId = release.Id,
            DetectedAt = now,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task<int> SeedBuildAsync(
        int projectId, int repositoryId, string status, string trigger = ProjectBuildTrigger.Push, DateTime? startedAt = null)
    {
        await using var ctx = _db.NewContext();
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Status = status,
            Trigger = trigger,
            StartedAt = startedAt ?? DateTime.UtcNow,
            FinishedAt = status is ProjectBuildStatus.Ready or ProjectBuildStatus.Failed ? DateTime.UtcNow : null,
        };
        build.RepoCommits.Add(new OeProjectBuildRepoCommit
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectRepositoryId = repositoryId,
            RepoUrl = "https://github.com/x",
            RepoDisplayName = "x",
            CommitHash = "abc123",
        });
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        return build.Id;
    }
}
