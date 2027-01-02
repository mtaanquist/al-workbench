using System.Net;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Endpoints;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Email;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.Notifications;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Delivery;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Templates;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// A person who left is one event for the organisation (#1990, part 2): everything
/// they turned on to run on its own pauses with their name on the reason, the Admins
/// hear once, and someone who can reach the repositories takes over.
/// See <c>.design/github-integration-phase2.md</c>, "When the person behind an
/// automation leaves".
/// </summary>
public sealed class AutomationPauseTests : IDisposable
{
    private const long InstallationId = 42;
    private const string Origin = "https://workbench.cronus.example";
    private const string NoGitHub = "Anna Berg no longer has access on GitHub.";
    private const string NotActive = "Anna Berg is no longer active in AL Workbench.";

    private readonly TestDb _db = new();
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly CapturingEmailService _email = new();

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    // ── Pausing ──────────────────────────────────────────────────────────

    [Fact]
    public async Task One_run_that_finds_the_person_gone_pauses_everything_they_turned_on()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var colleague = await SeedUserAsync("Colleague");
        var noticed = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);
        var other = await SeedSolutionAsync("CRONUS Furniture", "cronus-dk/furniture", pullRequestsBy: anna);
        var builds = await SeedSolutionAsync("CRONUS Logistics", "cronus-dk/logistics", pullRequestsBy: null);
        var push = await SeedPipelineAsync(builds, buildOnPushBy: anna, previewCheckBy: anna);
        var theirs = await SeedSolutionAsync("CRONUS Toys", "cronus-dk/toys", pullRequestsBy: colleague);
        var theirPipeline = await SeedPipelineAsync(theirs, buildOnPushBy: colleague, previewCheckBy: colleague);

        (await PauseIfDepartedAsync(AutomationRef.PullRequests(noticed), DependencyDriftService.AutomaticNoGitHubAccessMessage))
            .Should().BeTrue("the pause took the place of the run's own reason");

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == noticed)).AutoUpdatePullRequestsBlocked.Should().Be(NoGitHub);
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == other)).AutoUpdatePullRequestsBlocked.Should().Be(NoGitHub);
        var paused = await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == push);
        paused.BuildOnPushBlocked.Should().Be(NoGitHub);
        paused.PreviewCheckBlocked.Should().Be(NoGitHub);
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == theirs)).AutoUpdatePullRequestsBlocked
            .Should().BeNull("somebody else turned it on");
        var untouched = await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == theirPipeline);
        untouched.BuildOnPushBlocked.Should().BeNull();
        untouched.PreviewCheckBlocked.Should().BeNull();
    }

    [Fact]
    public async Task The_admins_hear_once_with_every_solution_listed_and_nobody_else_does()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var admin = await SeedUserAsync("Admin One", UserRole.Admin);
        var second = await SeedUserAsync("Admin Two", UserRole.Admin);
        var editor = await SeedUserAsync("Editor", UserRole.Editor);
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);
        await SeedSolutionAsync("CRONUS Furniture", "cronus-dk/furniture", pullRequestsBy: anna);
        var logistics = await SeedSolutionAsync("CRONUS Logistics", "cronus-dk/logistics", pullRequestsBy: null);
        await SeedPipelineAsync(logistics, buildOnPushBy: anna, previewCheckBy: null);

        await PauseIfDepartedAsync(AutomationRef.PullRequests(coffee), DependencyDriftService.AutomaticNoGitHubAccessMessage);

        var sent = await NotificationsAsync();
        sent.Select(n => n.UserId).Should().BeEquivalentTo([admin, second], "one each for the Admins, none for anyone else");
        sent.Should().NotContain(n => n.UserId == editor || n.UserId == anna);
        var notice = sent.First();
        notice.Category.Should().Be(NotificationCategory.Automation);
        notice.Title.Should().Be("Automation paused: Anna Berg no longer has access on GitHub");
        notice.Detail.Should().Be(
            "Paused on 3 solutions: CRONUS Coffee, CRONUS Furniture, CRONUS Logistics. Take over the ones you look after on the Repositories list.");
        notice.Path.Should().Be("/repositories?show=paused");
        _email.Sent.Should().HaveCount(2).And.OnlyContain(e => e.Purpose == EmailPurpose.AutomationNotification);
        _email.Sent[0].Html.Should().Contain("CRONUS Coffee").And.Contain("CRONUS Furniture").And.Contain("CRONUS Logistics");
    }

    [Fact]
    public async Task The_same_departure_seen_again_writes_nothing_and_tells_nobody_twice()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await SeedUserAsync("Admin One", UserRole.Admin);
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);
        var furniture = await SeedSolutionAsync("CRONUS Furniture", "cronus-dk/furniture", pullRequestsBy: anna);
        await PauseIfDepartedAsync(AutomationRef.PullRequests(coffee), DependencyDriftService.AutomaticNoGitHubAccessMessage);

        // The next night: the other solution finds the same thing, then the first again.
        (await PauseIfDepartedAsync(AutomationRef.PullRequests(furniture), DependencyDriftService.AutomaticNoGitHubAccessMessage))
            .Should().BeTrue("the named reason stays instead of the run's own");
        (await PauseIfDepartedAsync(AutomationRef.PullRequests(coffee), DependencyDriftService.AutomaticNoGitHubAccessMessage))
            .Should().BeTrue();

        (await NotificationsAsync()).Should().ContainSingle("it is one event, not one per solution or per night");
        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == furniture)).AutoUpdatePullRequestsBlocked.Should().Be(NoGitHub);
    }

    [Fact]
    public async Task An_automation_that_runs_again_is_not_paused_again_by_the_ones_still_stuck()
    {
        // Anna lost one solution's repositories, not the other's: the other's next run
        // goes through and clears its pause, and must stay cleared.
        var anna = await SeedUserAsync("Anna Berg");
        await SeedUserAsync("Admin One", UserRole.Admin);
        var stuck = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);
        var fine = await SeedSolutionAsync("CRONUS Furniture", "cronus-dk/furniture", pullRequestsBy: anna);
        await PauseIfDepartedAsync(AutomationRef.PullRequests(stuck), DependencyDriftService.AutomaticNoGitHubAccessMessage);
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Id == fine)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoUpdatePullRequestsBlocked, (string?)null));
        }

        await PauseIfDepartedAsync(AutomationRef.PullRequests(stuck), DependencyDriftService.AutomaticNoGitHubAccessMessage);

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == fine)).AutoUpdatePullRequestsBlocked.Should().BeNull();
        (await NotificationsAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData("the build queue is full.")]
    // An uninstalled App stops everybody's automations: the organisation's problem, not one person leaving.
    [InlineData(GitHubAccessService.AppNotInstalledMessage)]
    [InlineData(null)]
    public async Task Any_other_reason_is_left_to_the_run(string? reason)
    {
        var anna = await SeedUserAsync("Anna Berg");
        await SeedUserAsync("Admin One", UserRole.Admin);
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);
        var furniture = await SeedSolutionAsync("CRONUS Furniture", "cronus-dk/furniture", pullRequestsBy: anna);

        (await PauseIfDepartedAsync(AutomationRef.PullRequests(coffee), reason)).Should().BeFalse();

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == furniture)).AutoUpdatePullRequestsBlocked.Should().BeNull();
        (await NotificationsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_automation_with_nobody_named_keeps_the_runs_own_reason()
    {
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: null, pullRequestsOn: true);

        (await PauseIfDepartedAsync(AutomationRef.PullRequests(coffee), DependencyDriftService.AutomaticNoOwnerMessage))
            .Should().BeFalse("there is no name to put on the reason");
    }

    [Fact]
    public async Task No_active_account_is_never_said_about_someone_who_is_active()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);

        (await PauseIfDepartedAsync(AutomationRef.PullRequests(coffee), DependencyDriftService.AutomaticNoOwnerMessage))
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_push_and_a_nightly_check_that_find_the_person_gone_pause_through_their_own_services()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await SeedUserAsync("Admin One", UserRole.Admin);
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);
        var pipeline = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: anna);

        await using (var ctx = _db.NewContext())
        {
            await new PushBuildService(ctx, NewPauseService(ctx)).SetBlockedAsync(pipeline, AutomatedBuilds.NoGitHubAccessMessage);
        }
        await using (var ctx = _db.NewContext())
        {
            // The check that night finds the same: nothing new to say.
            await new PreviewCheckService(ctx, null!, NullLogger<PreviewCheckService>.Instance, NewPauseService(ctx))
                .SetBlockedAsync(pipeline, AutomatedBuilds.NoGitHubAccessMessage);
            // A reason that is the pipeline's own is still stored as before.
            await new PushBuildService(ctx, NewPauseService(ctx)).SetBlockedAsync(pipeline, "no repository to build.");
        }

        await using var read = _db.NewContext();
        var row = await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == pipeline);
        row.PreviewCheckBlocked.Should().Be(NoGitHub);
        row.BuildOnPushBlocked.Should().Be("no repository to build.");
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee)).AutoUpdatePullRequestsBlocked.Should().Be(NoGitHub);
        (await NotificationsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Disabling_a_person_pauses_what_they_turned_on_and_later_runs_keep_the_reason()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var admin = await SeedUserAsync("Admin One", UserRole.Admin);
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);
        var pipeline = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: null);
        _db.OrgContext.CurrentUserId = admin;

        await using (var ctx = _db.NewContext())
        {
            var users = new ALDevToolbox.Services.Account.UserAdministrationService(
                ctx, TimeProvider.System, _db.OpenIddictTokens, _db.OrgContext,
                NullLogger<ALDevToolbox.Services.Account.UserAdministrationService>.Instance, NewPauseService(ctx));
            await users.DisableUserAsync(anna, TestDb.DefaultOrgId);
        }
        _db.OrgContext.CurrentUserId = null;
        // The night after, the run finds nobody active behind the solution.
        (await PauseIfDepartedAsync(AutomationRef.PullRequests(coffee), DependencyDriftService.AutomaticNoOwnerMessage))
            .Should().BeTrue();

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee)).AutoUpdatePullRequestsBlocked.Should().Be(NotActive);
        (await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == pipeline)).BuildOnPushBlocked.Should().Be(NotActive);
        var sent = await NotificationsAsync();
        sent.Should().ContainSingle();
        sent[0].Title.Should().Be("Automation paused: Anna Berg is no longer active in AL Workbench");
        sent[0].Detail.Should().StartWith("Paused on 1 solution: CRONUS Coffee.");
    }

    [Fact]
    public void A_long_list_of_solutions_is_cut_short_in_the_one_line_form()
    {
        AutomationPauseNotifier.DetailFor(["A", "B", "C", "D", "E", "F", "G"])
            .Should().StartWith("Paused on 7 solutions: A, B, C, D, E and 2 more.");
    }

    // ── The lists ────────────────────────────────────────────────────────

    [Fact]
    public async Task The_repositories_list_says_what_is_paused_on_a_rows_solution_and_why()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var both = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);
        await SeedPipelineAsync(both, buildOnPushBy: anna, previewCheckBy: null, blocked: NoGitHub);
        var buildsOnly = await SeedSolutionAsync("CRONUS Furniture", "cronus-dk/furniture", pullRequestsBy: null);
        await SeedPipelineAsync(buildsOnly, buildOnPushBy: null, previewCheckBy: anna, blocked: NotActive);
        await SeedSolutionAsync("CRONUS Logistics", "cronus-dk/logistics", pullRequestsBy: anna);
        // A reason left behind on a solution whose automatic pull requests were turned off is not a pause.
        await SeedSolutionAsync("CRONUS Toys", "cronus-dk/toys", pullRequestsBy: null, blocked: "stale");

        await using var ctx = _db.NewContext();
        var client = _db.NewGitHubAppClient(ctx, new FakeGitHubApi());
        var rows = await new RepositoryListService(
            ctx, new ProjectAccess(ctx, _db.OrgContext),
            _db.NewDependencyDriftService(ctx, client, _db.NewGitHubAccessService(ctx, client)),
            new CatalogService(ctx, NullLogger<CatalogService>.Instance, _db.OrgContext), _db.OrgContext).GetAsync();

        rows.Single(r => r.SolutionName == "CRONUS Coffee").Paused
            .Should().Be(new RepositoryListPause("Automatic pull requests and builds", NoGitHub));
        rows.Single(r => r.SolutionName == "CRONUS Furniture").Paused
            .Should().Be(new RepositoryListPause("Automatic builds", NotActive));
        rows.Single(r => r.SolutionName == "CRONUS Logistics").Paused.Should().BeNull();
        rows.Single(r => r.SolutionName == "CRONUS Toys").Paused.Should().BeNull();
    }

    [Fact]
    public async Task The_pipelines_list_carries_a_paused_build_on_new_commits()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: null);
        var paused = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: null, blocked: NoGitHub);
        var running = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: null);

        await using var ctx = _db.NewContext();
        var rows = await new ArtifactService(ctx, new ProjectAccess(ctx, _db.OrgContext)).ListPipelinesAsync();

        rows.Single(r => r.Id == paused).BuildOnPushBlocked.Should().Be(NoGitHub);
        rows.Single(r => r.Id == running).BuildOnPushBlocked.Should().BeNull();
    }

    // ── Taking over ──────────────────────────────────────────────────────

    [Fact]
    public async Task Taking_over_makes_the_caller_the_person_behind_everything_paused_on_the_solution()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var me = await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);
        var paused = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: anna, blocked: NoGitHub);
        var running = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: null);

        var taken = await TakeOverAsync(coffee, Api().LinkedAccountCan("write", "cronus-dk/coffee"));

        taken.Should().BeEquivalentTo(new AutomationTakeover(PullRequests: true, Builds: 2, PullRequestsRefused: false, Unreachable: []));
        taken.Message.Should().Be(
            "Taken over. Its automatic pull requests and builds now run for as long as you can reach the repositories on GitHub.");
        await using var read = _db.NewContext();
        var project = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee);
        project.AutoUpdatePullRequestsByUserId.Should().Be(me);
        project.AutoUpdatePullRequestsBlocked.Should().BeNull();
        var pipeline = await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == paused);
        (pipeline.BuildOnPushByUserId, pipeline.BuildOnPushBlocked).Should().Be((me, null));
        (pipeline.PreviewCheckByUserId, pipeline.PreviewCheckBlocked).Should().Be((me, null));
        (await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == running)).BuildOnPushByUserId
            .Should().Be(anna, "it was running, so it keeps the person it has");
    }

    [Fact]
    public async Task Someone_who_cannot_reach_the_repositories_is_refused_and_told_which()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);
        var pipeline = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: null, blocked: NoGitHub);

        var act = () => TakeOverAsync(coffee, Api().LinkedAccountCan("none", "cronus-dk/coffee"));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be("Not taken over: you cannot reach cronus-dk/coffee on GitHub.");
        await using var read = _db.NewContext();
        var project = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee);
        (project.AutoUpdatePullRequestsByUserId, project.AutoUpdatePullRequestsBlocked).Should().Be((anna, NoGitHub));
        (await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == pipeline)).BuildOnPushByUserId.Should().Be(anna);
    }

    [Fact]
    public async Task Read_access_takes_over_the_builds_and_leaves_the_pull_requests_paused()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var me = await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);
        var pipeline = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: null, blocked: NoGitHub);

        var taken = await TakeOverAsync(coffee, Api().LinkedAccountCan("read", "cronus-dk/coffee"));

        taken.Should().BeEquivalentTo(new AutomationTakeover(PullRequests: false, Builds: 1, PullRequestsRefused: true, Unreachable: []));
        taken.Message.Should().StartWith("Automatic builds taken over. Automatic pull requests are still paused:");
        await using var read = _db.NewContext();
        var project = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee);
        (project.AutoUpdatePullRequestsByUserId, project.AutoUpdatePullRequestsBlocked).Should().Be((anna, NoGitHub));
        (await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == pipeline)).BuildOnPushByUserId.Should().Be(me);
    }

    [Fact]
    public async Task Read_access_alone_does_not_take_over_pull_requests()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);

        var act = () => TakeOverAsync(coffee, Api().LinkedAccountCan("read", "cronus-dk/coffee"));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().StartWith("Not taken over: you can read this solution's repositories on GitHub but not change them");
    }

    [Fact]
    public async Task One_repository_out_of_reach_is_named_and_the_rest_is_taken_over()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var me = await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync(
            "CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub, secondRepository: "cronus-dk/roastery");

        var taken = await TakeOverAsync(coffee,
            Api().LinkedAccountCan("write", "cronus-dk/coffee").LinkedAccountCan("none", "cronus-dk/roastery"));

        taken.PullRequests.Should().BeTrue();
        taken.Unreachable.Should().Equal("cronus-dk/roastery");
        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee)).AutoUpdatePullRequestsByUserId.Should().Be(me);
    }

    [Fact]
    public async Task An_answer_github_did_not_give_is_not_a_yes()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);

        var act = () => TakeOverAsync(coffee, Api().On(HttpMethod.Get, "/user/4711", FakeGitHubApi.Unreachable));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be(AutomationTakeoverService.UnansweredRefusal);
        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee)).AutoUpdatePullRequestsByUserId.Should().Be(anna);
    }

    [Fact]
    public async Task Someone_with_no_github_account_connected_is_told_to_connect_it()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await ConnectOrganizationAsync();
        _db.OrgContext.CurrentUserId = await SeedUserAsync("Mads", UserRole.Admin);
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);

        var act = () => TakeOverAsync(coffee, Api());

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be(AutomationTakeoverService.NotLinkedRefusal);
    }

    [Fact]
    public async Task Only_someone_who_manages_the_solution_can_take_it_over()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await ActAsLinkedAsync("Mads", UserRole.Editor);
        var coffee = await SeedSolutionAsync(
            "CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub, visibility: ProjectVisibility.ReadOnly);

        var act = () => TakeOverAsync(coffee, Api().LinkedAccountCan("write", "cronus-dk/coffee"));

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee)).AutoUpdatePullRequestsByUserId.Should().Be(anna);
    }

    [Fact]
    public async Task A_solution_with_nothing_paused_keeps_the_person_it_has()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna);

        var taken = await TakeOverAsync(coffee, Api().LinkedAccountCan("write", "cronus-dk/coffee"));

        taken.NothingPaused.Should().BeTrue();
        taken.Message.Should().Be("Nothing is paused on this solution.");
        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee)).AutoUpdatePullRequestsByUserId.Should().Be(anna);
    }

    // ── An uninstalled App is not a person leaving ───────────────────────

    [Fact]
    public async Task A_pause_for_an_uninstalled_app_shows_its_reason_and_is_not_offered_for_take_over()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var coffee = await SeedSolutionAsync(
            "CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: GitHubAccessService.AppNotInstalledMessage);
        await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: null, blocked: GitHubAccessService.AppNotInstalledMessage);

        await using var ctx = _db.NewContext();
        var client = _db.NewGitHubAppClient(ctx, new FakeGitHubApi());
        var rows = await new RepositoryListService(
            ctx, new ProjectAccess(ctx, _db.OrgContext),
            _db.NewDependencyDriftService(ctx, client, _db.NewGitHubAccessService(ctx, client)),
            new CatalogService(ctx, NullLogger<CatalogService>.Instance, _db.OrgContext), _db.OrgContext).GetAsync();

        rows.Single().Paused.Should().Be(new RepositoryListPause(
            "Automatic pull requests and builds", GitHubAccessService.AppNotInstalledMessage, CanTakeOver: false));
    }

    [Fact]
    public async Task Nobody_takes_over_or_resumes_while_the_app_is_not_installed()
    {
        var anna = await SeedUserAsync("Anna Berg");
        await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);
        var pipeline = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: null, blocked: NoGitHub);
        FakeGitHubApi Uninstalled() => new FakeGitHubApi().On(
            HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
            HttpStatusCode.NotFound, "{\"message\":\"Integration not found\"}");

        var takeOver = () => TakeOverAsync(coffee, Uninstalled());
        var resume = () => ResumePullRequestsAsync(coffee, Uninstalled());
        var resumeBuilds = () => ResumeBuildOnPushAsync(pipeline, Uninstalled());

        (await takeOver.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be("Not taken over: " + GitHubAccessService.AppNotInstalledMessage);
        (await resume.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be("Not resumed: " + GitHubAccessService.AppNotInstalledMessage);
        (await resumeBuilds.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be("Not resumed: " + GitHubAccessService.AppNotInstalledMessage);
        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee)).AutoUpdatePullRequestsByUserId.Should().Be(anna);
        (await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == pipeline)).BuildOnPushByUserId.Should().Be(anna);
    }

    // ── Resume on the solution and pipeline pages asks GitHub too ────────

    [Theory]
    [InlineData("none", "Not resumed: you cannot reach cronus-dk/coffee on GitHub.")]
    [InlineData("read", "Not resumed: you can read this solution's repositories on GitHub but not change them, which automatic pull requests need.")]
    public async Task Resuming_automatic_pull_requests_needs_write_access_on_github(string permission, string refusal)
    {
        var anna = await SeedUserAsync("Anna Berg");
        await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);

        var act = () => ResumePullRequestsAsync(coffee, Api().LinkedAccountCan(permission, "cronus-dk/coffee"));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single().Should().Be(refusal);
        await using var read = _db.NewContext();
        var project = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee);
        (project.AutoUpdatePullRequestsByUserId, project.AutoUpdatePullRequestsBlocked).Should().Be((anna, NoGitHub));
    }

    [Fact]
    public async Task Resuming_automatic_pull_requests_with_write_access_makes_the_caller_the_person_behind_them()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var me = await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: anna, blocked: NoGitHub);

        await ResumePullRequestsAsync(coffee, Api().LinkedAccountCan("write", "cronus-dk/coffee"));

        await using var read = _db.NewContext();
        var project = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == coffee);
        (project.AutoUpdatePullRequestsByUserId, project.AutoUpdatePullRequestsBlocked).Should().Be((me, null));
    }

    [Fact]
    public async Task Resuming_a_pipelines_builds_needs_read_access_on_github()
    {
        var anna = await SeedUserAsync("Anna Berg");
        var me = await ActAsLinkedAsync("Mads");
        var coffee = await SeedSolutionAsync("CRONUS Coffee", "cronus-dk/coffee", pullRequestsBy: null);
        var pipeline = await SeedPipelineAsync(coffee, buildOnPushBy: anna, previewCheckBy: anna, blocked: NoGitHub);

        var noAccess = () => ResumeBuildOnPushAsync(pipeline, Api().LinkedAccountCan("none", "cronus-dk/coffee"));
        var noCheck = () => ResumePreviewCheckAsync(pipeline, Api().LinkedAccountCan("none", "cronus-dk/coffee"));
        var unanswered = () => ResumeBuildOnPushAsync(pipeline, Api().On(HttpMethod.Get, "/user/4711", FakeGitHubApi.Unreachable));

        (await noAccess.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be("Not resumed: you cannot reach cronus-dk/coffee on GitHub.");
        (await noCheck.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be("Not resumed: you cannot reach cronus-dk/coffee on GitHub.");
        (await unanswered.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Be("Not resumed: " + AutomationReach.UnansweredReason);
        await using (var read = _db.NewContext())
        {
            var row = await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == pipeline);
            (row.BuildOnPushByUserId, row.PreviewCheckByUserId, row.BuildOnPushBlocked).Should().Be((anna, anna, NoGitHub));
        }

        // Reading is all a build needs.
        await ResumeBuildOnPushAsync(pipeline, Api().LinkedAccountCan("read", "cronus-dk/coffee"));
        await ResumePreviewCheckAsync(pipeline, Api().LinkedAccountCan("read", "cronus-dk/coffee"));

        await using var after = _db.NewContext();
        var resumed = await after.OePipelines.AsNoTracking().SingleAsync(p => p.Id == pipeline);
        (resumed.BuildOnPushByUserId, resumed.BuildOnPushBlocked).Should().Be((me, null));
        (resumed.PreviewCheckByUserId, resumed.PreviewCheckBlocked).Should().Be((me, null));
    }

    // ── Fixtures ─────────────────────────────────────────────────────────

    private async Task ResumePullRequestsAsync(int projectId, FakeGitHubApi api)
    {
        await using var ctx = _db.NewContext();
        await _db.NewProjectService(ctx, _db.NewGitHubAccessService(ctx, _db.NewGitHubAppClient(ctx, api)))
            .ResumeAutoUpdatePullRequestsAsync(projectId);
    }

    private Task ResumeBuildOnPushAsync(int pipelineId, FakeGitHubApi api) =>
        WithPipelineServiceAsync(api, service => service.TakeOverBuildOnPushAsync(pipelineId));

    private Task ResumePreviewCheckAsync(int pipelineId, FakeGitHubApi api) =>
        WithPipelineServiceAsync(api, service => service.TakeOverPreviewCheckAsync(pipelineId));

    private async Task WithPipelineServiceAsync(FakeGitHubApi api, Func<PipelineService, Task> act)
    {
        await using var ctx = _db.NewContext();
        await act(new PipelineService(
            ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
            _db.NewGitHubAccessService(ctx, _db.NewGitHubAppClient(ctx, api)), NullLogger<PipelineService>.Instance));
    }

    private AutomationPauseService NewPauseService(AppDbContext ctx) =>
        _db.NewAutomationPauseService(ctx, email: _email, origin: Origin);

    private async Task<bool> PauseIfDepartedAsync(AutomationRef trigger, string? blocked)
    {
        await using var ctx = _db.NewContext();
        return await NewPauseService(ctx).PauseIfDepartedAsync(trigger, blocked);
    }

    private async Task<AutomationTakeover> TakeOverAsync(int projectId, FakeGitHubApi api)
    {
        await using var ctx = _db.NewContext();
        var client = _db.NewGitHubAppClient(ctx, api);
        return await new AutomationTakeoverService(
            ctx, new ProjectAccess(ctx, _db.OrgContext), _db.NewGitHubAccessService(ctx, client), _db.OrgContext,
            NullLogger<AutomationTakeoverService>.Instance).TakeOverAsync(projectId);
    }

    /// <summary>A GitHub that hands out the installation's token and knows no repository until told.</summary>
    private static FakeGitHubApi Api() => new FakeGitHubApi()
        .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
            HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
        .On(HttpMethod.Get, "/repos/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");

    private async Task<List<UserNotification>> NotificationsAsync()
    {
        await using var ctx = _db.NewContext();
        return await ctx.UserNotifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync();
    }

    private async Task<int> SeedUserAsync(string name, UserRole role = UserRole.User)
    {
        await using var ctx = _db.NewContext();
        var user = new User
        {
            OrganizationId = TestDb.DefaultOrgId,
            Email = $"{name.Replace(' ', '.').ToLowerInvariant()}@cronus.example",
            DisplayName = name,
            PasswordHash = "x",
            Role = role,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        return user.Id;
    }

    private async Task ConnectOrganizationAsync()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new ALDevToolbox.Services.Operations.GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
        await using var ctx = _db.NewContext();
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = TestDb.DefaultOrgId,
            GitHubInstallationId = InstallationId,
            GitHubOrgLogin = "cronus-dk",
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>The organisation connected to GitHub, and a new person in scope with their GitHub account linked.</summary>
    private async Task<int> ActAsLinkedAsync(string name, UserRole role = UserRole.Admin)
    {
        await ConnectOrganizationAsync();
        var userId = await SeedUserAsync(name, role);
        _db.OrgContext.CurrentUserId = userId;
        var oauth = new FakeGitHubApi()
            .On(HttpMethod.Post, "login/oauth/access_token", HttpStatusCode.OK, FakeGitHubApi.TokenJson())
            .On(HttpMethod.Get, "/user", HttpStatusCode.OK, FakeGitHubApi.UserJson());
        await using var ctx = _db.NewContext();
        await _db.NewGitHubAccessService(ctx, _db.NewGitHubAppClient(ctx, oauth)).LinkAsync("the-code");
        return userId;
    }

    private async Task<int> SeedSolutionAsync(
        string name, string repository, int? pullRequestsBy, string? blocked = null, bool? pullRequestsOn = null,
        string? secondRepository = null, ProjectVisibility visibility = ProjectVisibility.Public)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = name,
            DefaultArtifactCountry = "dk",
            Visibility = visibility,
            AutoUpdatePullRequests = pullRequestsOn ?? pullRequestsBy is not null,
            AutoUpdatePullRequestsByUserId = pullRequestsBy,
            AutoUpdatePullRequestsBlocked = blocked,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        foreach (var repo in new[] { repository, secondRepository }.Where(r => r is not null))
        {
            project.Repositories.Add(new OeProjectRepository
            {
                OrganizationId = TestDb.DefaultOrgId,
                Provider = RepositoryProvider.GitHub,
                Url = $"https://github.com/{repo}",
                DisplayName = repo!.Split('/')[^1],
                AccessConfirmedAt = DateTime.UtcNow,
            });
        }
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        return project.Id;
    }

    private async Task<int> SeedPipelineAsync(int projectId, int? buildOnPushBy, int? previewCheckBy, string? blocked = null)
    {
        await using var ctx = _db.NewContext();
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Name = "main " + Guid.NewGuid().ToString("N")[..8],
            Branch = "main",
            BuildOnPush = buildOnPushBy is not null,
            BuildOnPushByUserId = buildOnPushBy,
            BuildOnPushBlocked = buildOnPushBy is not null ? blocked : null,
            PreviewCheck = previewCheckBy is not null,
            PreviewCheckByUserId = previewCheckBy,
            PreviewCheckBlocked = previewCheckBy is not null ? blocked : null,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return pipeline.Id;
    }
}
