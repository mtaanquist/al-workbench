using System.Net;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// "Build a pull request again" on the Repositories list: for a pull request whose
/// check never finished on GitHub, so nobody has to push again or merge past it.
/// GitHub is stood in for by <see cref="FakeGitHubApi"/>.
/// </summary>
public sealed class PullRequestRebuildServiceTests : IDisposable
{
    private const int UserId = 7411;
    private const long InstallationId = 99;
    private const string Repo = "cronus-dk/customer-app";
    private const string Head = "abc1234abc1234abc1234abc1234abc1234abc12";

    private readonly TestDb _db = new();
    private readonly GitHubWebhookQueue _queue = new();

    public PullRequestRebuildServiceTests()
    {
        using var ctx = _db.NewContext();
        ctx.Users.Add(new User
        {
            Id = UserId,
            OrganizationId = TestDb.DefaultOrgId,
            Email = "lead@cronus.example",
            DisplayName = "lead@cronus.example",
            PasswordHash = "x",
            Role = UserRole.Editor,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        });
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = TestDb.DefaultOrgId,
            GitHubInstallationId = InstallationId,
            GitHubOrgLogin = "cronus-dk",
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        ctx.SaveChanges();
        _db.OrgContext.CurrentUserId = UserId;
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Building_again_queues_the_pull_request_at_its_current_head()
    {
        await ConfigureDeploymentAsync();
        var repositoryId = await SeedAsync();
        var api = Api(PullRequestJson());

        await using (var ctx = _db.NewContext())
        {
            await NewService(ctx, api).RebuildAsync(repositoryId, 7);
        }

        _queue.Reader.TryRead(out var queued).Should().BeTrue();
        var job = queued.Should().BeOfType<GitHubPullRequestJob>().Subject;
        job.InstallationId.Should().Be(InstallationId);
        job.RepositoryFullName.Should().Be(Repo);
        job.PullRequestNumber.Should().Be(7);
        job.HeadSha.Should().Be(Head);
        job.HeadRef.Should().Be("feature/vat");
        job.DefaultBranch.Should().Be("main", "the organisation's branch rule reads it");
        job.IsOpened.Should().BeFalse("building again does not open a pull request");
    }

    [Fact]
    public async Task Building_again_stops_only_this_solutions_build_of_the_pull_request()
    {
        // Another solution tracking the same repository is not the asker's to stop or build.
        await ConfigureDeploymentAsync();
        var repositoryId = await SeedAsync();
        var projectId = await ProjectIdAsync(repositoryId);
        var otherRepositoryId = await SeedAsync(ProjectVisibility.Private);
        var otherProjectId = await ProjectIdAsync(otherRepositoryId);
        var mine = await SeedBuildAsync(projectId, repositoryId, 7, Head, ProjectBuildStatus.Building, withRelease: true);
        var theirs = await SeedBuildAsync(otherProjectId, otherRepositoryId, 7, Head, ProjectBuildStatus.Building, withRelease: true);
        var key = new GitHubPullRequestJob(InstallationId, Repo, string.Empty, 7, Head, string.Empty, string.Empty, string.Empty).Key;
        using var stuck = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        _queue.Announce(key, Head);
        _queue.BeginBuild(key, stuck, mine);
        _queue.BeginBuild(key, other, theirs);

        await using (var ctx = _db.NewContext())
        {
            await NewService(ctx, Api(PullRequestJson())).RebuildAsync(repositoryId, 7);
        }

        stuck.IsCancellationRequested.Should().BeTrue();
        other.IsCancellationRequested.Should().BeFalse();
        _queue.Reader.TryRead(out var queued).Should().BeTrue();
        queued.Should().BeOfType<GitHubPullRequestJob>().Which.OnlyProjectId.Should().Be(projectId);
    }

    [Fact]
    public async Task Only_repositories_on_solutions_the_user_manages_offer_building_again()
    {
        var managed = await SeedAsync();
        var readOnly = await SeedAsync(ProjectVisibility.ReadOnly);

        await using var ctx = _db.NewContext();
        var ids = await NewService(ctx, new FakeGitHubApi()).RebuildableRepositoryIdsAsync([managed, readOnly]);

        ids.Should().BeEquivalentTo([managed]);
    }

    [Fact]
    public async Task A_closed_pull_request_is_not_built_again()
    {
        await ConfigureDeploymentAsync();
        var repositoryId = await SeedAsync();

        await using var ctx = _db.NewContext();
        var act = () => NewService(ctx, Api(PullRequestJson(state: "closed"))).RebuildAsync(repositoryId, 7);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[PullRequestRebuildService.PullRequestField].Should().Contain("no longer open");
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_fork_pull_request_from_outside_the_organisation_is_not_built_again()
    {
        // Read again, the pull request passes the same fork rule as the delivery that opened it.
        await ConfigureDeploymentAsync();
        var repositoryId = await SeedAsync();

        await using var ctx = _db.NewContext();
        var act = () => NewService(ctx, Api(PullRequestJson(headRepository: "stranger/customer-app", association: "NONE")))
            .RebuildAsync(repositoryId, 7);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[PullRequestRebuildService.PullRequestField].Should().Contain("fork");
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task Somebody_who_may_not_build_the_solution_may_not_build_its_pull_requests()
    {
        await ConfigureDeploymentAsync();
        var repositoryId = await SeedAsync(ProjectVisibility.ReadOnly);
        var api = Api(PullRequestJson());

        await using var ctx = _db.NewContext();
        var act = () => NewService(ctx, api).RebuildAsync(repositoryId, 7);

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
        api.Calls.Should().NotContain(c => c.Contains("/pulls/"), "nothing is asked of GitHub for a refusal");
    }

    [Fact]
    public async Task The_open_pull_requests_are_listed_with_their_newest_build()
    {
        await ConfigureDeploymentAsync();
        var repositoryId = await SeedAsync();
        var projectId = await ProjectIdAsync(repositoryId);
        await SeedBuildAsync(projectId, repositoryId, 7, "0000000000000000000000000000000000000001", ProjectBuildStatus.Failed);
        await SeedBuildAsync(projectId, repositoryId, 7, Head, ProjectBuildStatus.Building);
        var api = Api(PullRequestJson())
            .On(HttpMethod.Get, $"/repos/{Repo}/pulls", HttpStatusCode.OK, $$"""
                [
                  { "number": 7, "title": "Post VAT to the right account", "user": { "login": "erik" },
                    "head": { "sha": "{{Head}}" }, "html_url": "https://github.com/{{Repo}}/pull/7", "updated_at": "2026-10-07T09:00:00Z" },
                  { "number": 8, "title": "Tidy the report layouts", "user": { "login": "sofie" },
                    "head": { "sha": "def5678def5678def5678def5678def5678def56" }, "html_url": "https://github.com/{{Repo}}/pull/8" }
                ]
                """);

        await using var ctx = _db.NewContext();
        var pulls = await NewService(ctx, api).ListOpenAsync(repositoryId);

        pulls.Select(p => p.Number).Should().Equal(7, 8);
        pulls[0].LastBuild.Should().NotBeNull();
        pulls[0].LastBuild!.Status.Should().Be(ProjectBuildStatus.Building, "the newest build is the one that counts");
        pulls[0].LastBuild!.IsCurrentCommit.Should().BeTrue();
        pulls[1].LastBuild.Should().BeNull();
        pulls[1].AuthorLogin.Should().Be("sofie");
    }

    // --- helpers ------------------------------------------------------------

    private PullRequestRebuildService NewService(AppDbContext ctx, FakeGitHubApi api)
    {
        var client = _db.NewGitHubAppClient(ctx, api);
        var gitHubAccess = _db.NewGitHubAccessService(ctx, client);
        return new PullRequestRebuildService(
            ctx, new ProjectAccess(ctx, _db.OrgContext), _db.NewGitHubConnectionService(ctx, gitHubAccess),
            client, _queue, NullLogger<PullRequestRebuildService>.Instance);
    }

    private static FakeGitHubApi Api(string pullRequest) => new FakeGitHubApi()
        .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
            HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
        .On(HttpMethod.Get, $"/repos/{Repo}/pulls/7", HttpStatusCode.OK, pullRequest);

    private static string PullRequestJson(string state = "open", string headRepository = Repo, string association = "MEMBER") => $$"""
        {
          "number": 7,
          "state": "{{state}}",
          "updated_at": "2026-10-07T09:00:00Z",
          "user": { "login": "erik" },
          "author_association": "{{association}}",
          "head": { "sha": "{{Head}}", "ref": "feature/vat", "repo": { "full_name": "{{headRepository}}", "owner": { "login": "{{headRepository.Split('/')[0]}}" } } },
          "base": {
            "ref": "main",
            "repo": { "full_name": "{{Repo}}", "clone_url": "https://github.com/{{Repo}}.git", "default_branch": "main" }
          }
        }
        """;

    private async Task ConfigureDeploymentAsync()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
    }

    private async Task<int> SeedAsync(ProjectVisibility visibility = ProjectVisibility.Public)
    {
        await using var ctx = _db.NewContext();
        var now = DateTime.UtcNow;
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId,
            Provider = RepositoryProvider.GitHub,
            Url = $"https://github.com/{Repo}.git",
            DisplayName = "customer-app",
            AccessConfirmedAt = now,
        };
        ctx.OeProjects.Add(new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = $"CRONUS A/S customer app ({visibility})",
            DefaultArtifactCountry = "dk",
            Visibility = visibility,
            CreatedAt = now,
            UpdatedAt = now,
            Repositories = [repository],
        });
        await ctx.SaveChangesAsync();
        return repository.Id;
    }

    private async Task<int> ProjectIdAsync(int repositoryId)
    {
        await using var ctx = _db.NewContext();
        return await ctx.OeProjectRepositories.Where(r => r.Id == repositoryId).Select(r => r.ProjectId).SingleAsync();
    }

    /// <summary>Seeds a pull-request build; answers its release id when <paramref name="withRelease"/>, else 0.</summary>
    private async Task<int> SeedBuildAsync(
        int projectId, int repositoryId, int number, string headSha, string status, bool withRelease = false)
    {
        await using var ctx = _db.NewContext();
        int? releaseId = null;
        if (withRelease)
        {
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
            releaseId = release.Id;
        }
        ctx.OeProjectBuilds.Add(new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            ReleaseId = releaseId,
            Status = status,
            Trigger = ProjectBuildTrigger.PullRequest,
            PullRequestNumber = number,
            HeadSha = headSha,
            HeadRepositoryId = repositoryId,
            StartedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        return releaseId ?? 0;
    }
}
