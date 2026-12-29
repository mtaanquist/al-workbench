using System.Diagnostics;
using System.Net;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.Migration;
using ALDevToolbox.Tests.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Tests.Migration;

/// <summary>
/// The last step of Migrate repositories (#1701): the workspace a preview built
/// is pushed into a new GitHub repository as one commit, the customer becomes a
/// solution, and every run is recorded. A solution of the same name with no
/// GitHub repository yet is joined; one that has a GitHub repository is refused,
/// unless it came from an earlier migration whose repository is gone and the
/// Admin chose to replace it.
/// </summary>
public sealed class RepositoryMigrationPublisherTests : IDisposable
{
    private const int UserId = 812;
    private const long InstallationId = 42;
    private const string OrgLogin = "cronus-dk";
    private const string RepoName = "cronus-as";
    private const string Repo = $"{OrgLogin}/{RepoName}";
    private const long RepoGitHubId = 4711;

    private readonly TestDb _db = new();
    private readonly MigrationTempDir _temp = new();

    public RepositoryMigrationPublisherTests()
    {
        using var ctx = _db.NewContext();
        ctx.Users.Add(new User
        {
            Id = UserId,
            OrganizationId = TestDb.DefaultOrgId,
            Email = "admin@cronus.example",
            DisplayName = "Ad Min",
            PasswordHash = "x",
            Role = UserRole.Admin,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        });
        ctx.SaveChanges();
        _db.OrgContext.CurrentUserId = UserId;
    }

    public void Dispose()
    {
        _temp.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task The_workspace_is_pushed_as_one_commit_naming_its_sources_and_the_run_is_recorded()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();
        var api = WritableApi();

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            var publisher = NewPublisher(ctx, api, bare);
            outcome = await publisher.PublishAsync(Job(), Request(), workspace, Commits, CancellationToken.None);
        }

        outcome.RepositoryFullName.Should().Be(Repo);
        outcome.FileCount.Should().Be(2);
        outcome.SolutionId.Should().NotBeNull();
        api.Calls.Should().Contain(c => c.Contains($"/orgs/{OrgLogin}/repos"));
        api.Calls.Should().NotContain(c => c.Contains("/git/blobs"), "the files go up in one push, not one call each");

