using System.Net;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// Renaming a solution's repository from the Repositories list: on GitHub, as the
/// person, and here, keeping the row and moving what is stored by <c>owner/name</c>.
/// GitHub is stood in for by <see cref="FakeGitHubApi"/>.
/// </summary>
public sealed class RepositoryRenameServiceTests : IDisposable
{
    private const int UserId = 7410;
    private const string OrgLogin = "cronus-dk";
    private const string OldRepo = "cronus-dk/paymnet-import";
    private const string NewRepo = "cronus-dk/payment-import";

    private readonly TestDb _db = new();

    public RepositoryRenameServiceTests()
    {
        using var ctx = _db.NewContext();
        ctx.Users.Add(new User
        {
            Id = UserId,
            OrganizationId = TestDb.DefaultOrgId,
            Email = "editor@cronus.example",
            DisplayName = "editor@cronus.example",
            PasswordHash = "x",
            Role = UserRole.Editor,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        });
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = TestDb.DefaultOrgId,
            GitHubInstallationId = 99,
            GitHubOrgLogin = OrgLogin,
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        ctx.SaveChanges();
        _db.OrgContext.CurrentUserId = UserId;
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_rename_renames_on_github_and_keeps_the_row_with_its_new_address()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo, displayName: "paymnet-import");
        var api = new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(OldRepo, id: 4242))
            .On(HttpMethod.Patch, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(NewRepo, id: 4242));

        var result = await RenameAsync(api, repositoryId, "payment-import");

        result.Should().Be(new RepositoryRenameResult(NewRepo, AlreadyRenamed: false));
        api.Bodies.Should().ContainSingle(b => b.Call.StartsWith("PATCH")).Which.Body.Should().Contain("\"name\":\"payment-import\"");
        api.Credentials.Should().Contain(c => c.Call.StartsWith("PATCH") && c.Token == "ghu_access");
        await using var ctx = _db.NewContext();
        var row = await ctx.OeProjectRepositories.AsNoTracking().SingleAsync();
        row.Id.Should().Be(repositoryId);
        row.Url.Should().Be($"https://github.com/{NewRepo}.git");
        row.DisplayName.Should().Be("payment-import");
    }

    [Fact]
    public async Task What_is_stored_by_the_old_name_moves_to_the_new_one()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryChecks.Add(new GitHubRepositoryCheck
            {
                OrganizationId = TestDb.DefaultOrgId, Repository = OldRepo, Application = "27.0", CheckedAt = DateTime.UtcNow,
            });
            ctx.GitHubUpdatePullRequests.Add(new GitHubUpdatePullRequest
            {
                OrganizationId = TestDb.DefaultOrgId, Repository = OldRepo.ToLowerInvariant(), Version = "28.2",
                PullRequestNumber = 12, HtmlUrl = $"https://github.com/{OldRepo}/pull/12", OpenedAt = DateTime.UtcNow,
            });
            // A leftover check under the new name, from a repository that had it before.
            ctx.GitHubRepositoryChecks.Add(new GitHubRepositoryCheck
            {
                OrganizationId = TestDb.DefaultOrgId, Repository = NewRepo, Application = "19.0", CheckedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        var api = new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(OldRepo))
            .On(HttpMethod.Patch, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(NewRepo));

        await RenameAsync(api, repositoryId, "payment-import");

        await using var check = _db.NewContext();
        (await check.GitHubRepositoryChecks.AsNoTracking().SingleAsync())
            .Should().Match<GitHubRepositoryCheck>(c => c.Repository == NewRepo && c.Application == "27.0");
        (await check.GitHubUpdatePullRequests.AsNoTracking().SingleAsync()).Repository.Should().Be(NewRepo.ToLowerInvariant());
    }

    [Fact]
    public async Task The_repository_list_and_template_modules_follow_the_new_name()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        var now = DateTime.UtcNow;
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryCandidates.Add(new GitHubRepositoryCandidate
            {
                OrganizationId = TestDb.DefaultOrgId, FullName = OldRepo,
                HtmlUrl = $"https://github.com/{OldRepo}", CloneUrl = $"https://github.com/{OldRepo}.git",
                DefaultBranch = "main", AppName = "Payment Import", AppId = "1c0ffee0-0000-4000-8000-000000000001",
                AppJsonPath = "app.json", DiscoveredAt = now, LastSeenAt = now,
            });
            ctx.Modules.Add(new Module
            {
                OrganizationId = TestDb.DefaultOrgId, Key = "payments", Name = "Payments", ExtensionName = "Payments",
                SourceRepository = OldRepo, CreatedAt = now, UpdatedAt = now,
            });
            await ctx.SaveChangesAsync();
        }
        var api = new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(OldRepo))
            .On(HttpMethod.Patch, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(NewRepo));

        await RenameAsync(api, repositoryId, "payment-import");

        await using var check = _db.NewContext();
        (await check.GitHubRepositoryCandidates.AsNoTracking().SingleAsync())
            .Should().Match<GitHubRepositoryCandidate>(c => c.FullName == NewRepo && c.CloneUrl == $"https://github.com/{NewRepo}.git");
        (await check.Modules.AsNoTracking().SingleAsync(m => m.Key == "payments")).SourceRepository.Should().Be(NewRepo);
    }

    [Fact]
    public async Task Another_organisations_rows_under_the_same_name_are_left_alone()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryChecks.Add(new GitHubRepositoryCheck
            {
                OrganizationId = TestDb.OtherOrgId, Repository = OldRepo, Application = "27.0", CheckedAt = DateTime.UtcNow,
            });
            ctx.GitHubRepositoryChecks.Add(new GitHubRepositoryCheck
            {
                OrganizationId = TestDb.OtherOrgId, Repository = NewRepo, Application = "19.0", CheckedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        var api = new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(OldRepo))
            .On(HttpMethod.Patch, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(NewRepo));

        await RenameAsync(api, repositoryId, "payment-import");

        _db.OrgContext.CurrentOrganizationId = TestDb.OtherOrgId;
        await using var check = _db.NewContext();
        (await check.GitHubRepositoryChecks.AsNoTracking().OrderBy(c => c.Application).Select(c => c.Repository).ToListAsync())
            .Should().Equal(NewRepo, OldRepo);
    }

    [Fact]
    public async Task A_name_another_solution_already_has_is_refused_before_asking_github_to_rename()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        await SeedAsync(NewRepo, solutionName: "CRONUS A/S other");
        var api = new FakeGitHubApi()
            .OnMoved($"/repos/{OldRepo}", "https://api.github.com/repositories/4242")
            .On(HttpMethod.Get, "/repositories/4242", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(NewRepo, id: 4242));

        var act = () => RenameAsync(api, repositoryId, "payment-import");

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryRenameService.NameField].Should().Contain("another solution already has");
        api.Calls.Should().NotContain(c => c.StartsWith("PATCH"));
    }

    [Fact]
    public async Task Another_reason_github_gives_for_refusing_the_name_is_shown()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        var api = new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(OldRepo))
            .On(HttpMethod.Patch, $"/repos/{OldRepo}", HttpStatusCode.UnprocessableEntity,
                """{"message":"Validation Failed","errors":[{"resource":"Repository","code":"custom","field":"name","message":"name is reserved"}]}""");

        var act = () => RenameAsync(api, repositoryId, "payment-import");

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryRenameService.NameField].Should().Contain("name is reserved");
    }

    [Fact]
    public async Task A_repository_already_renamed_on_github_is_caught_up_with_without_renaming_it_again()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        var api = new FakeGitHubApi()
            .OnMoved($"/repos/{OldRepo}", "https://api.github.com/repositories/4242")
            .On(HttpMethod.Get, "/repositories/4242", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(NewRepo, id: 4242));

        var result = await RenameAsync(api, repositoryId, "payment-import");

        result.AlreadyRenamed.Should().BeTrue();
        api.Calls.Should().NotContain(c => c.StartsWith("PATCH"));
        await using var ctx = _db.NewContext();
        (await ctx.OeProjectRepositories.AsNoTracking().SingleAsync()).Url.Should().Be($"https://github.com/{NewRepo}.git");
    }

    [Fact]
    public async Task A_name_the_organisation_already_uses_is_refused_and_nothing_changes()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        var api = new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(OldRepo))
            .On(HttpMethod.Patch, $"/repos/{OldRepo}", HttpStatusCode.UnprocessableEntity,
                """{"message":"Validation Failed","errors":[{"resource":"Repository","code":"custom","field":"name","message":"name already exists on this account"}]}""");

        var act = () => RenameAsync(api, repositoryId, "payment-import");

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey(RepositoryRenameService.NameField)
            .WhoseValue.Should().Contain("already has a repository called payment-import");
        await using var ctx = _db.NewContext();
        (await ctx.OeProjectRepositories.AsNoTracking().SingleAsync()).Url.Should().Be($"https://github.com/{OldRepo}.git");
    }

    [Fact]
    public async Task Github_refusing_the_person_says_renaming_needs_admin_rights()
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        var api = new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{OldRepo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(OldRepo))
            .On(HttpMethod.Patch, $"/repos/{OldRepo}", HttpStatusCode.Forbidden, """{"message":"Must have admin rights to Repository."}""");

        var act = () => RenameAsync(api, repositoryId, "payment-import");

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryRenameService.NameField].Should().Contain("admin rights");
    }

    [Theory]
    [InlineData("")]
    [InlineData("payment import")]
    [InlineData("..")]
    [InlineData("paymnet-import")]
    public async Task A_name_github_would_not_take_or_the_current_one_is_refused_before_asking_github(string name)
    {
        await _db.LinkGitHubAccountAsync(UserId);
        var repositoryId = await SeedAsync(OldRepo);
        var api = new FakeGitHubApi();

        var act = () => RenameAsync(api, repositoryId, name);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey(RepositoryRenameService.NameField);
        api.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_user_who_is_not_an_editor_may_not_rename()
    {
        await using (var ctx = _db.NewContext())
        {
            (await ctx.Users.SingleAsync(u => u.Id == UserId)).Role = UserRole.User;
            await ctx.SaveChangesAsync();
        }
        var repositoryId = await SeedAsync(OldRepo);

        var act = () => RenameAsync(new FakeGitHubApi(), repositoryId, "payment-import");

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
    }

    [Fact]
    public async Task An_editor_who_may_not_manage_the_solution_may_not_rename_its_repository()
    {
        var repositoryId = await SeedAsync(OldRepo, visibility: ProjectVisibility.ReadOnly);

        var act = () => RenameAsync(new FakeGitHubApi(), repositoryId, "payment-import");

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
    }

    [Theory]
    [InlineData("https://github.com/cronus-dk/old.git", "https://github.com/cronus-dk/new.git")]
    [InlineData("https://github.com/cronus-dk/old", "https://github.com/cronus-dk/new")]
    [InlineData("https://github.com/cronus-dk/old/", "https://github.com/cronus-dk/new")]
    public void The_new_address_keeps_the_shape_of_the_old_one(string oldUrl, string expected) =>
        RepositoryRenameService.NewUrl(oldUrl, "cronus-dk/new").Should().Be(expected);

    // --- helpers ------------------------------------------------------------

    private async Task<RepositoryRenameResult> RenameAsync(FakeGitHubApi api, int repositoryId, string name)
    {
        await using var ctx = _db.NewContext();
        return await NewService(ctx, api).RenameAsync(repositoryId, name);
    }

    private RepositoryRenameService NewService(AppDbContext ctx, FakeGitHubApi api)
    {
        var client = _db.NewGitHubAppClient(ctx, api);
        var gitHubAccess = _db.NewGitHubAccessService(ctx, client);
        var access = new ProjectAccess(ctx, _db.OrgContext);
        var discovery = new ProjectDiscoveryService(ctx, _db.OrgContext, access, new ProjectDiscoveryQueue(),
            NullLogger<ProjectDiscoveryService>.Instance);
        return new RepositoryRenameService(
            ctx, _db.OrgContext, access, client, gitHubAccess, _db.NewGitHubConnectionService(ctx, gitHubAccess),
            discovery, NullLogger<RepositoryRenameService>.Instance);
    }

    private async Task<int> SeedAsync(
        string fullName, string? displayName = null, ProjectVisibility visibility = ProjectVisibility.Public,
        string solutionName = "CRONUS A/S payments")
    {
        await using var ctx = _db.NewContext();
        var now = DateTime.UtcNow;
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId,
            Provider = RepositoryProvider.GitHub,
            Url = $"https://github.com/{fullName}.git",
            DisplayName = displayName ?? fullName.Split('/')[^1],
            AccessConfirmedAt = now,
        };
        ctx.OeProjects.Add(new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = solutionName,
            DefaultArtifactCountry = "dk",
            Visibility = visibility,
            CreatedByUserId = null,
            CreatedAt = now,
            UpdatedAt = now,
            Repositories = [repository],
        });
        await ctx.SaveChangesAsync();
        return repository.Id;
    }
}
