using System.Net;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.Workers;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// The nightly drift pass (issue #1104): when it runs, and what a solution shows when
/// the person its update pull requests are opened as is gone.
/// </summary>
public sealed class DependencyDriftSchedulerTests : IDisposable
{
    private static readonly DateTime Tonight = new(2026, 10, 8, DependencyDriftScheduler.DefaultHourUtc, 10, 0, DateTimeKind.Utc);
    private readonly TestDb _db = new();
    private readonly DeferredRepositoryRechecks _deferred = new();

    /// <summary>The organisation's scan gate, this class's own: other classes act as the same organisation.</summary>
    private readonly KeyedGate<int> _gate = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Without_a_chosen_time_it_runs_once_inside_the_default_hour()
    {
        var today = DateOnly.FromDateTime(Tonight);
        var utc = TimeZoneInfo.Utc;
        DependencyDriftScheduler.DueRunDate(Tonight, null, utc, null).Should().Be(today);
        DependencyDriftScheduler.DueRunDate(Tonight, null, utc, Tonight.AddMinutes(-5)).Should().BeNull("it already ran tonight");
        DependencyDriftScheduler.DueRunDate(Tonight.AddHours(5), null, utc, null).Should().Be(today, "a late poll still runs it");
        DependencyDriftScheduler.DueRunDate(Tonight.Add(DependencyDriftScheduler.Window), null, utc, null).Should().BeNull("the window has passed");
        DependencyDriftScheduler.DueRunDate(Tonight.AddHours(-1), null, utc, null).Should().BeNull("it is not time yet");
        DependencyDriftScheduler.DueRunDate(Tonight.AddDays(1), null, utc, Tonight).Should().Be(today.AddDays(1));
    }