        Git(bare, "ls-tree", "-r", "--name-only", "main").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should().BeEquivalentTo("cronus-base/app.json", "CRONUS.code-workspace");
        var message = Git(bare, "log", "-1", "--format=%B", "main");
        message.Should().Contain("cronus-base at abc1234").And.Contain("https://dev.azure.com/cronus/Sales");

        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.Succeeded.Should().BeTrue();
        row.RepositoryFullName.Should().Be(Repo);
        row.ProjectId.Should().Be(outcome.SolutionId);
        row.CreatedByUserId.Should().Be(UserId);
        row.Sources.Should().Be("cronus-base@abc1234");
        row.SourceRepositoryIds.Should().Be("r1", "Migrate again ticks the same repositories by id");
        row.RepositoryGitHubId.Should().Be(RepoGitHubId);
    }

    [Fact]
    public async Task A_shared_extension_gets_a_new_shared_extension_solution_and_the_run_says_so()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();
        var api = WritableApi();

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            outcome = await NewPublisher(ctx, api, bare).PublishAsync(
                Job() with { Target = MigrationTestServices.SharedTarget() }, Request(), workspace, Commits, CancellationToken.None);
        }

        await using var check = _db.NewContext();
        var solution = await check.OeProjects.AsNoTracking().SingleAsync(p => p.Id == outcome.SolutionId);
        solution.Kind.Should().Be(ProjectKind.SharedExtension);
        solution.Name.Should().Be("SharePoint Site Connector");
        solution.Visibility.Should().Be(ProjectVisibility.Public, "other solutions' builds can only take a dependency from a Public or Read-only one");
        (await check.RepositoryMigrations.AsNoTracking().SingleAsync()).SharedExtension.Should().BeTrue("Migrate again refills the choice");
    }

    [Fact]
    public async Task A_shared_extension_is_never_added_to_a_customers_solution_of_the_same_name()
    {
        await ReadyAsync();
        await SeedSolutionAsync("SharePoint Site Connector");
        var api = WritableApi();

        await using var ctx = _db.NewContext();
        var publisher = NewPublisher(ctx, api, _temp.Path);
        var clash = (await publisher.FindSolutionClashAsync("sharepoint site connector", CancellationToken.None, ProjectKind.SharedExtension))!;
        clash.OtherKind.Should().BeTrue();
        clash.CanJoin.Should().BeFalse("it has no GitHub repository, but it is a customer's solution");

        var act = () => publisher.CheckAsync("SharePoint Site Connector", Request(), CancellationToken.None, ProjectKind.SharedExtension);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors[RepositoryMigrationService.SolutionField]
            .Should().Contain("customer's solution");
        api.Calls.Should().NotContain(c => c.Contains($"/orgs/{OrgLogin}/repos"));
    }

    [Fact]
    public async Task A_customers_repositories_are_never_added_to_a_shared_extension_of_the_same_name()
    {
        await ReadyAsync();
        var id = await SeedSolutionAsync("CRONUS A/S");
        await using (var seed = _db.NewContext())
        {
            await seed.OeProjects.Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Kind, ProjectKind.SharedExtension));
        }

        await using var ctx = _db.NewContext();
        var publisher = NewPublisher(ctx, WritableApi(), _temp.Path);
        (await publisher.FindSolutionClashAsync("CRONUS A/S", CancellationToken.None))!.OtherKind.Should().BeTrue();
        var act = () => publisher.CheckAsync("CRONUS A/S", Request(), CancellationToken.None);
        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors[RepositoryMigrationService.SolutionField]
            .Should().Contain("is a shared extension");
    }

    [Fact]
    public async Task The_migration_commit_is_the_apps_with_the_person_who_ran_it_as_co_author()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();
        var api = WritableApi().On(HttpMethod.Get, "/users/al-workbench%5Bbot%5D", HttpStatusCode.OK,
            FakeGitHubApi.UserJson(149, "al-workbench[bot]"));

        await using (var ctx = _db.NewContext())
        {
            await NewPublisher(ctx, api, bare).PublishAsync(Job(), Request(), workspace, Commits, CancellationToken.None);
        }

        Git(bare, "log", "-1", "--format=%an <%ae>|%cn <%ce>", "main").Trim()
            .Should().Be("al-workbench[bot] <149+al-workbench[bot]@users.noreply.github.com>|al-workbench[bot] <149+al-workbench[bot]@users.noreply.github.com>");
        Git(bare, "log", "-1", "--format=%B", "main").Should().MatchRegex(@"\nCo-authored-by: \S+ <\S+@users\.noreply\.github\.com>");
    }

    [Fact]
    public async Task The_bot_account_follows_the_apps_name_on_github_not_a_stale_saved_one()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();
        // Saved as al-workbench, renamed on GitHub since (#1862).
        var api = WritableApi()
            .On(HttpMethod.Get, "/app", HttpStatusCode.OK, """{"id":123456,"slug":"cronus-workbench"}""")
            .On(HttpMethod.Get, "/users/cronus-workbench%5Bbot%5D", HttpStatusCode.OK, FakeGitHubApi.UserJson(150, "cronus-workbench[bot]"));

        await using (var ctx = _db.NewContext())
        {
            await NewPublisher(ctx, api, bare).PublishAsync(Job(), Request(), workspace, Commits, CancellationToken.None);
        }

        Git(bare, "log", "-1", "--format=%an <%ae>", "main").Trim()
            .Should().Be("cronus-workbench[bot] <150+cronus-workbench[bot]@users.noreply.github.com>");
    }

    [Fact]
    public async Task Without_the_apps_bot_account_the_commit_is_the_persons()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();

        await using (var ctx = _db.NewContext())
        {
            await NewPublisher(ctx, WritableApi(), bare).PublishAsync(Job(), Request(), workspace, Commits, CancellationToken.None);
        }

        Git(bare, "log", "-1", "--format=%an", "main").Trim().Should().NotContain("[bot]");
        Git(bare, "log", "-1", "--format=%B", "main").Should().NotContain("Co-authored-by");
    }

    private const string CompanionName = "cronus-as-ridder-sync";
    private const string Companion = $"{OrgLogin}/{CompanionName}";

    [Fact]
    public async Task A_repository_without_extensions_gets_a_plain_repository_of_its_own()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();
        var companionBare = _temp.Sub("companion.git");
        Git(companionBare, "init", "--quiet", "--bare");
        var source = CompanionSource();
        var api = WritableApi()
            .On(HttpMethod.Get, $"/repos/{Companion}", HttpStatusCode.NotFound)
            .OnSequence(HttpMethod.Post, $"/orgs/{OrgLogin}/repos",
                (HttpStatusCode.Created, FakeGitHubApi.RepositoryJson(Repo, id: RepoGitHubId)),
                (HttpStatusCode.Created, FakeGitHubApi.RepositoryJson(Companion, id: 4712)));

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            var publisher = NewPublisher(ctx, api, bare);
            publisher.PushUrl = r => r.Name == CompanionName ? companionBare : bare;
            outcome = await publisher.PublishAsync(CompanionJob(), CompanionRequest(), workspace, CompanionCommits, CancellationToken.None, [source]);
        }

        outcome.Warnings.Should().BeEmpty();
        outcome.CompanionRepositories.Should().ContainSingle()
            .Which.Should().Be(new MigrationCompanionOutcome("RidderSync", Companion, $"https://github.com/{Companion}"));
        Git(companionBare, "ls-tree", "-r", "--name-only", "main").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should().BeEquivalentTo("ARCHIVE.md", "src/Worker.cs", ".gitignore");
        Git(companionBare, "log", "-1", "--format=%B", "main").Should().Contain("RidderSync at def5678").And.Contain(Repo);
        Git(companionBare, "branch", "--list").Trim().Should().Be("main", "no working branches on a companion");
        Git(bare, "log", "-1", "--format=%B", "main").Should().NotContain("RidderSync", "the main repository holds none of it");
        api.Calls.Should().NotContain(c => c.Contains($"/repos/{Companion}/rulesets"), "the standard ruleset would require a build that never runs");

        await using var check = _db.NewContext();
        (await check.RepositoryMigrations.AsNoTracking().SingleAsync()).CompanionRepositories.Should().Be(Companion);
    }

    [Fact]
    public async Task A_companion_name_already_taken_is_refused_before_anything_is_created()
    {
        await ReadyAsync();
        var api = WritableApi().On(HttpMethod.Get, $"/repos/{Companion}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(Companion));

        await using var ctx = _db.NewContext();
        var act = () => NewPublisher(ctx, api, _temp.Path).CheckAsync("CRONUS A/S", CompanionRequest(), CancellationToken.None);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.CompanionField("r2")].Should().Contain($"already has a repository called {CompanionName}");
        api.Calls.Should().NotContain(c => c.StartsWith("POST") && c.Contains($"/orgs/{OrgLogin}/repos"));
    }

    [Fact]
    public async Task A_companion_name_github_redirects_to_a_renamed_repository_is_free()
    {
        await ReadyAsync();
        // GitHub answers an old name with the repository it was renamed to.
        var api = WritableApi().On(HttpMethod.Get, $"/repos/{Companion}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson($"{OrgLogin}/renamed-since"));

        await using var ctx = _db.NewContext();
        var act = () => NewPublisher(ctx, api, _temp.Path).CheckAsync("CRONUS A/S", CompanionRequest(), CancellationToken.None);

        await act.Should().NotThrowAsync();

        // Also when it points at a repository of that name moved to another organisation.
        var moved = WritableApi().On(HttpMethod.Get, $"/repos/{Companion}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson($"someone-else/{CompanionName}"));
        var elsewhere = () => NewPublisher(ctx, moved, _temp.Path).CheckAsync("CRONUS A/S", CompanionRequest(), CancellationToken.None);
        await elsewhere.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_companion_github_refuses_after_the_main_repository_is_a_warning_not_a_failure()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();
        var api = WritableApi()
            .On(HttpMethod.Get, $"/repos/{Companion}", HttpStatusCode.NotFound)
            .OnSequence(HttpMethod.Post, $"/orgs/{OrgLogin}/repos",
                (HttpStatusCode.Created, FakeGitHubApi.RepositoryJson(Repo, id: RepoGitHubId)),
                (HttpStatusCode.UnprocessableEntity, "{\"message\":\"Repository creation failed.\",\"errors\":[{\"resource\":\"Repository\","
                    + "\"field\":\"name\",\"message\":\"name already exists on this account\"}]}"));

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            outcome = await NewPublisher(ctx, api, bare)
                .PublishAsync(CompanionJob(), CompanionRequest(), workspace, CompanionCommits, CancellationToken.None, [CompanionSource()]);
        }

        outcome.RepositoryFullName.Should().Be(Repo);
        outcome.CompanionRepositories.Should().BeEmpty();
        outcome.Warnings.Should().ContainSingle().Which.Should().Contain("RidderSync was not moved").And.Contain("by hand");

        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.Succeeded.Should().BeTrue();
        row.CompanionRepositories.Should().BeNull();
        row.Message.Should().Contain("RidderSync was not moved");
    }

    [Fact]
    public async Task An_unexpected_failure_on_a_companion_still_records_the_run_as_created()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();
        var api = WritableApi()
            .On(HttpMethod.Get, $"/repos/{Companion}", HttpStatusCode.NotFound)
            .OnSequence(HttpMethod.Post, $"/orgs/{OrgLogin}/repos",
                (HttpStatusCode.Created, FakeGitHubApi.RepositoryJson(Repo, id: RepoGitHubId)),
                (FakeGitHubApi.Unreachable, null));

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            outcome = await NewPublisher(ctx, api, bare)
                .PublishAsync(CompanionJob(), CompanionRequest(), workspace, CompanionCommits, CancellationToken.None, [CompanionSource()]);
        }

        outcome.Warnings.Should().ContainSingle().Which.Should().Contain("RidderSync was not moved");
        await using var check = _db.NewContext();
        (await check.RepositoryMigrations.AsNoTracking().SingleAsync()).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_run_keeps_what_migrate_again_needs()
    {
        await ReadyAsync();
        var api = WritableApi().On(HttpMethod.Post, $"/orgs/{OrgLogin}/repos", HttpStatusCode.InternalServerError, "{}");
        var target = MigrationTestServices.Target(addTemplateExtensions: true);
        var job = Job() with { Target = target with { Plan = target.Plan with { ShortName = "CRO" } } };

        await using (var ctx = _db.NewContext())
        {
            var act = () => NewPublisher(ctx, api, _temp.Path).PublishAsync(job, Request(), _temp.Path, Commits, CancellationToken.None);
            await act.Should().ThrowAsync<Exception>();
        }

        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.SourceRepositoryIds.Should().Be("r1");
        row.ShortName.Should().Be("CRO");
        row.AddTemplateExtensions.Should().BeTrue();
        row.RepositoryGitHubId.Should().BeNull("no repository was made");
    }

    [Fact]
    public async Task A_renamed_repository_is_not_taken_for_gone()
    {
        await ReadyAsync();
        var solutionId = await SeedSolutionAsync("CRONUS A/S");
        await SeedHistoryAsync(solutionId, $"{OrgLogin}/old-cronus", gitHubId: 99);
        var api = WritableApi()
            .On(HttpMethod.Get, $"/repos/{OrgLogin}/old-cronus", HttpStatusCode.NotFound)
            .On(HttpMethod.Get, "/repositories/99", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson($"{OrgLogin}/cronus-renamed", id: 99));

        await using var ctx = _db.NewContext();
        var clash = await NewPublisher(ctx, api, _temp.Path).FindSolutionClashAsync("CRONUS A/S", CancellationToken.None);

        clash!.CanReplace.Should().BeFalse("GitHub still has the repository under its new name");
    }

    [Fact]
    public async Task A_repository_gone_by_its_github_number_can_be_replaced()
    {
        await ReadyAsync();
        var solutionId = await SeedSolutionAsync("CRONUS A/S");
        await SeedHistoryAsync(solutionId, $"{OrgLogin}/old-cronus", gitHubId: 99);
        var api = WritableApi().On(HttpMethod.Get, "/repositories/99", HttpStatusCode.NotFound);

        await using var ctx = _db.NewContext();
        var clash = await NewPublisher(ctx, api, _temp.Path).FindSolutionClashAsync("CRONUS A/S", CancellationToken.None);

        clash!.CanReplace.Should().BeTrue();
        api.Calls.Should().NotContain(c => c.Contains("/repos/cronus-dk/old-cronus"), "the number is asked, not the name");
    }

    [Fact]
    public async Task A_push_that_fails_says_to_delete_the_half_made_repository_and_is_recorded_as_failed()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, _) = Workspace();

        await using (var ctx = _db.NewContext())
        {
            var publisher = NewPublisher(ctx, WritableApi(), Path.Combine(_temp.Path, "no-such-remote"));
            var act = () => publisher.PublishAsync(Job(), Request(), workspace, Commits, CancellationToken.None);
            var error = (await act.Should().ThrowAsync<PlanValidationException>()).Which;
            error.Errors[GitHubWorkspaceRepositoryService.RepositoryField]
                .Should().Contain("could not be pushed").And.Contain($"Delete {Repo} on GitHub");
        }

        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.Succeeded.Should().BeFalse();
        row.Message.Should().Contain("could not be pushed");
        row.RepositoryFullName.Should().Be(Repo, "the history names the half-made repository to delete");
    }

    [Fact]
    public async Task A_replaced_solution_survives_a_run_github_refuses_before_the_code_is_in()
    {
        await ReadyAsync();
        var oldId = await SeedSolutionAsync("CRONUS A/S");
        await SeedHistoryAsync(oldId, $"{OrgLogin}/old-cronus");
        var api = WritableApi()
            .On(HttpMethod.Get, $"/repos/{OrgLogin}/old-cronus", HttpStatusCode.NotFound)
            .On(HttpMethod.Post, $"/orgs/{OrgLogin}/repos", HttpStatusCode.UnprocessableEntity,
                "{\"message\":\"Repository creation failed.\",\"errors\":[{\"resource\":\"Repository\","
                + "\"field\":\"name\",\"message\":\"name already exists on this account\"}]}");

        await using (var ctx = _db.NewContext())
        {
            var act = () => NewPublisher(ctx, api, _temp.Path)
                .PublishAsync(Job(), Request() with { ReplaceSolutionId = oldId }, _temp.Path, Commits, CancellationToken.None);
            await act.Should().ThrowAsync<PlanValidationException>();
        }

        await using var check = _db.NewContext();
        (await check.OeProjects.AsNoTracking().SingleAsync(p => p.Id == oldId)).DeletedAt.Should().BeNull();
        (await check.RepositoryMigrations.AsNoTracking().CountAsync(m => !m.Succeeded)).Should().Be(1);
    }

    [Fact]
    public async Task An_unexpected_github_failure_is_still_recorded()
    {
        await ReadyAsync();
        var api = WritableApi().On(HttpMethod.Post, $"/orgs/{OrgLogin}/repos", HttpStatusCode.InternalServerError, "{}");

        await using (var ctx = _db.NewContext())
        {
            var act = () => NewPublisher(ctx, api, _temp.Path)
                .PublishAsync(Job(), Request(), _temp.Path, Commits, CancellationToken.None);
            await act.Should().ThrowAsync<Exception>();
        }

        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.Succeeded.Should().BeFalse();
        row.Message.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_repository_in_another_github_organisation_is_never_taken_for_gone()
    {
        await ReadyAsync();
        var solutionId = await SeedSolutionAsync("CRONUS A/S");
        await SeedHistoryAsync(solutionId, "elsewhere/old-cronus");
        var api = WritableApi().On(HttpMethod.Get, "/repos/elsewhere/old-cronus", HttpStatusCode.NotFound);

        await using var ctx = _db.NewContext();
        var clash = await NewPublisher(ctx, api, _temp.Path).FindSolutionClashAsync("CRONUS A/S", CancellationToken.None);

        clash!.CanReplace.Should().BeFalse("out of this installation's sight is not the same as deleted");
    }

    [Fact]
    public async Task A_solution_without_a_github_repository_is_joined_rather_than_duplicated()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var existingId = await SeedSolutionAsync("CRONUS A/S", slug: "cronus");
        var (workspace, bare) = Workspace();
        var api = WritableApi();

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            var publisher = NewPublisher(ctx, api, bare);
            var clash = await publisher.FindSolutionClashAsync("cronus a/s", CancellationToken.None);
            clash!.CanJoin.Should().BeTrue();
            clash.Slug.Should().Be("cronus");
            outcome = await publisher.PublishAsync(Job(), Request(), workspace, Commits, CancellationToken.None);
        }

        outcome.SolutionId.Should().Be(existingId);
        outcome.SolutionSlug.Should().Be("cronus", "the page links the solution by its address, not its number");
        await using var check = _db.NewContext();
        (await check.OeProjects.AsNoTracking().CountAsync(p => p.DeletedAt == null)).Should().Be(1);
        (await check.OeProjectRepositories.AsNoTracking().SingleAsync(r => r.ProjectId == existingId))
            .Provider.Should().Be(RepositoryProvider.GitHub);
    }

    [Fact]
    public async Task A_solution_of_the_same_name_that_already_has_a_github_repository_is_refused_before_anything_is_created()
    {
        await ReadyAsync();
        var solutionId = await SeedSolutionAsync("CRONUS A/S");
        await SeedGitHubRepositoryAsync(solutionId, $"{OrgLogin}/cronus-existing");
        var api = WritableApi();

        await using var ctx = _db.NewContext();
        var publisher = NewPublisher(ctx, api, _temp.Path);
        var clash = (await publisher.FindSolutionClashAsync("cronus a/s", CancellationToken.None))!;
        clash.CanJoin.Should().BeFalse();
        clash.CanReplace.Should().BeFalse();

        var act = () => publisher.CheckAsync("CRONUS A/S", Request(), CancellationToken.None);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors
            .Should().ContainKey(RepositoryMigrationService.SolutionField);
        api.Calls.Should().NotContain(c => c.Contains($"/orgs/{OrgLogin}/repos"));
    }

    [Fact]
    public async Task A_solution_from_a_migration_whose_repository_still_exists_cannot_be_replaced()
    {
        await ReadyAsync();
        var solutionId = await SeedSolutionAsync("CRONUS A/S");
        await SeedHistoryAsync(solutionId, $"{OrgLogin}/old-cronus");
        var api = WritableApi().On(HttpMethod.Get, $"/repos/{OrgLogin}/old-cronus", HttpStatusCode.OK,
            FakeGitHubApi.RepositoryJson($"{OrgLogin}/old-cronus"));

        await using var ctx = _db.NewContext();
        var clash = await NewPublisher(ctx, api, _temp.Path).FindSolutionClashAsync("CRONUS A/S", CancellationToken.None);

        clash!.Id.Should().Be(solutionId);
        clash.CanReplace.Should().BeFalse();
    }

    [Fact]
    public async Task Replacing_a_solution_whose_migrated_repository_is_gone_deletes_it_and_creates_a_new_one()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var oldId = await SeedSolutionAsync("CRONUS A/S");
        await SeedHistoryAsync(oldId, $"{OrgLogin}/old-cronus");
        var api = WritableApi().On(HttpMethod.Get, $"/repos/{OrgLogin}/old-cronus", HttpStatusCode.NotFound);
        var (workspace, bare) = Workspace();

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            var publisher = NewPublisher(ctx, api, bare);
            var clash = await publisher.FindSolutionClashAsync("CRONUS A/S", CancellationToken.None);
            clash!.CanReplace.Should().BeTrue();

            // Without the Admin's say-so it is still refused.
            var refused = () => publisher.CheckAsync("CRONUS A/S", Request(), CancellationToken.None);
            (await refused.Should().ThrowAsync<PlanValidationException>()).Which.Errors[RepositoryMigrationService.SolutionField]
                .Should().Contain("Replace the existing solution");

            outcome = await publisher.PublishAsync(Job(), Request() with { ReplaceSolutionId = oldId }, workspace, Commits, CancellationToken.None);
        }

        outcome.SolutionId.Should().NotBe(oldId);
        await using var check = _db.NewContext();
        (await check.OeProjects.AsNoTracking().SingleAsync(p => p.Id == oldId)).DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task The_page_is_told_up_front_why_a_repository_cannot_be_created()
    {
        await using var ctx = _db.NewContext();
        var readiness = await NewPublisher(ctx, WritableApi(), _temp.Path).CheckGitHubAsync(CancellationToken.None);
        readiness.Blocker.Should().Contain("GitHub is not set up");
    }

    [Fact]
    public async Task The_page_is_told_up_front_which_github_organisation_the_repository_goes_to()
    {
        await ReadyAsync();
        await using var ctx = _db.NewContext();
        var readiness = await NewPublisher(ctx, WritableApi(), _temp.Path).CheckGitHubAsync(CancellationToken.None);
        readiness.Should().Be(new MigrationGitHubReadiness(OrgLogin, null));
    }

    [Fact]
    public async Task Asked_to_lock_the_sources_it_locks_and_renames_them_after_the_push_and_records_it()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        await SaveAzureDevOpsTokenAsync();
        var (workspace, bare) = Workspace();
        const string web = "https://dev.azure.com/cronus/Sales/_git/cronus-base";
        File.WriteAllText(Path.Combine(workspace, MigrationWorkspaceBuilder.ArchiveFile),
            $"| [cronus-base]({web}) | [abc1234]({web}/commit/abc1234) |\n");
        var ado = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps();
        var job = Job() with { Repositories = [Job().Repositories[0] with { ProjectId = "p1" }] };

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            outcome = await NewPublisher(ctx, WritableApi(), bare, _db.NewAzureDevOpsRepositoryLocker(ctx, ado))
                .PublishAsync(job, Request() with { LockSources = true, RenameSources = true }, workspace, Commits, CancellationToken.None);
        }

        outcome.LockedSources.Should().Equal("cronus-base");
        outcome.RenamedSources.Should().Equal("cronus-base");
        outcome.Warnings.Should().BeEmpty();
        ado.Requests.Should().Contain(r => r.Method == HttpMethod.Patch);
        Git(bare, "show", "main:ARCHIVE.md").Should()
            .Contain($"({web}-ARCHIVED)").And.Contain($"({web}-ARCHIVED/commit/abc1234)", "the old names stop resolving once renamed");

        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.SourcesLocked.Should().BeTrue();
        row.SourcesRenamed.Should().BeTrue();
    }

    [Fact]
    public async Task Not_asked_to_lock_it_never_calls_azure_devops()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        var (workspace, bare) = Workspace();
        var ado = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps();

        await using (var ctx = _db.NewContext())
        {
            await NewPublisher(ctx, WritableApi(), bare, _db.NewAzureDevOpsRepositoryLocker(ctx, ado))
                .PublishAsync(Job(), Request(), workspace, Commits, CancellationToken.None);
        }

        ado.Requests.Should().BeEmpty();
        await using var check = _db.NewContext();
        (await check.RepositoryMigrations.AsNoTracking().SingleAsync()).SourcesLocked.Should().BeFalse();
    }

    [Fact]
    public async Task A_lock_azure_devops_refuses_after_the_push_is_a_warning_not_a_failure()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        await SaveAzureDevOpsTokenAsync();
        var (workspace, bare) = Workspace();
        var ado = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps { RefuseDenyFor = "r1" };
        var job = Job() with { Repositories = [Job().Repositories[0] with { ProjectId = "p1" }] };

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            outcome = await NewPublisher(ctx, WritableApi(), bare, _db.NewAzureDevOpsRepositoryLocker(ctx, ado))
                .PublishAsync(job, Request() with { LockSources = true }, workspace, Commits, CancellationToken.None);
        }

        outcome.LockedSources.Should().BeEmpty();
        outcome.Warnings.Should().ContainSingle().Which.Should().Contain("not locked");
        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.Succeeded.Should().BeTrue("the repository on GitHub exists either way");
        row.SourcesLocked.Should().BeFalse();
        row.Message.Should().Contain("not locked");
    }

    [Fact]
    public async Task Anything_unexpected_while_locking_is_a_warning_and_the_run_is_still_recorded_as_created()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        await SaveAzureDevOpsTokenAsync();
        var (workspace, bare) = Workspace();
        var ado = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps { ThrowOnDeny = true };
        var job = Job() with { Repositories = [Job().Repositories[0] with { ProjectId = "p1" }] };

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            outcome = await NewPublisher(ctx, WritableApi(), bare, _db.NewAzureDevOpsRepositoryLocker(ctx, ado))
                .PublishAsync(job, Request() with { LockSources = true }, workspace, Commits, CancellationToken.None);
        }

        outcome.Warnings.Should().ContainSingle().Which.Should().Contain("Lock them by hand");
        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.Succeeded.Should().BeTrue();
        row.SourcesLocked.Should().BeFalse();
    }

    [Fact]
    public async Task A_rename_that_did_not_happen_says_to_do_it_by_hand_since_archive_md_already_links_it()
    {
        if (!GitAvailable()) return;
        await ReadyAsync();
        await SaveAzureDevOpsTokenAsync();
        var (workspace, bare) = Workspace();
        var ado = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps { ThrowOnDeny = true };
        var job = Job() with { Repositories = [Job().Repositories[0] with { ProjectId = "p1" }] };

        MigrationOutcome outcome;
        await using (var ctx = _db.NewContext())
        {
            outcome = await NewPublisher(ctx, WritableApi(), bare, _db.NewAzureDevOpsRepositoryLocker(ctx, ado))
                .PublishAsync(job, Request() with { LockSources = true, RenameSources = true }, workspace, Commits, CancellationToken.None);
        }

        outcome.Warnings.Should().Contain(w => w.Contains("cronus-base-ARCHIVED") && w.Contains("rename it"));
        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.SourcesLocked.Should().BeFalse();
        row.SourcesRenamed.Should().BeFalse();
    }

    [Fact]
    public void Only_repositories_whose_code_moved_are_locked()
    {
        AzureDevOpsRepository Repo(string id, string name) => new(id, name, $"https://dev.azure.com/cronus/Sales/_git/{name}",
            $"https://dev.azure.com/cronus/Sales/_git/{name}", "main", 1, false, "p1");
        var job = Job() with { Repositories = [Repo("r1", "cronus-base"), Repo("r2", "sync-service"), Repo("r3", "left-behind"), Repo("r4", "failed")] };
        var companionSources = new HashSet<string>(["sync-service", "left-behind", "failed"], StringComparer.Ordinal);
        MigrationCompanionOutcome[] created = [new("sync-service", "cronus-dk/cronus-as-sync-service", "https://github.com/cronus-dk/cronus-as-sync-service")];

        RepositoryMigrationPublisher.SourcesToLock(job, companionSources, created).Select(r => r.Name)
            .Should().Equal("cronus-base", "sync-service");
    }

    // --- helpers ------------------------------------------------------------

    private async Task SaveAzureDevOpsTokenAsync()
    {
        await using var ctx = _db.NewContext();
        await new ALDevToolbox.Services.Account.UserRepositoryTokenService(ctx, _db.OrgContext,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ALDevToolbox.Services.Account.UserRepositoryTokenService>.Instance,
                _db.DataProtectionProvider)
            .SaveTokenAsync(RepositoryProvider.AzureDevOps, "ado-pat", clear: false);
    }

    private static readonly IReadOnlyDictionary<string, string> Commits = new Dictionary<string, string> { ["cronus-base"] = "abc1234" };

    private static MigrationCreateRequest Request() =>
        new(RepoName, IsPrivate: true, AddPipelines: false, ReplaceSolutionId: null, Commits);

    private static MigrationPreviewJob Job() => new(
        Guid.NewGuid(),
        new AmbientOrganizationScope.OrganizationIdentity(TestDb.DefaultOrgId, UserId, false, false),
        new AzureDevOpsProject("cronus", "Sales"),
        [new AzureDevOpsRepository("r1", "cronus-base", "https://dev.azure.com/cronus/Sales/_git/cronus-base",
            "https://dev.azure.com/cronus/Sales/_git/cronus-base", "main", 1, false)],
        MigrationTestServices.Target());

    private static readonly IReadOnlyDictionary<string, string> CompanionCommits =
        new Dictionary<string, string> { ["cronus-base"] = "abc1234", ["RidderSync"] = "def5678" };

    private static MigrationCreateRequest CompanionRequest() =>
        Request() with { PinnedCommits = CompanionCommits, Companions = [new MigrationCompanionRequest("r2", CompanionName)] };

    private static MigrationPreviewJob CompanionJob() => Job() with
    {
        Repositories =
        [
            .. Job().Repositories,
            new AzureDevOpsRepository("r2", "RidderSync", "https://dev.azure.com/cronus/Sales/_git/RidderSync",
                "https://dev.azure.com/cronus/Sales/_git/RidderSync", "main", 1, false),
        ],
    };

    /// <summary>A cloned C# repository with no extension in it.</summary>
    private ClonedSource CompanionSource()
    {
        var dir = _temp.Sub("ridder");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "src", "Worker.cs"), "class Worker { }");
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "bin/");
        File.WriteAllText(Path.Combine(dir, "azure-pipelines.yml"), "trigger: none");
        return new ClonedSource("RidderSync", dir, "https://dev.azure.com/cronus/Sales/_git/RidderSync");
    }

    /// <summary>A built workspace folder, and an empty bare repository the push lands in.</summary>
    private (string Workspace, string Bare) Workspace()
    {
        var workspace = _temp.Sub("workspace");
        Directory.CreateDirectory(Path.Combine(workspace, "cronus-base"));
        File.WriteAllText(Path.Combine(workspace, "cronus-base", "app.json"), "{}");
        File.WriteAllText(Path.Combine(workspace, "CRONUS.code-workspace"), "{}");
        var bare = _temp.Sub("bare.git");
        Git(bare, "init", "--quiet", "--bare");
        return (workspace, bare);
    }

    private RepositoryMigrationPublisher NewPublisher(AppDbContext ctx, FakeGitHubApi api, string pushTo, AzureDevOpsRepositoryLocker? locker = null)
    {
        var client = _db.NewGitHubAppClient(ctx, api);
        var publisher = _db.NewRepositoryMigrationPublisher(ctx, client, _db.NewGitHubAccessService(ctx, client), locker);
        publisher.PushUrl = _ => pushTo;
        return publisher;
    }

    private static FakeGitHubApi WritableApi() =>
        new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, $"/orgs/{OrgLogin}/members/", HttpStatusCode.NoContent)
            .On(HttpMethod.Post, $"/orgs/{OrgLogin}/repos", HttpStatusCode.Created, FakeGitHubApi.RepositoryJson(Repo, id: RepoGitHubId))
            .On(HttpMethod.Post, $"/repos/{Repo}/git/refs", HttpStatusCode.Created, """{"ref":"refs/heads/x"}""");

    private async Task ReadyAsync()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
        await using (var ctx = _db.NewContext())
        {
            ctx.OrganizationSettings.Add(new OrganizationSettings
            {
                OrganizationId = TestDb.DefaultOrgId,
                GitHubInstallationId = InstallationId,
                GitHubOrgLogin = OrgLogin,
                GitHubConnectedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        await _db.LinkGitHubAccountAsync(UserId);
        await MigrationTestServices.SeedTemplateAsync(_db);
    }

    private async Task<int> SeedSolutionAsync(string name, string? slug = null)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = name,
            Slug = slug,
            Visibility = ProjectVisibility.Public,
            DefaultArtifactCountry = "dk",
            CreatedByUserId = UserId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        return project.Id;
    }

    private async Task SeedGitHubRepositoryAsync(int solutionId, string repository)
    {
        await using var ctx = _db.NewContext();
        ctx.OeProjectRepositories.Add(new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = solutionId,
            Provider = RepositoryProvider.GitHub,
            Url = $"https://github.com/{repository}.git",
            DisplayName = repository.Split('/')[1],
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>An earlier migration's run, and the repository row it registered on the solution.</summary>
    private async Task SeedHistoryAsync(int solutionId, string repository, long? gitHubId = null)
    {
        await SeedGitHubRepositoryAsync(solutionId, repository);
        await using var ctx = _db.NewContext();
        ctx.RepositoryMigrations.Add(new RepositoryMigration
        {
            OrganizationId = TestDb.DefaultOrgId,
            CreatedByUserId = UserId,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            SourceProject = "cronus/Sales",
            SourceProjectUrl = "https://dev.azure.com/cronus/Sales",
            Sources = "cronus-base@abc1234",
            CustomerName = "CRONUS A/S",
            TemplateKey = MigrationTestServices.TemplateKey,
            RepositoryFullName = repository,
            RepositoryUrl = "https://github.com/" + repository,
            RepositoryGitHubId = gitHubId,
            ProjectId = solutionId,
            Succeeded = true,
        });
        await ctx.SaveChangesAsync();
    }

    private static string Git(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = workDir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }

    private static bool GitAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("git", "--version") { RedirectStandardOutput = true, RedirectStandardError = true });
            p!.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
