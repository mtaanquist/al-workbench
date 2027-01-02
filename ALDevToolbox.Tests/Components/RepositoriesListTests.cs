using System.Collections.Concurrent;
using System.Net;
using ALDevToolbox.Components.Pages.Repositories;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Organizations;
using ALDevToolbox.Services.Templates;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Tests.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Components;

/// <summary>
/// The Repositories list (issue #1719). The named user is a lead developer keeping
/// customer repositories current: they need to see which repositories are behind
/// their customer's Business Central, and open the pull requests that move them on
/// from the row - while somebody without a GitHub link still gets the list, just
/// without actions they cannot use.
/// </summary>
public sealed class RepositoriesListTests : IDisposable
{
    private const int UserId = 6340;
    private const long InstallationId = 42;
    private const string OrgLogin = "cronus-dk";
    private const string RepoA = "cronus-dk/payment-import";
    private const string RepoB = "cronus-dk/warehouse-ext";

    private const string BehindManifest = """
        {"id":"1c0ffee0-0000-4000-8000-000000000001","name":"Payment Import","publisher":"CRONUS",
         "version":"1.0.0.0","application":"27.0.0.0"}
        """;

    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    private readonly TestDb _db = new();
    private readonly BunitContext _ctx = new();
    private readonly BunitAuthorizationContext _auth;

    /// <summary>
    /// What the page logged. It swallows a failed load and a failed GitHub check
    /// (logging a warning and leaving the actions out), so without this a test that
    /// finds no actions cannot say why (#1742).
    /// </summary>
    private readonly ConcurrentQueue<string> _pageWarnings = new();