    [Fact]
    public void A_default_time_stays_in_utc_whatever_the_organisation_zone()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        DependencyDriftScheduler.DueRunDate(Tonight, null, zone, null).Should().Be(DateOnly.FromDateTime(Tonight));
    }

    [Fact]
    public void A_chosen_time_is_read_in_the_organisation_zone()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        var evening = new TimeOnly(20, 0);
        var date = DateOnly.FromDateTime(Tonight);
        // 20:00 in Copenhagen is 18:00 or 19:00 UTC depending on the season.
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(evening), zone);

        DependencyDriftScheduler.DueRunDate(startUtc.AddMinutes(-5), evening, zone, null).Should().BeNull();
        DependencyDriftScheduler.DueRunDate(startUtc.AddMinutes(5), evening, zone, null).Should().Be(date);
        DependencyDriftScheduler.DueRunDate(startUtc.AddMinutes(5), evening, zone, startUtc).Should().BeNull("it already ran today");
        DependencyDriftScheduler.DueRunDate(startUtc.Add(DependencyDriftScheduler.Window).AddMinutes(5), evening, zone, null)
            .Should().BeNull("the window has passed");
    }

    [Fact]
    public void A_time_the_clocks_skip_runs_once_they_have_moved_on()
    {
        // 02:30 does not exist in Copenhagen on the last Sunday of March.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        var springForward = new DateTime(2027, 3, 28, 1, 5, 0, DateTimeKind.Utc); // 03:05 local, just after the jump

        DependencyDriftScheduler.DueRunDate(springForward, new TimeOnly(2, 30), zone, null)
            .Should().Be(new DateOnly(2027, 3, 28));
    }

    [Fact]
    public void A_late_evening_time_keeps_its_window_past_midnight()
    {
        var late = new TimeOnly(23, 30);
        var date = DateOnly.FromDateTime(Tonight);
        var afterMidnight = date.AddDays(1).ToDateTime(new TimeOnly(0, 15), DateTimeKind.Utc);

        DependencyDriftScheduler.DueRunDate(afterMidnight, late, TimeZoneInfo.Utc, null).Should().Be(date);
        DependencyDriftScheduler.DueRunDate(afterMidnight, late, TimeZoneInfo.Utc, afterMidnight.AddMinutes(-40)).Should().BeNull();
    }

    [Fact]
    public void A_time_moved_later_after_the_days_pass_still_runs_at_the_new_time()
    {
        // The day's pass ran on the default time (or an earlier pick), then the admin chose
        // an afternoon time the same day: that time runs too, rather than waiting a day.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        var afternoon = new TimeOnly(13, 0);
        var date = DateOnly.FromDateTime(Tonight);
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(afternoon), zone);
        var ranOnDefault = Tonight;

        DependencyDriftScheduler.DueRunDate(startUtc.AddMinutes(5), afternoon, zone, ranOnDefault).Should().Be(date);
        DependencyDriftScheduler.DueRunDate(startUtc.AddMinutes(10), afternoon, zone, startUtc.AddMinutes(5))
            .Should().BeNull("it ran at the new time");
    }

    [Theory]
    [InlineData(UserStatus.Disabled)]
    [InlineData(null)]
    public async Task A_solution_whose_person_is_gone_says_so(UserStatus? ownerStatus)
    {
        var projectId = await SeedAsync(ownerStatus);

        (await NewScheduler().SweepAsync(CancellationToken.None)).Should().Be(0);

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == projectId)).AutoUpdatePullRequestsBlocked
            .Should().Be(DependencyDriftService.AutomaticNoOwnerMessage);
    }

    [Fact]
    public async Task A_disabled_person_pauses_everything_they_turned_on_with_their_name_on_it()
    {
        // With the organisation-wide pause wired in (#1990, part 2), the first solution
        // to find its person gone pauses the rest of theirs too, and says who.
        var projectId = await SeedAsync(UserStatus.Disabled);
        var ownerId = await OwnerIdAsync(projectId);
        int pipelineId;
        await using (var ctx = _db.NewContext())
        {
            ctx.Users.Add(new User
            {
                OrganizationId = TestDb.DefaultOrgId, Email = "admin@cronus.example", DisplayName = "Admin",
                PasswordHash = "x", Role = UserRole.Admin, Status = UserStatus.Active, CreatedAt = DateTime.UtcNow,
            });
            var pipeline = new OePipeline
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, Name = "main", Branch = "main",
                BuildOnPush = true, BuildOnPushByUserId = ownerId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            ctx.OePipelines.Add(pipeline);
            await ctx.SaveChangesAsync();
            pipelineId = pipeline.Id;
        }

        await NewScheduler(pauses: true).SweepAsync(CancellationToken.None);
        await NewScheduler(pauses: true).SweepAsync(CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == projectId)).AutoUpdatePullRequestsBlocked
            .Should().Be("Gone is no longer active in AL Workbench.");
        (await read.OePipelines.AsNoTracking().SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked
            .Should().Be("Gone is no longer active in AL Workbench.");
        (await read.UserNotifications.AsNoTracking().CountAsync()).Should().Be(1, "the second night is the same event");
    }

    [Fact]
    public async Task A_run_that_goes_through_clears_what_held_the_last_one_up()
    {
        var projectId = await SeedAsync(UserStatus.Active, blocked: "stale");
        _db.OrgContext.CurrentUserId = await OwnerIdAsync(projectId);

        await NewScheduler().SweepAsync(CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == projectId)).AutoUpdatePullRequestsBlocked
            .Should().BeNull("nothing was behind and nothing stopped the run");
    }

    [Fact]
    public async Task A_run_that_failed_unexpectedly_keeps_what_the_solution_said_before()
    {
        // No signed-in person reaches the service, which it refuses outright - a failure
        // for the log, not a reason to show on the solution or to clear the old one.
        var projectId = await SeedAsync(UserStatus.Active, blocked: "stale");
        _db.OrgContext.CurrentUserId = null;

        await NewScheduler().SweepAsync(CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == projectId)).AutoUpdatePullRequestsBlocked
            .Should().Be("stale");
    }

    [Fact]
    public async Task A_rate_limit_stops_the_organisations_pass_for_the_night_and_no_solution_says_it_is_stuck()
    {
        // The writes are the installation's, so the limit is too (#1990): the second
        // solution waits although somebody else turned its pull requests on.
        const string repoA = "cronus-dk/payment-import";
        const string repoB = "cronus-dk/warehouse-ext";
        var first = await SeedAsync(UserStatus.Active, blocked: "stale", repository: repoA);
        var ownerId = await OwnerIdAsync(first);
        int colleagueId;
        await using (var ctx = _db.NewContext())
        {
            var colleague = new User
            {
                OrganizationId = TestDb.DefaultOrgId,
                Email = "colleague@cronus.example",
                DisplayName = "Colleague",
                PasswordHash = "x",
                Role = UserRole.User,
                Status = UserStatus.Active,
                CreatedAt = DateTime.UtcNow,
            };
            ctx.Users.Add(colleague);
            await ctx.SaveChangesAsync();
            colleagueId = colleague.Id;
        }
        var second = await SeedSolutionAsync("CRONUS warehouse", repoB, colleagueId, blocked: "stale too");
        _db.OrgContext.CurrentUserId = ownerId;
        await ConnectGitHubAsync();

        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, "/installation/repositories", HttpStatusCode.OK,
                FakeGitHubApi.InstallationRepositoriesJson(repoA, repoB))
            .On(HttpMethod.Get, "/repos/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .LinkedAccountCan("write", repoA, repoB);
        foreach (var name in new[] { repoA, repoB })
        {
            api.On(HttpMethod.Get, $"/repos/{name}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(name))
                .On(HttpMethod.Get, $"/repos/{name}/git/trees/main", HttpStatusCode.OK,
                    "{\"sha\":\"tree\",\"truncated\":false,\"tree\":[{\"path\":\"app.json\",\"type\":\"blob\",\"sha\":\"b\"}]}")
                .On(HttpMethod.Get, $"/repos/{name}/contents/app.json", HttpStatusCode.OK,
                    FakeGitHubApi.FileContentsJson("app.json", BehindManifest))
                .On(HttpMethod.Get, $"/repos/{name}/pulls", HttpStatusCode.OK, "[]")
                .On(HttpMethod.Get, $"/repos/{name}/git/ref/heads/aldt/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
                .On(HttpMethod.Get, $"/repos/{name}/git/ref/heads/main", HttpStatusCode.OK, "{\"object\":{\"sha\":\"main-head\"}}")
                .On(HttpMethod.Post, $"/repos/{name}/git/blobs", HttpStatusCode.Forbidden,
                    "{\"message\":\"You have exceeded a secondary rate limit.\"}");
        }

        (await NewScheduler(api).SweepAsync(CancellationToken.None)).Should().Be(0);

        api.Calls.Should().Contain(c => c.StartsWith("POST") && c.Contains($"/repos/{repoA}/git/blobs"));
        api.Calls.Should().NotContain(c => c.Contains($"/repos/{repoB}/pulls") && c.Contains("bump-bc"),
            "the organisation's other solution waits for the next night");
        api.Calls.Should().NotContain(c => c.Contains($"/repos/{repoB}/collaborators/"));
        await using var read = _db.NewContext();
        var blocked = await read.OeProjects.AsNoTracking()
            .Where(p => p.Id == first || p.Id == second)
            .ToDictionaryAsync(p => p.Id, p => p.AutoUpdatePullRequestsBlocked);
        blocked[first].Should().Be("stale");
        blocked[second].Should().Be("stale too");
    }

    [Fact]
    public async Task A_night_GitHub_cannot_be_asked_about_the_person_changes_nothing_the_solution_says()
    {
        const string repo = "cronus-dk/payment-import";
        var projectId = await SeedAsync(UserStatus.Active, blocked: "stale", repository: repo);
        _db.OrgContext.CurrentUserId = await OwnerIdAsync(projectId);
        await ConnectGitHubAsync();
        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, "/installation/repositories", HttpStatusCode.OK,
                FakeGitHubApi.InstallationRepositoriesJson(repo))
            .On(HttpMethod.Get, "/repos/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{repo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(repo))
            .On(HttpMethod.Get, $"/repos/{repo}/git/trees/main", HttpStatusCode.OK,
                "{\"sha\":\"tree\",\"truncated\":false,\"tree\":[{\"path\":\"app.json\",\"type\":\"blob\",\"sha\":\"b\"}]}")
            .On(HttpMethod.Get, $"/repos/{repo}/contents/app.json", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson("app.json", BehindManifest))
            .On(HttpMethod.Get, $"/repos/{repo}/pulls", HttpStatusCode.OK, "[]")
            .On(HttpMethod.Get, "/user/4711", FakeGitHubApi.Unreachable);

        (await NewScheduler(api).SweepAsync(CancellationToken.None)).Should().Be(0);

        api.Calls.Should().Contain(c => c.EndsWith("/user/4711"), "the person's access was asked about");
        api.Calls.Should().NotContain(c => !c.StartsWith("GET") && c.Contains("/repos/"));
        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == projectId)).AutoUpdatePullRequestsBlocked
            .Should().Be("stale", "no answer is neither a reason to pause nor proof the old reason has gone");
    }

    /// <summary>
    /// The pause for lost access is not a latch: the night GitHub says the person can
    /// write again, the pull request is opened and the solution stops saying it is stuck.
    /// </summary>
    [Fact]
    public async Task A_pause_for_lost_access_clears_the_night_the_person_can_write_again()
    {
        const string repo = "cronus-dk/payment-import";
        var projectId = await SeedAsync(
            UserStatus.Active, blocked: DependencyDriftService.AutomaticNoGitHubAccessMessage, repository: repo);
        _db.OrgContext.CurrentUserId = await OwnerIdAsync(projectId);
        await ConnectGitHubAsync();
        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, "/installation/repositories", HttpStatusCode.OK,
                FakeGitHubApi.InstallationRepositoriesJson(repo))
            .On(HttpMethod.Get, "/repos/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{repo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(repo))
            .On(HttpMethod.Get, $"/repos/{repo}/git/trees/main", HttpStatusCode.OK,
                "{\"sha\":\"tree\",\"truncated\":false,\"tree\":[{\"path\":\"app.json\",\"type\":\"blob\",\"sha\":\"b\"}]}")
            .On(HttpMethod.Get, $"/repos/{repo}/contents/app.json", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson("app.json", BehindManifest))
            .On(HttpMethod.Get, $"/repos/{repo}/pulls", HttpStatusCode.OK, "[]")
            .On(HttpMethod.Get, $"/repos/{repo}/git/ref/heads/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{repo}/git/ref/heads/main", HttpStatusCode.OK, "{\"object\":{\"sha\":\"main-head\"}}")
            .On(HttpMethod.Get, $"/repos/{repo}/git/commits/", HttpStatusCode.OK, "{\"sha\":\"parent\",\"tree\":{\"sha\":\"base-tree\"}}")
            .On(HttpMethod.Post, $"/repos/{repo}/git/", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new"))
            .On(HttpMethod.Post, $"/repos/{repo}/pulls", HttpStatusCode.Created,
                $"{{\"number\":12,\"html_url\":\"https://github.com/{repo}/pull/12\"}}")
            .LinkedAccountCan("write", repo);

        (await NewScheduler(api).SweepAsync(CancellationToken.None)).Should().Be(1);

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == projectId)).AutoUpdatePullRequestsBlocked
            .Should().BeNull("the person can write again, so nothing is left to say");
    }

    [Fact]
    public async Task The_nightly_pass_clears_a_workspace_files_pull_request_that_was_merged_since_the_last_check()
    {
        // No release, so only the workspace files part of the pass has anything to do.
        const string repo = "cronus-dk/payment-import";
        await SeedSolutionAsync("CRONUS A/S", repo, ownerId: null, blocked: null);
        await ConnectGitHubAsync(link: false);
        var yesterday = DateTime.UtcNow.AddDays(-1);
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
            {
                OrganizationId = TestDb.DefaultOrgId,
                Repository = repo,
                MissingPaths = [".gitignore"],
                PullRequestNumber = 31,
                PullRequestUrl = $"https://github.com/{repo}/pull/31",
                CheckedAt = yesterday,
            });
            await ctx.SaveChangesAsync();
        }

        // The pull request was merged: none is open, and nothing is missing any more.
        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, "/installation/repositories", HttpStatusCode.OK,
                FakeGitHubApi.InstallationRepositoriesJson(repo))
            .On(HttpMethod.Get, $"/repos/{repo}/contents/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{repo}/pulls", HttpStatusCode.OK, "[]")
            .On(HttpMethod.Get, $"/repos/{repo}/git/ref/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");

        await NewScheduler(api).SweepAsync(CancellationToken.None);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.PullRequestNumber.Should().BeNull("the pull request is no longer open");
        check.MissingPaths.Should().BeEmpty();
        check.CheckedAt.Should().BeAfter(yesterday);
    }

    [Theory]
    [InlineData(-5, true)]
    [InlineData(120, false)]
    public async Task An_organisation_is_checked_at_the_time_it_chose(int minutesFromNow, bool checks)
    {
        const string repo = "cronus-dk/payment-import";
        await SeedSolutionAsync("CRONUS A/S", repo, ownerId: null, blocked: null);
        await ConnectGitHubAsync(link: false);
        var yesterday = DateTime.UtcNow.AddDays(-1);
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
            {
                OrganizationId = TestDb.DefaultOrgId,
                Repository = repo,
                MissingPaths = [".gitignore"],
                CheckedAt = yesterday,
            });
            await ctx.SaveChangesAsync();
            // Only this organisation is visited: the fixture reads every organisation's
            // rows as this one's, so another organisation on the default time would
            // check these repositories whenever that time is near.
            await ctx.Organizations.Where(o => o.Id != TestDb.DefaultOrgId)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.IsPending, true));
            // No display time zone, so the time is UTC.
            await ctx.OrganizationSettings.ExecuteUpdateAsync(s => s.SetProperty(
                o => o.RepositoryCheckTime, TimeOnly.FromDateTime(DateTime.UtcNow.AddMinutes(minutesFromNow))));
        }
        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, "/installation/repositories", HttpStatusCode.OK,
                FakeGitHubApi.InstallationRepositoriesJson(repo))
            .On(HttpMethod.Get, $"/repos/{repo}/contents/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{repo}/pulls", HttpStatusCode.OK, "[]")
            .On(HttpMethod.Get, $"/repos/{repo}/git/ref/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
        var scheduler = NewScheduler(api);

        await scheduler.RunTickAsync(CancellationToken.None);

        await using (var read = _db.NewContext())
        {
            var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
            (check.CheckedAt > yesterday.AddMinutes(1)).Should().Be(checks);
        }
        if (!checks) return;

        // Once a day: the next poll inside the same window leaves it alone.
        var calls = api.Calls.Count;
        await scheduler.RunTickAsync(CancellationToken.None);
        api.Calls.Count.Should().Be(calls);
    }

    [Fact]
    public async Task A_repository_left_for_later_is_read_once_its_organisations_check_has_finished()
    {
        // A workbench pull request closed while the organisation was being checked (#1942):
        // the webhook worker marked it closed and parked the read rather than wait.
        const string repo = "cronus-dk/payment-import";
        await SeedSolutionAsync("CRONUS A/S", repo, ownerId: null, blocked: null);
        await ConnectGitHubAsync(link: false);
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
            {
                OrganizationId = TestDb.DefaultOrgId,
                Repository = repo,
                MissingPaths = [".gitignore"],
                CheckedAt = DateTime.UtcNow.AddDays(-1),
            });
            await ctx.SaveChangesAsync();
        }
        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, $"/repos/{repo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(repo))
            .On(HttpMethod.Get, $"/repos/{repo}/contents/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{repo}/pulls", HttpStatusCode.OK, "[]")
            .On(HttpMethod.Get, $"/repos/{repo}/git/ref/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
        var scheduler = NewScheduler(api);
        _deferred.Add(ALDevToolbox.Services.AmbientOrganizationScope.OrganizationIdentity.ForOrganization(TestDb.DefaultOrgId, isSystem: false), repo);

        using (await _gate.EnterAsync(TestDb.DefaultOrgId))
        {
            await scheduler.CheckDeferredRepositoriesAsync(CancellationToken.None);
            _deferred.Count.Should().Be(1, "the check that is running still holds the organisation");
            api.Calls.Should().BeEmpty();
        }

        await scheduler.CheckDeferredRepositoriesAsync(CancellationToken.None);

        _deferred.Count.Should().Be(0);
        await using var read = _db.NewContext();
        (await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync()).MissingPaths
            .Should().BeEmpty("the repository was read again");
    }

    [Fact]
    public void A_repository_parked_again_while_it_is_being_read_stays_parked()
    {
        var identity = ALDevToolbox.Services.AmbientOrganizationScope.OrganizationIdentity.ForOrganization(TestDb.DefaultOrgId, isSystem: false);
        _deferred.Add(identity, "cronus-dk/payment-import");
        var reading = _deferred.Snapshot().Single();
        _deferred.Add(identity, "CRONUS-DK/payment-import");

        _deferred.Remove(reading);

        _deferred.Count.Should().Be(1, "the second close may have come after the read");
    }

    private const long InstallationId = 42;

    /// <summary>A manifest a wave behind the 28.2 production environment the solutions run.</summary>
    private const string BehindManifest = """
        {"id":"1c0ffee0-0000-4000-8000-000000000001","name":"Payment Import","publisher":"CRONUS",
         "version":"1.0.0.0","application":"27.0.0.0","platform":"27.0.0.0"}
        """;

    private async Task<int> OwnerIdAsync(int projectId)
    {
        await using var ctx = _db.NewContext();
        return (await ctx.OeProjects.AsNoTracking().SingleAsync(p => p.Id == projectId)).AutoUpdatePullRequestsByUserId!.Value;
    }

    /// <summary>GitHub set up on the server, the organisation connected, and the person in scope linked.</summary>
    private async Task ConnectGitHubAsync(bool link = true)
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new ALDevToolbox.Services.Operations.GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
        await using (var ctx = _db.NewContext())
        {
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
        if (!link) return;
        var oauth = new FakeGitHubApi()
            .On(HttpMethod.Post, "login/oauth/access_token", HttpStatusCode.OK, FakeGitHubApi.TokenJson())
            .On(HttpMethod.Get, "/user", HttpStatusCode.OK, FakeGitHubApi.UserJson());
        await using var linkCtx = _db.NewContext();
        await _db.NewGitHubAccessService(linkCtx, _db.NewGitHubAppClient(linkCtx, oauth)).LinkAsync("the-code");
    }

    /// <summary>A second solution with automatic update pull requests on, live on 28.2, opened as <paramref name="ownerId"/>.</summary>
    private async Task<int> SeedSolutionAsync(string name, string repository, int? ownerId, string? blocked)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = name,
            DefaultArtifactCountry = "dk",
            AutoUpdatePullRequests = true,
            AutoUpdatePullRequestsByUserId = ownerId,
            AutoUpdatePullRequestsBlocked = blocked,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Repositories =
            [
                new OeProjectRepository
                {
                    OrganizationId = TestDb.DefaultOrgId,
                    Provider = ALDevToolbox.Domain.ValueObjects.RepositoryProvider.GitHub,
                    Url = $"https://github.com/{repository}",
                    DisplayName = repository.Split('/')[^1],
                    AccessConfirmedAt = DateTime.UtcNow,
                },
            ],
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        ctx.OeProjectEnvironments.Add(new OeProjectEnvironment
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = project.Id,
            Name = "Production",
            Type = "Production",
            Version = "28.2.45123.0",
            FetchedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        return project.Id;
    }

    /// <summary>A shipped release to scan against, and a solution with automatic update pull requests on.</summary>
    private async Task<int> SeedAsync(UserStatus? ownerStatus, string? blocked = null, string? repository = null)
    {
        await using var ctx = _db.NewContext();
        int? ownerId = null;
        if (ownerStatus is { } status)
        {
            var owner = new User
            {
                OrganizationId = TestDb.DefaultOrgId,
                Email = "gone@cronus.example",
                DisplayName = "Gone",
                PasswordHash = "x",
                Role = UserRole.User,
                Status = status,
                CreatedAt = DateTime.UtcNow,
            };
            ctx.Users.Add(owner);
            await ctx.SaveChangesAsync();
            ownerId = owner.Id;
        }
        ctx.OeReleases.Add(new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = "Business Central 28.2 (DK)",
            Kind = "first_party",
            Status = "ready",
            BcVersion = "28.2.50931.51727",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        return await SeedSolutionAsync("CRONUS A/S", repository ?? "cronus-dk/payment-import", ownerId, blocked);
    }

    /// <summary>
    /// The scheduler over a provider that hands out the fixture's drift service, talking
    /// to <paramref name="api"/> - by default a GitHub that answers nothing.
    /// </summary>
    /// <param name="pauses">Also registers the organisation-wide pause (#1990, part 2), as the app does.</param>
    private DependencyDriftScheduler NewScheduler(FakeGitHubApi? api = null, bool pauses = false)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        if (pauses)
        {
            services.AddScoped(sp =>
            {
                var ctx = sp.GetRequiredService<AppDbContext>();
                var notifications = new ALDevToolbox.Services.Notifications.NotificationService(
                    ctx, _db.NewContextFactory(),
                    new ALDevToolbox.Services.Notifications.NotificationPreferenceService(
                        ctx, _db.OrgContext, TimeProvider.System,
                        NullLogger<ALDevToolbox.Services.Notifications.NotificationPreferenceService>.Instance),
                    new CapturingEmailService(),
                    new ALDevToolbox.Services.Email.EmailRenderer(sp, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance),
                    new ALDevToolbox.Endpoints.PublicOrigin(null), _db.OrgContext, TimeProvider.System,
                    NullLogger<ALDevToolbox.Services.Notifications.NotificationService>.Instance);
                return new AutomationPauseService(
                    ctx,
                    new ALDevToolbox.Services.Notifications.AutomationPauseNotifier(
                        ctx, notifications, NullLogger<ALDevToolbox.Services.Notifications.AutomationPauseNotifier>.Instance),
                    NullLogger<AutomationPauseService>.Instance);
            });
        }
        services.AddScoped(sp =>
        {
            var ctx = sp.GetRequiredService<AppDbContext>();
            var client = _db.NewGitHubAppClient(ctx, api ?? new FakeGitHubApi());
            var drift = _db.NewDependencyDriftService(ctx, client, _db.NewGitHubAccessService(ctx, client));
            drift.PauseAsync = (_, _) => Task.CompletedTask;
            return drift;
        });
        services.AddScoped(sp =>
        {
            var ctx = sp.GetRequiredService<AppDbContext>();
            var client = _db.NewGitHubAppClient(ctx, api ?? new FakeGitHubApi());
            var access = _db.NewGitHubAccessService(ctx, client);
            return new RepositoryFilesService(
                ctx,
                client,
                _db.NewGitHubConnectionService(ctx, access),
                sp.GetRequiredService<DependencyDriftService>(),
                new ALDevToolbox.Services.Generation.WorkspaceConfigService(ctx),
                _db.NewGenerationService(ctx),
                _db.OrgContext,
                TimeProvider.System,
                sp.GetRequiredService<DeferredRepositoryRechecks>(),
                NullLogger<RepositoryFilesService>.Instance)
            {
                ScanGate = _gate,
            };
        });
        services.AddSingleton(_deferred);
        return new DependencyDriftScheduler(
            services.BuildServiceProvider(),
            TimeProvider.System,
            NullLogger<DependencyDriftScheduler>.Instance,
            new WorkerHeartbeatRegistry());
    }
}