    public RepositoriesListTests()
    {
        _auth = _ctx.AddAuthorization();
        _auth.SetAuthorized("lead@cronus.example");

        _ctx.Services.AddSingleton<IOrganizationContext>(_db.OrgContext);
        _ctx.Services.AddDisplayTimeZone(_db);
        _ctx.Services.AddDbContext<ALDevToolbox.Data.AppDbContext>(opts =>
            opts.UseNpgsql(_db.ConnectionString).AddInterceptors(_db.CommandTracker));
        _ctx.Services.AddScoped<OrganizationConfigService>();
        _ctx.Services.AddScoped<RepositoryProviderPolicyService>();
        _ctx.Services.AddScoped<ProjectAccess>();
        _ctx.Services.AddScoped<CatalogService>();
        _ctx.Services.AddSingleton(new ProjectDiscoveryQueue());
        _ctx.Services.AddScoped<ProjectDiscoveryService>();
        _ctx.Services.AddScoped<ProjectService>();
        _ctx.Services.AddScoped<ArtifactService>();
        _ctx.Services.AddSingleton(new ALDevToolbox.Services.ObjectExplorer.Import.ProjectBuildQueue());
        _ctx.Services.AddScoped<BuildProgressService>();
        _ctx.Services.AddScoped(sp => _db.NewQuotaGuard(sp.GetRequiredService<ALDevToolbox.Data.AppDbContext>()));
        _db.AddRepositoryReadProbe(_ctx.Services);
        _db.AddStorageServices(_ctx.Services);
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.Services.AddSingleton(new IconCatalog(NullLogger<IconCatalog>.Instance));
        _ctx.Services.AddSingleton(NullLoggerFactory.Instance);
        _ctx.Services.AddSingleton(
            typeof(ILogger<>),
            typeof(NullLogger<>));
        _ctx.Services.AddSingleton<ILogger<RepositoriesList>>(new WarningLog(_pageWarnings));
        // The page's timers run ten times faster, so the live-update tests wait
        // half a second per tick rather than five.
        _ctx.Services.AddSingleton<TimeProvider>(new FastTimers(10));

        using var seed = _db.NewContext();
        seed.Users.Add(new User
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
        seed.SaveChanges();
        _db.OrgContext.CurrentUserId = UserId;
    }

    public void Dispose()
    {
        _db.WaitForQueriesToSettle();
        _ctx.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task No_repositories_says_where_to_add_one()
    {
        _db.AddGitHubServices(_ctx.Services, new FakeGitHubApi());

        var cut = _ctx.Render<RepositoriesList>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No repositories yet"), WaitTimeout);
        cut.FindAll("a[href='/solutions']").Should().Contain(a => a.TextContent.Contains("Go to solutions"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Shared_extensions_are_listed_here_even_before_they_have_a_repository()
    {
        _db.AddGitHubServices(_ctx.Services, new FakeGitHubApi());
        await using (var seed = _db.NewContext())
        {
            seed.OeProjects.Add(new OeProject
            {
                OrganizationId = TestDb.DefaultOrgId, Name = "SharePoint Site Connector", Kind = ProjectKind.SharedExtension,
                Visibility = ProjectVisibility.Public, DefaultArtifactCountry = "w1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var cut = _ctx.Render<RepositoriesList>();

        cut.WaitForAssertion(() => cut.Find(".repos-shared").TextContent
            .Should().Contain("SharePoint Site Connector").And.Contain("None yet").And.Contain("No builds yet"), WaitTimeout);
        cut.Markup.Should().Contain("No repositories yet", "the shared extension has no repository for the table");
    }

    [Fact]
    public async Task A_repository_behind_its_customer_shows_a_warning_next_to_its_version()
    {
        await ReadyAsync();
        await SeedAsync();
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var cut = _ctx.Render<RepositoriesList>();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain(RepoA), WaitTimeout);

        var row = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"));
        row.TextContent.Should().Contain("CRONUS A/S payments").And.Contain("28.2").And.Contain("27.0");
        row.QuerySelector(".repos__warn")!.GetAttribute("title")
            .Should().Contain("Business Central application 27.0.0.0 to 28.2.0.0");
        var upToDate = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("warehouse-ext"));
        upToDate.QuerySelector(".repos__warn").Should().BeNull();
        // Generate is the app's one primary action; nothing here competes with it.
        cut.FindAll(".btn--primary").Should().BeEmpty();
    }

    [Fact]
    public async Task A_build_waiting_to_start_shows_in_last_build_and_follows_it_to_its_result()
    {
        // #1939: a queued build has not cloned yet, so it used to be invisible here.
        await ReadyAsync();
        await SeedAsync();
        _db.AddGitHubServices(_ctx.Services, WritableApi());
        int buildId;
        await using (var ctx = _db.NewContext())
        {
            var projectId = await ctx.OeProjects.Where(p => p.Name == "CRONUS A/S payments").Select(p => p.Id).SingleAsync();
            buildId = await ALDevToolbox.Tests.Infrastructure.FreshnessSeed.AddRunningBuildAsync(
                _db, projectId, pipelineId: null, ProjectBuildStatus.Queued);
        }

        var cut = _ctx.Render<RepositoriesList>();
        cut.WaitForAssertion(() =>
            cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"))
                .QuerySelector("[data-build-progress]")!.TextContent.Should().Contain("Waiting"), WaitTimeout);

        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjectBuilds.Where(b => b.Id == buildId).ExecuteUpdateAsync(u => u
                .SetProperty(b => b.Status, ProjectBuildStatus.Failed)
                .SetProperty(b => b.FinishedAt, DateTime.UtcNow));
        }

        // The page reads the column again by itself while a build is in flight.
        cut.WaitForAssertion(() =>
        {
            var row = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"));
            row.QuerySelector("[data-build-progress]").Should().BeNull();
        }, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Updates_available_shows_only_the_repositories_that_are_behind()
    {
        await ReadyAsync();
        await SeedAsync();
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var cut = _ctx.Render<RepositoriesList>();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain(RepoB), WaitTimeout);
        await cut.Find("button.pill-tab:contains('Updates available')").ClickAsync(new());

        cut.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("payment-import");
    }

    [Fact]
    public async Task Opening_the_update_pull_request_from_the_row_shows_the_link_it_got_back()
    {
        await ReadyAsync();
        await SeedAsync();
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);
        await cut.Find("button.menu__item:contains('Create app.json pull request')").ClickAsync(new());

        cut.WaitForAssertion(
            () => cut.Markup.Should().Contain("Pull request opened").And.Contain($"https://github.com/{RepoA}/pull/77"),
            WaitTimeout);
    }

    [Fact]
    public async Task A_count_shows_as_a_number_and_a_missing_one_does_not_promise_a_later_count()
    {
        // RepoB has no check row: GitHub may never let it be read, so "Not checked",
        // never "yet". RepoA was checked but GitHub refused the branch count.
        await ReadyAsync();
        await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
            {
                OrganizationId = TestDb.DefaultOrgId, Repository = RepoA, CheckedAt = DateTime.UtcNow,
                OpenPullRequestCount = 1234, BranchCount = null,
            });
            await ctx.SaveChangesAsync();
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);

        var counted = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"));
        counted.QuerySelector("a.repos__count")!.GetAttribute("title").Should().Be("1234 open pull requests");
        counted.QuerySelectorAll(".u-sr-only").Select(s => s.TextContent).Should().Contain("Not counted");
        var notChecked = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("warehouse-ext"));
        notChecked.QuerySelectorAll(".u-sr-only").Select(s => s.TextContent).Should().Contain("Not checked");
        cut.Markup.Should().NotContain("Not counted yet");
    }

    [Fact]
    public async Task A_pull_request_closed_while_the_page_is_open_drops_off_its_row_without_a_reload()
    {
        // Someone working down the list merges pull requests on GitHub; the webhook
        // moves the count in the database, and the page follows it by itself.
        await ReadyAsync();
        await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
            {
                OrganizationId = TestDb.DefaultOrgId, Repository = RepoA, CheckedAt = DateTime.UtcNow,
                OpenPullRequestCount = 2, BranchCount = 3,
            });
            await ctx.SaveChangesAsync();
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);
        PullRequestTitle(cut).Should().Be("2 open pull requests");

        await using (var ctx = _db.NewContext())
        {
            await ctx.GitHubRepositoryFileChecks.Where(c => c.Repository == RepoA)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.OpenPullRequestCount, 1));
        }

        cut.WaitForAssertion(() => PullRequestTitle(cut).Should().Be("1 open pull request"), WaitTimeout);
    }

    [Fact]
    public async Task The_list_keeps_up_after_the_connection_it_was_opened_on_has_gone()
    {
        // The browser reconnects its circuit on a new connection (a laptop waking, a
        // network blip) while the page stays open. The live updates were started on the
        // old one, and there the signed-in user now reads as nobody: every tick failed
        // with "No organization in scope" until the page was reloaded.
        var http = new Microsoft.AspNetCore.Http.HttpContextAccessor
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [
                    new System.Security.Claims.Claim(HttpOrganizationContext.OrganizationIdClaim, TestDb.DefaultOrgId.ToString()),
                    new System.Security.Claims.Claim(HttpOrganizationContext.UserIdClaim, UserId.ToString()),
                ], "Test")),
            },
        };
        _ctx.Services.AddSingleton<IOrganizationContext>(new HttpOrganizationContext(http));
        await ReadyAsync();
        await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
            {
                OrganizationId = TestDb.DefaultOrgId, Repository = RepoA, CheckedAt = DateTime.UtcNow,
                OpenPullRequestCount = 2, BranchCount = 3,
            });
            await ctx.SaveChangesAsync();
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);
        PullRequestTitle(cut).Should().Be("2 open pull requests");

        // What ASP.NET Core does when the old connection's request ends.
        http.HttpContext = null;
        await using (var ctx = _db.NewContext())
        {
            await ctx.GitHubRepositoryFileChecks.Where(c => c.Repository == RepoA)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.OpenPullRequestCount, 1));
        }

        cut.WaitForAssertion(() => PullRequestTitle(cut).Should().Be("1 open pull request"), WaitTimeout);
        _pageWarnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_editors_and_above_can_select_repositories_to_change_many_at_once()
    {
        // The bulk actions change solutions' settings and open pull requests across many
        // repositories, so someone who only uses the generator does not get them.
        await ReadyAsync();
        await SeedAsync();
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var asUser = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(asUser);
        asUser.FindAll("th.data-table__col-check").Should().BeEmpty();

        _auth.SetRoles(HttpOrganizationContext.EditorRole);
        var asEditor = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(asEditor);
        asEditor.FindAll("th.data-table__col-check").Should().ContainSingle();
    }

    [Fact]
    public async Task Automatic_pull_requests_are_turned_on_for_the_selected_repositories_solutions()
    {
        // Repositories that came in through a migration have neither automatic box
        // ticked; turning them on one solution tab at a time is the chore this saves.
        await ReadyAsync();
        await SeedAsync();
        _db.AddGitHubServices(_ctx.Services, WritableApi());
        _auth.SetRoles(HttpOrganizationContext.EditorRole);

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);
        // Ticked until the bulk bar shows: a live refresh of the list can redraw the row
        // between finding its box and ticking it.
        cut.WaitForAssertion(() =>
        {
            if (cut.FindAll(".bulk-bar").Count == 0)
            {
                cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"))
                    .QuerySelector("td.data-table__col-check input")!.Change(true);
            }
            cut.Find(".bulk-bar button:contains('Automatic pull requests')");
        }, WaitTimeout);
        // Not awaited: the click's handler waits for the dialog's answer.
        var click = cut.Find(".bulk-bar button:contains('Automatic pull requests')").ClickAsync(new());
        cut.WaitForAssertion(() => cut.Find("#repo-auto-files"), WaitTimeout);
        cut.Find("#repo-auto-files").Change("on");
        cut.FindAll(".confirm-dialog__actions .btn").First(b => b.TextContent.Trim() == "Save").Click();

        await click;
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Automatic pull requests saved for this solution."), WaitTimeout);
        await using var read = _db.NewContext();
        var solutions = await read.OeProjects.AsNoTracking().OrderBy(p => p.Name).ToListAsync();
        solutions.Single(p => p.Name == "CRONUS A/S payments").AutoWorkspaceFilesPullRequests.Should().BeTrue();
        solutions.Single(p => p.Name == "CRONUS A/S payments").AutoUpdatePullRequestsByUserId.Should().Be(UserId);
        solutions.Single(p => p.Name == "CRONUS A/S payments").AutoUpdatePullRequests.Should().BeFalse("left as it was");
        solutions.Single(p => p.Name == "CRONUS A/S warehouse").AutoWorkspaceFilesPullRequests.Should().BeFalse("it was not selected");
    }

    [Fact]
    public async Task A_paused_solution_is_marked_filtered_and_taken_over_from_the_selection()
    {
        // The person who turned automatic pull requests on has left. An Editor who can
        // reach the repository finds the row under Paused and takes it over from there.
        await ReadyAsync();
        await SeedAsync();
        const string reason = "Anna Berg no longer has access on GitHub.";
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Name == "CRONUS A/S payments").ExecuteUpdateAsync(u => u
                .SetProperty(p => p.AutoUpdatePullRequests, true)
                .SetProperty(p => p.AutoUpdatePullRequestsBlocked, reason));
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi().LinkedAccountCan("write", RepoA));
        _auth.SetRoles(HttpOrganizationContext.EditorRole);
        _ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/repositories?show=paused");

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);

        // The notification's link opens the list on Paused: only the paused row, with why.
        cut.Find("button.pill-tab.is-active").TextContent.Should().Contain("Paused").And.Contain("1");
        cut.Markup.Should().NotContain(RepoB);
        cut.Find(".repos__paused").TextContent.Should().Contain("Paused").And.Contain($"Automatic pull requests paused: {reason}");

        cut.WaitForAssertion(() =>
        {
            if (cut.FindAll(".bulk-bar").Count == 0)
            {
                cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"))
                    .QuerySelector("td.data-table__col-check input")!.Change(true);
            }
            cut.Find(".bulk-bar button:contains('Take over')");
        }, WaitTimeout);
        // Not awaited: the click's handler waits for the dialog's answer.
        var click = cut.Find(".bulk-bar button:contains('Take over')").ClickAsync(new());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("will run in your name from now on"), WaitTimeout);
        cut.FindAll(".confirm-dialog__actions .btn").First(b => b.TextContent.Trim() == "Take over").Click();
        await click;

        await using var read = _db.NewContext();
        var solution = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Name == "CRONUS A/S payments");
        solution.AutoUpdatePullRequestsByUserId.Should().Be(UserId);
        solution.AutoUpdatePullRequestsBlocked.Should().BeNull();
        // Nothing is paused any more, and the filter says so rather than showing a bare table.
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Nothing is paused"), WaitTimeout);
    }

    [Fact]
    public async Task A_paused_row_has_its_own_take_over_and_the_paused_tab_takes_over_everything_shown()
    {
        // An Admin follows the notification's link: no ticking rows, the button is on the row.
        await ReadyAsync();
        await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Name == "CRONUS A/S payments").ExecuteUpdateAsync(u => u
                .SetProperty(p => p.AutoUpdatePullRequests, true)
                .SetProperty(p => p.AutoUpdatePullRequestsBlocked, "Anna Berg no longer has access on GitHub."));
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi().LinkedAccountCan("write", RepoA));
        _ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/repositories?show=paused");

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);

        cut.Find(".repos__take-all button").TextContent.Should().Contain("Take over all (1)");
        cut.FindAll(".btn--primary").Should().BeEmpty("Take over is an outline button like every other action on the list");
        // Not awaited: the click's handler waits for the dialog's answer.
        var click = cut.Find(".repos__paused button").ClickAsync(new());
        cut.WaitForAssertion(() => cut.Find(".confirm-dialog").TextContent.Should().Contain("CRONUS A/S payments"), WaitTimeout);
        cut.FindAll(".confirm-dialog__actions .btn").First(b => b.TextContent.Trim() == "Take over").Click();
        await click;

        await using var read = _db.NewContext();
        var solution = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Name == "CRONUS A/S payments");
        solution.AutoUpdatePullRequestsByUserId.Should().Be(UserId);
        solution.AutoUpdatePullRequestsBlocked.Should().BeNull();
    }

    [Fact]
    public async Task Without_a_github_account_take_over_is_shown_off_with_where_to_connect_one()
    {
        await ReadyAsync(link: false);
        await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Name == "CRONUS A/S payments").ExecuteUpdateAsync(u => u
                .SetProperty(p => p.AutoUpdatePullRequests, true)
                .SetProperty(p => p.AutoUpdatePullRequestsBlocked, "Anna Berg no longer has access on GitHub."));
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi());
        _ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/repositories?show=paused");

        var cut = _ctx.Render<RepositoriesList>();

        cut.WaitForAssertion(() =>
        {
            foreach (var place in new[] { ".repos__paused", ".repos__take-all" })
            {
                cut.Find($"{place} button").HasAttribute("disabled").Should().BeTrue();
                var link = cut.Find($"{place} a");
                link.TextContent.Should().Be("Connect your GitHub account to take over paused automation");
                link.GetAttribute("href").Should().Be("/account/repos");
            }
        }, WaitTimeout);
    }

    [Fact]
    public async Task A_pause_for_an_uninstalled_app_reads_on_the_row_and_is_not_offered_for_take_over()
    {
        // Not a person leaving: nobody can take it over until an Admin connects GitHub again.
        await ReadyAsync();
        await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Name == "CRONUS A/S payments").ExecuteUpdateAsync(u => u
                .SetProperty(p => p.AutoUpdatePullRequests, true)
                .SetProperty(p => p.AutoUpdatePullRequestsBlocked, GitHubAccessService.AppNotInstalledMessage));
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi());
        _auth.SetRoles(HttpOrganizationContext.EditorRole);

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);

        cut.Find(".repos__paused").TextContent.Should()
            .Contain("Automatic pull requests paused: the AL Workbench GitHub App is no longer installed for this organisation");
        cut.WaitForAssertion(() =>
        {
            if (cut.FindAll(".bulk-bar").Count == 0)
            {
                cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"))
                    .QuerySelector("td.data-table__col-check input")!.Change(true);
            }
            cut.Find(".bulk-bar button:contains('Take over')").HasAttribute("disabled").Should().BeTrue();
        }, WaitTimeout);
    }

    [Fact]
    public async Task Take_over_is_not_offered_for_rows_with_nothing_paused()
    {
        await ReadyAsync();
        await SeedAsync();
        _db.AddGitHubServices(_ctx.Services, WritableApi());
        _auth.SetRoles(HttpOrganizationContext.EditorRole);

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);
        cut.FindAll(".repos__paused").Should().BeEmpty();
        cut.WaitForAssertion(() =>
        {
            if (cut.FindAll(".bulk-bar").Count == 0)
            {
                cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"))
                    .QuerySelector("td.data-table__col-check input")!.Change(true);
            }
            cut.Find(".bulk-bar button:contains('Take over')").HasAttribute("disabled").Should().BeTrue();
        }, WaitTimeout);
    }

    [Fact]
    public async Task Check_all_again_rests_for_a_while_after_a_check()
    {
        await ReadyAsync();
        await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
            {
                OrganizationId = TestDb.DefaultOrgId, Repository = RepoA, CheckedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);
        var button = cut.Find("button[data-page-refresh]");
        button.HasAttribute("disabled").Should().BeTrue();
        button.GetAttribute("title").Should().Contain("less than 10 minutes ago");

        await using (var ctx = _db.NewContext())
        {
            await ctx.GitHubRepositoryFileChecks.ExecuteUpdateAsync(u => u.SetProperty(c => c.CheckedAt, DateTime.UtcNow.AddHours(-1)));
            await ctx.GitHubRepositoryChecks.ExecuteUpdateAsync(u => u.SetProperty(c => c.CheckedAt, DateTime.UtcNow.AddHours(-1)));
        }
        var later = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(later);
        later.Find("button[data-page-refresh]").HasAttribute("disabled").Should().BeFalse();
    }

    private static string? PullRequestTitle(IRenderedComponent<RepositoriesList> cut) =>
        cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"))
            .QuerySelector("a.repos__count")?.GetAttribute("title");

    /// <summary>
    /// The system clock with every timer shortened by a factor, so a page's five-second
    /// poll ticks within a test's patience. Only what <see cref="PeriodicTimer"/> uses.
    /// </summary>
    private sealed class FastTimers : TimeProvider
    {
        private readonly int _factor;

        public FastTimers(int factor) => _factor = factor;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, Shorten(dueTime), Shorten(period));

        private TimeSpan Shorten(TimeSpan span) =>
            span == Timeout.InfiniteTimeSpan || span <= TimeSpan.Zero ? span : span / _factor;
    }

    [Fact]
    public async Task A_repository_whose_workspace_files_differ_says_how_many_and_offers_a_pull_request()
    {
        await ReadyAsync();
        await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.AddRange(
                new GitHubRepositoryFileCheck
                {
                    OrganizationId = TestDb.DefaultOrgId, Repository = RepoA, CheckedAt = DateTime.UtcNow,
                    MissingPaths = [".github/workflows/refresh-test.yml"], ChangedPaths = [".gitignore"],
                },
                new GitHubRepositoryFileCheck
                {
                    OrganizationId = TestDb.DefaultOrgId, Repository = RepoB, CheckedAt = DateTime.UtcNow,
                });
            await ctx.SaveChangesAsync();
        }
        _db.AddGitHubServices(_ctx.Services, WritableApi());

        var cut = _ctx.Render<RepositoriesList>();
        WaitForGitHubActions(cut);

        var behind = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("payment-import"));
        behind.TextContent.Should().Contain("2 files to update");
        behind.QuerySelectorAll(".repos__warn").Select(w => w.GetAttribute("title")).Should()
            .Contain(t => t != null && t.Contains("Missing: .github/workflows/refresh-test.yml") && t.Contains("Different: .gitignore"));
        behind.QuerySelectorAll("button.menu__item").Select(b => b.TextContent).Should()
            .Contain("Create workspace files pull request");
        var upToDate = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("warehouse-ext"));
        upToDate.TextContent.Should().Contain("Up to date");
        upToDate.QuerySelectorAll("button.menu__item").Select(b => b.TextContent).Should()
            .NotContain(t => t.Contains("workspace files"));
    }

    [Fact]
    public async Task Somebody_without_a_github_link_sees_the_list_without_the_github_actions()
    {
        await SeedAsync();
        _db.AddGitHubServices(_ctx.Services, new FakeGitHubApi());

        var cut = _ctx.Render<RepositoriesList>();
        // Waits for the notice rather than the list: a GitHub check that threw would
        // also leave the actions out, but it shows no notice, so this cannot pass by
        // accident.
        cut.WaitForAssertion(
            () =>
            {
                cut.Markup.Should().Contain(RepoA);
                cut.FindAll(".alert").Should().NotBeEmpty(
                    "the page says why the GitHub actions are missing; it logged: {0}",
                    _pageWarnings.IsEmpty ? "nothing" : string.Join(" | ", _pageWarnings));
            },
            WaitTimeout);

        cut.FindAll("button.menu__item").Select(b => b.TextContent).Should()
            .NotContain(t => t.Contains("pull request") || t.Contains("Check again"));
        cut.Markup.Should().NotContain("Check all again");
    }

    // ── Fixtures ─────────────────────────────────────────────────────────

    /// <summary>
    /// Waits until the rows carry their GitHub actions. "Check again" is on every
    /// GitHub row once the page has decided the person can act on GitHub, so it is
    /// the signal that loading is complete. When the decision went the other way,
    /// the failure carries the warning the page logged (the check threw) or the
    /// notice it shows (the check said no) instead of an empty menu.
    /// </summary>
    private void WaitForGitHubActions(IRenderedComponent<RepositoriesList> cut) =>
        cut.WaitForAssertion(
            () => cut.FindAll("button.menu__item").Select(b => b.TextContent).Should().Contain(
                "Check again",
                "the page shows GitHub actions once it has loaded for a linked user; it logged: {0}; its notices: {1}",
                _pageWarnings.IsEmpty ? "nothing" : string.Join(" | ", _pageWarnings),
                string.Join(" | ", cut.FindAll(".alert").Select(a => a.TextContent.Trim()))),
            WaitTimeout);

    /// <summary>Keeps the page's warnings and errors, exception included.</summary>
    private sealed class WarningLog : ILogger<RepositoriesList>
    {
        private readonly ConcurrentQueue<string> _sink;

        public WarningLog(ConcurrentQueue<string> sink) => _sink = sink;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) _sink.Enqueue(exception is null ? formatter(state, null) : $"{formatter(state, exception)} {exception}");
        }
    }

    private static FakeGitHubApi WritableApi()
    {
        const string branch = "aldt/bump-bc-28.2";
        return new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, "/repos/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{RepoA}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(RepoA))
            .On(HttpMethod.Get, $"/repos/{RepoA}/pulls", HttpStatusCode.OK, "[]")
            .On(HttpMethod.Get, $"/repos/{RepoA}/git/ref/heads/{branch}", HttpStatusCode.NotFound,
                "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{RepoA}/git/ref/heads/main", HttpStatusCode.OK,
                "{\"object\":{\"sha\":\"main-head\"}}")
            .On(HttpMethod.Get, $"/repos/{RepoA}/contents/app.json", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson("app.json", BehindManifest))
            .On(HttpMethod.Get, $"/repos/{RepoA}/git/commits/", HttpStatusCode.OK,
                "{\"sha\":\"parent\",\"tree\":{\"sha\":\"base-tree\"}}")
            .On(HttpMethod.Post, $"/repos/{RepoA}/git/blobs", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new-blob"))
            .On(HttpMethod.Post, $"/repos/{RepoA}/git/trees", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new-tree"))
            .On(HttpMethod.Post, $"/repos/{RepoA}/git/commits", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new-commit"))
            .On(HttpMethod.Post, $"/repos/{RepoA}/git/refs", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new-ref"))
            .On(HttpMethod.Post, $"/repos/{RepoA}/pulls", HttpStatusCode.Created,
                $"{{\"number\":77,\"html_url\":\"https://github.com/{RepoA}/pull/77\"}}");
    }

    /// <summary>Two live solutions on 28.2: one repository a wave behind, one up to date.</summary>
    private async Task SeedAsync()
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
        foreach (var (name, repo) in new[] { ("CRONUS A/S payments", RepoA), ("CRONUS A/S warehouse", RepoB) })
        {
            ctx.OeProjects.Add(new OeProject
            {
                OrganizationId = TestDb.DefaultOrgId,
                Name = name,
                DefaultArtifactCountry = "dk",
                CreatedByUserId = UserId,
                CreatedAt = now,
                UpdatedAt = now,
                Repositories =
                [
                    new OeProjectRepository
                    {
                        OrganizationId = TestDb.DefaultOrgId,
                        Provider = RepositoryProvider.GitHub,
                        Url = $"https://github.com/{repo}.git",
                        DisplayName = repo.Split('/')[^1],
                        AccessConfirmedAt = now,
                    },
                ],
            });
        }
        await ctx.SaveChangesAsync();

        foreach (var project in await ctx.OeProjects.ToListAsync())
        {
            ctx.OeProjectEnvironments.Add(new OeProjectEnvironment
            {
                OrganizationId = TestDb.DefaultOrgId,
                ProjectId = project.Id,
                Name = "Production",
                Type = "Production",
                Version = "28.2.45123.0",
                FetchedAt = now,
            });
        }
        ctx.GitHubRepositoryChecks.AddRange(
            new GitHubRepositoryCheck { OrganizationId = TestDb.DefaultOrgId, Repository = RepoA, Application = "27.0", CheckedAt = now },
            new GitHubRepositoryCheck { OrganizationId = TestDb.DefaultOrgId, Repository = RepoB, Application = "28.2", CheckedAt = now });
        await ctx.SaveChangesAsync();
        ctx.GitHubRepositoryDrift.Add(new GitHubRepositoryDrift
        {
            OrganizationId = TestDb.DefaultOrgId,
            Repository = RepoA,
            Path = "app.json",
            Field = "application",
            Current = "27.0.0.0",
            Proposed = "28.2.0.0",
            ReleaseId = release.Id,
            EnvironmentId = await ctx.OeProjectEnvironments.Where(e => e.Project!.Name == "CRONUS A/S payments").Select(e => e.Id).SingleAsync(),
            DetectedAt = now,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task ReadyAsync(bool link = true)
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

        if (!link) return;
        var linkApi = new FakeGitHubApi()
            .On(HttpMethod.Post, "login/oauth/access_token", HttpStatusCode.OK, FakeGitHubApi.TokenJson())
            .On(HttpMethod.Get, "/user", HttpStatusCode.OK, FakeGitHubApi.UserJson());
        await using var linkCtx = _db.NewContext();
        await _db.NewGitHubAccessService(linkCtx, _db.NewGitHubAppClient(linkCtx, linkApi)).LinkAsync("the-code");
    }
}
