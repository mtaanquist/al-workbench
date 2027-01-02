using System.Net;
using System.Security.Cryptography;
using ALDevToolbox.Data;
using ALDevToolbox.Endpoints;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Services.Organizations;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// The routing half of the compile gate (issue #627): turning an installation id
/// GitHub sent us back into the organisation that connected it, without a single
/// cross-tenant read.
///
/// <para>This is the piece the fence question in <c>CLAUDE.md</c> is about. One
/// <c>IgnoreQueryFilters()</c> would answer it in a query, and it would sit in
/// code an anonymous inbound request reaches. Instead the worker walks
/// <c>organizations</c> - which carries no tenant filter - and asks each
/// organisation, under its own filter and its own ambient scope, what it
/// connected. These tests pin that the walk finds the right organisation, and
/// only that one.</para>
/// </summary>
public sealed class GitHubPullRequestBuildWorkerTests : IDisposable
{
    private const long ConnectedInstallation = 42;

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task The_organisation_that_connected_the_installation_is_the_one_found()
    {
        await ConfigureDeploymentAsync();
        var otherOrgId = await SeedOrganizationAsync("Other");
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await ConnectAsync(otherOrgId, 99, "someone-else");

        var worker = NewWorker();

        var resolved = await worker.ResolveOrganizationAsync(ConnectedInstallation, CancellationToken.None);

        resolved.Should().NotBeNull();
        resolved!.Value.Identity.OrganizationId.Should().Be(TestDb.DefaultOrgId);
        resolved.Value.Identity.IsSystemOrganization.Should().BeFalse("an ordinary tenant is not the system org");
        resolved.Value.OrgLogin.Should().Be("cronus-dk");
    }

    [Fact]
    public async Task An_installation_nobody_connected_resolves_to_nothing()
    {
        // Ordinary rather than alarming: an app can be installed on a GitHub
        // organisation that no workbench organisation has connected, and a
        // disconnected one keeps its webhook until the installation is removed.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");

        var resolved = await NewWorker().ResolveOrganizationAsync(4242, CancellationToken.None);

        resolved.Should().BeNull();
    }

    [Fact]
    public async Task With_no_organisation_connected_at_all_nothing_resolves()
    {
        await ConfigureDeploymentAsync();

        var resolved = await NewWorker().ResolveOrganizationAsync(ConnectedInstallation, CancellationToken.None);

        resolved.Should().BeNull();
    }

    [Fact]
    public async Task The_resolved_identity_carries_the_organisations_own_system_flag()
    {
        // The flag decides how storage-quota and template-import rules treat the
        // organisation, so scheduled work has to see the same value an interactive
        // request would.
        // Together with the tenant case above, which expects false: a flag the
        // walk hard-coded either way would fail one of the two.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.SystemOrgId, ConnectedInstallation, "cronus-dk");

        var resolved = await NewWorker().ResolveOrganizationAsync(ConnectedInstallation, CancellationToken.None);

        resolved!.Value.Identity.OrganizationId.Should().Be(TestDb.SystemOrgId);
        resolved.Value.Identity.IsSystemOrganization.Should().BeTrue();
        resolved.Value.Identity.IsSiteAdmin.Should().BeFalse("background work acts for an organisation, never as a site admin");
        resolved.Value.Identity.UserId.Should().BeNull("a webhook build has no user behind it");
    }

    [Fact]
    public async Task A_pending_organisation_is_not_asked()
    {
        // Pending organisations are signup rows nobody has approved; the sweeps
        // skip them and so does this.
        await ConfigureDeploymentAsync();
        var pendingId = await SeedOrganizationAsync("Pending", isPending: true);
        await ConnectAsync(pendingId, ConnectedInstallation, "cronus-dk");

        var resolved = await NewWorker().ResolveOrganizationAsync(ConnectedInstallation, CancellationToken.None);

        resolved.Should().BeNull();
    }

    [Fact]
    public async Task A_delivery_that_arrives_during_a_restore_is_held_until_the_site_reopens()
    {
        // The webhook route stays open through maintenance on purpose - GitHub
        // disables a hook whose deliveries keep failing - so the worker is what
        // has to keep the build off a database being rewritten under it. It holds
        // the delivery itself rather than putting it back on a queue the endpoint
        // may have filled meanwhile, where it was dropped after GitHub had been
        // told 202 (#1599).
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");

        var queue = new GitHubWebhookQueue();
        var maintenance = new MaintenanceModeState();
        maintenance.Enter("Restoring a backup");
        var worker = NewWorker(queue, maintenance);

        var run = worker.RunOneAsync(NewJob(), TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        run.IsCompleted.Should().BeFalse("the delivery waits while the site is closed");
        maintenance.ActiveJobs.Should().Be(0, "a held delivery does not keep a restore waiting");
        queue.Reader.TryRead(out _).Should().BeFalse("it is not put back on the queue");

        maintenance.Exit();
        await run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        maintenance.ActiveJobs.Should().Be(0, "the count it took to run is released");
    }

    // --- Member forks (#627) -----------------------------------------------

    [Fact]
    public async Task A_member_fork_is_built_when_GitHub_confirms_the_membership()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(HttpStatusCode.NoContent);
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(isMemberFork: true), CancellationToken.None);

        api.Calls.Should().Contain(c => c.Contains("/orgs/cronus-dk/members/erik"),
            "the delivery's author_association is re-checked at build time, not trusted");
        api.Calls.Should().Contain(c => c.Contains("/check-runs"), "the pull request gets an answer");
        builds.Reader.TryRead(out var queued).Should().BeTrue("a confirmed member's fork builds like any branch");
        queued!.Source.Should().BeOfType<ReleaseImportSource.PullRequestBuild>()
            .Which.ForkAuthor.Should().Be("erik", "the check run says where the code came from");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(FakeGitHubApi.Unreachable)]
    public async Task A_fork_whose_author_GitHub_does_not_confirm_is_dropped_without_a_check_run(HttpStatusCode membership)
    {
        // 404 is "not a member", 302 is "you are not in this organisation
        // either", and no answer at all is not a yes. All three refuse, and none
        // of them opens a check run - there is nothing to leave spinning on a
        // pull request the workbench will say nothing about.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(membership);
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(isMemberFork: true), CancellationToken.None);

        api.Calls.Should().NotContain(c => c.Contains("/check-runs"));
        builds.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_pull_request_from_the_repository_itself_never_asks_about_membership()
    {
        // The membership call costs a request on the organisation's rate limit
        // and answers a question a branch pull request does not raise.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(HttpStatusCode.NoContent);
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        api.Calls.Should().NotContain(c => c.Contains("/members/"));
        builds.Reader.TryRead(out var queued).Should().BeTrue();
        queued!.Source.Should().BeOfType<ReleaseImportSource.PullRequestBuild>()
            .Which.ForkAuthor.Should().BeNull("a branch of the repository is not anybody's fork");
    }

    // --- Re-run on GitHub ----------------------------------------------------------

    private const string RerunSha = "abc1234abc1234abc1234abc1234abc1234abc12";

    private static GitHubRerunRequestJob RerunJob(long appId = 123456) => new(
        ConnectedInstallation, "cronus-dk/customer-app", "https://github.com/cronus-dk/customer-app.git",
        "delivery-rerun", appId, RerunSha, [7]);

    /// <summary>Pull request 7 as GitHub's REST API answers it, with its head at <paramref name="headSha"/>.</summary>
    private static string PullRequestJson(string headSha = RerunSha, string state = "open") => $$"""
        {
          "number": 7,
          "state": "{{state}}",
          "updated_at": "2026-10-07T09:00:00Z",
          "user": { "login": "erik" },
          "author_association": "MEMBER",
          "head": { "sha": "{{headSha}}", "ref": "feature/vat", "repo": { "full_name": "cronus-dk/customer-app", "owner": { "login": "cronus-dk" } } },
          "base": {
            "ref": "main",
            "repo": { "full_name": "cronus-dk/customer-app", "clone_url": "https://github.com/cronus-dk/customer-app.git", "default_branch": "main" }
          }
        }
        """;

    [Fact]
    public async Task A_re_run_pressed_on_GitHub_builds_the_pull_request_again()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls/7", HttpStatusCode.OK, PullRequestJson());
        var builds = new ProjectBuildQueue();
        var queue = new GitHubWebhookQueue();
        var key = NewJob().Key;
        using var stuck = new CancellationTokenSource();
        queue.Announce(key, RerunSha);
        queue.BeginBuild(key, stuck);

        await NewWorker(queue: queue, api: api, builds: builds).RunOneAsync(RerunJob(), CancellationToken.None);

        stuck.IsCancellationRequested.Should().BeTrue("the build still running for this commit is the one that got stuck");
        api.Calls.Should().Contain(c => c.EndsWith("/check-runs"), "the pull request gets a fresh check");
        builds.Reader.TryRead(out var queued).Should().BeTrue();
        queued!.Source.Should().BeOfType<ReleaseImportSource.PullRequestBuild>()
            .Which.HeadSha.Should().Be(RerunSha);
    }

    [Fact]
    public async Task A_re_run_on_a_commit_the_pull_request_has_moved_past_builds_nothing()
    {
        // The newer commit has its own check; building the old one would answer a question nobody is asking.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls/7", HttpStatusCode.OK,
                PullRequestJson(headSha: "def5678def5678def5678def5678def5678def56"));
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(RerunJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse();
        api.Calls.Should().NotContain(c => c.EndsWith("/check-runs"));
    }

    [Fact]
    public async Task A_re_run_of_another_apps_check_is_ignored()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls/7", HttpStatusCode.OK, PullRequestJson());
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(RerunJob(appId: 999), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse();
        api.Calls.Should().NotContain(c => c.Contains("/pulls/7"), "nothing is read for a check that is not ours");
    }

    [Fact]
    public async Task A_re_run_on_a_closed_pull_request_builds_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls/7", HttpStatusCode.OK, PullRequestJson(state: "closed"));
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(RerunJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse();
    }

    // --- Pull requests that are not built --------------------------------------

    [Fact]
    public async Task A_pull_request_into_a_branch_the_organisation_does_not_build_gets_a_neutral_check_and_no_build()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SetPullRequestBuildsAsync(Domain.ValueObjects.PullRequestBuildBranches.DefaultBranch);
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(new HttpMethod("PATCH"), "/repos/cronus-dk/customer-app/check-runs/555", HttpStatusCode.OK, "{}");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds)
            .RunOneAsync(NewJob() with { BaseRef = "test", DefaultBranch = "main" }, CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse();
        api.Bodies.Should().Contain(b => b.Call.Contains("/check-runs/555") && b.Body.Contains("\"neutral\""),
            "a ruleset that requires the check must not wait for it forever");
        api.Calls.Should().NotContain(c => c.Contains("/files"), "the branch is answered without asking GitHub");
    }

    [Fact]
    public async Task A_build_that_could_not_be_started_ends_its_check_as_cancelled()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging("app/src/Vat.al");
        var builds = new ProjectBuildQueue();

        // A branch name longer than the build row takes: the run is open by the time saving the build fails.
        await NewWorker(api: api, builds: builds)
            .RunOneAsync(NewJob() with { HeadRef = new string('x', 300) }, CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse();
        var patch = System.Text.Json.JsonDocument.Parse(
            api.Bodies.Single(b => b.Call.StartsWith("PATCH") && b.Call.Contains("/check-runs/555")).Body).RootElement;
        patch.GetProperty("conclusion").GetString().Should().Be("cancelled",
            "neutral would pass a required check for a pull request nobody compiled (#1971)");
        patch.GetProperty("output").GetProperty("summary").GetString()
            .Should().StartWith("AL Workbench could not start this build.").And.Contain("press Re-run on this check");
    }

    [Fact]
    public async Task A_pull_request_that_fails_a_check_gets_a_failed_check_and_no_build()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.PullRequestRules.Add(new PullRequestRule
            {
                OrganizationId = TestDb.DefaultOrgId, Kind = Domain.ValueObjects.PullRequestRuleKind.NoCommitsFromBranch,
                BaseBranch = "main", OtherBranch = "test", CreatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        const string testSide = """{"ahead_by":1,"commits":[{"sha":"t1","commit":{"message":"Fix on test"},"parents":[{"sha":"m1"}]}]}""";
        const string headSide = """{"ahead_by":2,"commits":[{"sha":"t1","commit":{"message":"Fix on test"},"parents":[{"sha":"m1"}]},{"sha":"abc1234","commit":{"message":"Mine"},"parents":[{"sha":"t1"}]}]}""";
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/compare/m9...t1", HttpStatusCode.OK, testSide)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/git/ref/heads/test", HttpStatusCode.OK, """{"object":{"sha":"t1"}}""")
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/git/ref/heads/main", HttpStatusCode.OK, """{"object":{"sha":"m9"}}""")
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/compare/m9...abc1234", HttpStatusCode.OK, headSide)
            .On(new HttpMethod("PATCH"), "/repos/cronus-dk/customer-app/check-runs/555", HttpStatusCode.OK, "{}");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse("merging it would take test's work into main");
        api.Bodies.Should().Contain(b => b.Call.Contains("/check-runs/555") && b.Body.Contains("\"failure\"")
            && b.Body.Contains("Contains commits from test"));
    }

    [Fact]
    public async Task A_pull_request_that_passes_the_checks_is_built()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.PullRequestRules.Add(new PullRequestRule
            {
                OrganizationId = TestDb.DefaultOrgId, Kind = Domain.ValueObjects.PullRequestRuleKind.NoCommitsFromBranch,
                BaseBranch = "main", OtherBranch = "test", CreatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/git/ref/heads/test", HttpStatusCode.OK, """{"object":{"sha":"m1"}}""")
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/git/ref/heads/main", HttpStatusCode.OK, """{"object":{"sha":"m9"}}""")
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/compare/m9...m1", HttpStatusCode.OK, """{"ahead_by":0,"commits":[]}""");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_pull_request_into_a_listed_branch_is_built()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SetPullRequestBuildsAsync(Domain.ValueObjects.PullRequestBuildBranches.Listed, "main", "test");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: ApiAnswering(HttpStatusCode.NoContent), builds: builds)
            .RunOneAsync(NewJob() with { BaseRef = "test", DefaultBranch = "main" }, CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_pull_request_that_changes_no_extension_passes_without_a_build()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging(".vscode/settings.json", "CRONUS.code-workspace", ".github/workflows/refresh-test.yml");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse("the extensions are the same as on the branch it goes into");
        api.Bodies.Should().Contain(b => b.Call.Contains("/check-runs/555") && b.Body.Contains("\"success\"")
            && b.Body.Contains("No extension changes"));
    }

    [Fact]
    public async Task A_pull_request_that_changes_an_extension_is_built()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging("CRONUS.code-workspace", "app/src/Vat.Codeunit.al");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeTrue();
        api.Calls.Should().NotContain(c => c.Contains("/check-runs/555"), "the build completes its own check run");
    }

    [Fact]
    public async Task A_pull_request_whose_files_GitHub_cannot_list_is_built()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls/7/files", HttpStatusCode.InternalServerError, "{}");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeTrue("building one too many is cheaper than leaving one unbuilt");
    }

    [Fact]
    public async Task A_pull_request_whose_tree_has_no_app_json_is_built()
    {
        // A missing tree reads as an empty one; neither proves nothing compiled changed.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging("CRONUS.code-workspace")
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/git/trees/abc1234", HttpStatusCode.NotFound, "{}");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_workbench_pull_request_that_needs_no_build_is_left_to_the_merge_sweep()
    {
        // Merged seconds after the delivery, the repository's own workflows might not
        // have registered their checks yet; the sweep asks again minutes later.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await using (var ctx = _db.NewContext())
        {
            await ctx.OrganizationSettings.IgnoreQueryFilters() // Test setup: pinned to the fixture's own org.
                .Where(s => s.OrganizationId == TestDb.DefaultOrgId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.AutoMergeWorkspaceFiles, true));
        }
        var api = ApiChanging("CRONUS.code-workspace");

        await NewWorker(api: api).RunOneAsync(NewJob(), CancellationToken.None);

        api.Calls.Should().NotContain(c => c.Contains("/merge"));
    }

    [Fact]
    public async Task A_delivery_that_names_an_old_base_is_judged_by_the_current_one()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SetPullRequestBuildsAsync(Domain.ValueObjects.PullRequestBuildBranches.DefaultBranch);
        var api = ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls/7", HttpStatusCode.OK,
                """{"state":"open","head":{"sha":"abc1234"},"base":{"ref":"test"}}""")
            .On(new HttpMethod("PATCH"), "/repos/cronus-dk/customer-app/check-runs/555", HttpStatusCode.OK, "{}");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds)
            .RunOneAsync(NewJob() with { BaseRef = "main", DefaultBranch = "main" }, CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse("the pull request has since been moved onto test");
        api.Bodies.Should().Contain(b => b.Call.Contains("/check-runs/555") && b.Body.Contains("\"neutral\""));
    }

    [Fact]
    public async Task A_pull_request_moved_onto_another_branch_is_not_built_again()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var builds = new ProjectBuildQueue();
        var worker = NewWorker(api: ApiAnswering(HttpStatusCode.NoContent), builds: builds);

        await worker.RunOneAsync(NewJob(), CancellationToken.None);
        builds.Reader.TryRead(out _).Should().BeTrue();
        await worker.RunOneAsync(NewJob() with { BaseRef = "release", IsRetarget = true }, CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse("a build compiles the head, which did not move");
    }

    [Fact]
    public async Task A_pass_that_could_not_be_reported_is_built_instead()
    {
        // Without a check the required one would wait for the next push; the build gives it one.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging("CRONUS.code-workspace")
            .On(new HttpMethod("PATCH"), "/repos/cronus-dk/customer-app/check-runs/555", HttpStatusCode.InternalServerError, "{}");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_pull_request_whose_tree_GitHub_truncated_is_built()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging("CRONUS.code-workspace")
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/git/trees/abc1234", HttpStatusCode.OK,
                """{"sha":"abc1234","truncated":true,"tree":[{"path":"app/app.json","type":"blob","sha":"b1"}]}""");
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeTrue("the extension list may be incomplete");
    }

    // --- Branch watching: replayed push and merged-PR deliveries (#963) -----

    [Fact]
    public async Task A_push_to_a_tracked_repository_stores_the_branch_head()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var builds = new ProjectBuildQueue();

        await NewWorker(builds: builds).RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(commitCount: 3)), CancellationToken.None);

        var head = (await HeadsAsync()).Should().ContainSingle().Subject;
        head.Branch.Should().Be("main");
        head.HeadSha.Should().Be(GitHubWebhookPayloads.After);
        head.PusherLogin.Should().Be("erik");
        head.CommitCount.Should().Be(3);
        head.Forced.Should().BeFalse();
        head.IsDefaultBranch.Should().BeTrue();
        head.DeletedAt.Should().BeNull();
        head.PushedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_790_000_000).UtcDateTime);
        head.OrganizationId.Should().Be(TestDb.DefaultOrgId);
        var commits = GitHubBranchActivityService.ReadCommits(head.CommitsJson);
        commits.Select(c => c.Sha).Should().Equal(
            GitHubWebhookPayloads.Sha(1), GitHubWebhookPayloads.Sha(2), GitHubWebhookPayloads.After);
        commits[0].Message.Should().StartWith("Commit 1 on main");
        builds.Reader.TryRead(out _).Should().BeFalse("nothing is built on a push");
    }

    [Fact]
    public async Task A_push_keeps_only_the_newest_ten_commits()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();

        await NewWorker().RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(commitCount: 20)), CancellationToken.None);

        var head = (await HeadsAsync()).Single();
        head.CommitCount.Should().Be(20, "the count is what the push carried");
        var commits = GitHubBranchActivityService.ReadCommits(head.CommitsJson);
        commits.Should().HaveCount(10);
        commits[^1].Sha.Should().Be(GitHubWebhookPayloads.After, "the newest are the ones kept");
    }

    [Fact]
    public async Task A_fast_forward_push_adds_to_the_stored_commits()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var worker = NewWorker();
        const string Next = "4444444444444444444444444444444444444444";

        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(commitCount: 1)), CancellationToken.None);
        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(
            before: GitHubWebhookPayloads.After, after: Next, commitCount: 1)), CancellationToken.None);

        var head = (await HeadsAsync()).Single();
        head.HeadSha.Should().Be(Next);
        GitHubBranchActivityService.ReadCommits(head.CommitsJson).Select(c => c.Sha)
            .Should().Equal(GitHubWebhookPayloads.After, Next);
    }

    [Fact]
    public async Task A_push_that_arrives_after_a_newer_one_leaves_the_branch_head_alone()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var worker = NewWorker();
        const string Next = "4444444444444444444444444444444444444444";

        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(
            before: GitHubWebhookPayloads.After, after: Next, pushedAt: 1_790_000_060)), CancellationToken.None);
        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(pushedAt: 1_790_000_000)), CancellationToken.None);

        var head = (await HeadsAsync()).Single();
        head.HeadSha.Should().Be(Next, "GitHub does not promise delivery order, so the older push is late, not new");
        head.PushedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_790_000_060).UtcDateTime);
    }

    [Fact]
    public async Task A_force_push_is_flagged_and_replaces_the_stored_commits()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var worker = NewWorker();
        const string Rewritten = "5555555555555555555555555555555555555555";

        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(commitCount: 2)), CancellationToken.None);
        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(
            before: GitHubWebhookPayloads.After, after: Rewritten, forced: true, commitCount: 1)), CancellationToken.None);

        var head = (await HeadsAsync()).Single();
        head.HeadSha.Should().Be(Rewritten);
        head.Forced.Should().BeTrue();
        GitHubBranchActivityService.ReadCommits(head.CommitsJson).Select(c => c.Sha)
            .Should().Equal([Rewritten], "the rewritten-away commits may not be on the branch any more");
    }

    [Fact]
    public async Task A_deleted_branch_is_marked_gone_rather_than_removed_and_comes_back_when_pushed_again()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var worker = NewWorker();

        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(branch: "release/25.0")), CancellationToken.None);
        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(
            branch: "release/25.0", before: GitHubWebhookPayloads.After, deleted: true)), CancellationToken.None);

        var gone = (await HeadsAsync()).Single();
        gone.DeletedAt.Should().NotBeNull();
        gone.HeadSha.Should().Be(GitHubWebhookPayloads.After, "the commit the branch last pointed at is kept");
        gone.IsDefaultBranch.Should().BeFalse();

        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(
            branch: "release/25.0", before: GitHubWebhookPayloads.Zero, created: true)), CancellationToken.None);

        (await HeadsAsync()).Single().DeletedAt.Should().BeNull();
    }

    [Fact]
    public void A_tag_push_is_not_read_as_a_branch_moving()
    {
        var job = GitHubWebhookEndpoints.TryReadPush(
            System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.Push(reference: "refs/tags/v25.0.1")),
            "delivery", NullLogger.Instance);

        job.Should().BeNull();
    }

    [Fact]
    public async Task A_push_to_a_repository_no_solution_tracks_writes_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();

        await NewWorker().RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(
            cloneUrl: "https://github.com/cronus-dk/somebody-elses-tool.git")), CancellationToken.None);

        (await HeadsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_push_for_an_installation_nobody_connected_writes_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();

        await NewWorker().RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(installationId: 4242)), CancellationToken.None);

        (await HeadsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_push_refreshes_a_module_copied_from_the_repository_even_with_no_solution_tracking_it()
    {
        // #1415: modules follow a branch through the same pushes the pipelines
        // listen to, so a module's repository needs no solution of its own.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        int moduleId;
        await using (var ctx = _db.NewContext())
        {
            var module = new Module
            {
                OrganizationId = TestDb.DefaultOrgId,
                Key = "customer-app",
                Name = "Customer App",
                ExtensionName = "CustomerApp",
                SourceRepository = "cronus-dk/customer-app",
                SourceCommitSha = Templates.ModuleSourceTestKit.ShaA,
                SourceFetchedAt = DateTime.UtcNow.AddDays(-1),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            ctx.Modules.Add(module);
            await ctx.SaveChangesAsync();
            moduleId = module.Id;
        }
        var api = Templates.ModuleSourceTestKit.ServeTarball(
            Templates.ModuleSourceTestKit.ResolveRef(
                Templates.ModuleSourceTestKit.Repository(ApiAnswering(HttpStatusCode.NoContent), "cronus-dk/customer-app", isPrivate: true),
                "cronus-dk/customer-app", "HEAD", GitHubWebhookPayloads.After),
            "cronus-dk/customer-app", GitHubWebhookPayloads.After, Templates.ModuleSourceTestKit.SimpleExtension());

        await NewWorker(api: api).RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push()), CancellationToken.None);

        await using var verify = _db.NewContext();
        (await verify.Modules.AsNoTracking().SingleAsync(m => m.Id == moduleId))
            .SourceCommitSha.Should().Be(GitHubWebhookPayloads.After);
    }

    [Fact]
    public async Task Every_solution_tracking_the_repository_gets_its_own_head()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedSolutionTrackingTheRepositoryAsync("CRONUS Second Solution", "https://github.com/CRONUS-dk/customer-app");

        await NewWorker().RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push()), CancellationToken.None);

        (await HeadsAsync()).Select(h => h.ProjectRepositoryId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_default_branch_rename_moves_the_default_flag_on_the_next_push()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var worker = NewWorker();

        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(branch: "master", defaultBranch: "master")), CancellationToken.None);
        await worker.RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(branch: "main", defaultBranch: "main")), CancellationToken.None);

        var heads = await HeadsAsync();
        heads.Single(h => h.Branch == "main").IsDefaultBranch.Should().BeTrue();
        heads.Single(h => h.Branch == "master").IsDefaultBranch.Should().BeFalse();
    }

    [Fact]
    public async Task A_merged_pull_request_is_recorded_once_even_when_redelivered()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var worker = NewWorker();
        var builds = new ProjectBuildQueue();
        var job = GitHubWebhookEndpoints.TryReadMergedPullRequest(
            System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest(number: 12)), "delivery", NullLogger.Instance);
        job.Should().NotBeNull();

        await NewWorker(builds: builds).RunOneAsync(job!, CancellationToken.None);
        await worker.RunOneAsync(job!, CancellationToken.None);

        await using var ctx = _db.NewContext();
        var row = (await ctx.OeRepositoryMergedPullRequests.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        row.Number.Should().Be(12);
        row.Title.Should().Be("Post VAT to the right account");
        row.BaseBranch.Should().Be("main");
        row.MergeSha.Should().Be(GitHubWebhookPayloads.MergeSha);
        row.MergedAt.Should().Be(new DateTime(2026, 9, 24, 8, 30, 0, DateTimeKind.Utc));
        row.AuthorLogin.Should().Be("erik");
        builds.Reader.TryRead(out _).Should().BeFalse("a merged pull request is recorded, not built");
    }

    [Fact]
    public async Task Merged_pull_requests_far_older_than_a_new_one_are_dropped()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var worker = NewWorker();
        var merged = DateTime.UtcNow;
        var old = merged - GitHubBranchActivityService.MergedPullRequestRetention - TimeSpan.FromDays(1);
        var recent = merged - GitHubBranchActivityService.MergedPullRequestRetention + TimeSpan.FromDays(1);

        foreach (var (number, at) in new[] { (10, old), (11, recent), (12, merged) })
        {
            var job = GitHubWebhookEndpoints.TryReadMergedPullRequest(
                System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest(number: number, mergedAt: at.ToString("yyyy-MM-ddTHH:mm:ssZ"))),
                "delivery", NullLogger.Instance);
            await worker.RunOneAsync(job!, CancellationToken.None);
        }

        await using var ctx = _db.NewContext();
        (await ctx.OeRepositoryMergedPullRequests.AsNoTracking().Select(m => m.Number).OrderBy(n => n).ToListAsync())
            .Should().Equal(11, 12);
    }

    [Fact]
    public void A_pull_request_closed_without_merging_is_not_read_as_a_merge()
    {
        var job = GitHubWebhookEndpoints.TryReadMergedPullRequest(
            System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest(merged: false)), "delivery", NullLogger.Instance);

        job.Should().BeNull();
    }

    [Fact]
    public void A_pull_request_closed_without_merging_is_read_as_closed_and_a_merge_is_not()
    {
        var closed = GitHubWebhookEndpoints.TryReadClosedPullRequest(
            System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest(number: 12, merged: false)), "delivery", NullLogger.Instance);
        var merged = GitHubWebhookEndpoints.TryReadClosedPullRequest(
            System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest(number: 12)), "delivery", NullLogger.Instance);

        closed.Should().NotBeNull();
        closed!.Number.Should().Be(12);
        closed.RepositoryFullName.Should().Be("cronus-dk/customer-app");
        closed.ClosedAt.Should().Be(new DateTime(2026, 9, 24, 8, 30, 0, DateTimeKind.Utc), "a late close is told from a fresh one by it");
        merged.Should().BeNull("a merge is recorded as one, not as a plain close");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_workbench_pull_request_that_merges_or_closes_stops_showing_as_waiting(bool merged)
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new ALDevToolbox.Domain.Entities.GitHubRepositoryFileCheck
            {
                OrganizationId = TestDb.DefaultOrgId,
                Repository = "cronus-dk/customer-app",
                MissingPaths = [".gitignore"],
                PullRequestNumber = 12,
                PullRequestUrl = "https://github.com/cronus-dk/customer-app/pull/12",
                TemplateKey = string.Empty,
                CheckedAt = DateTime.UtcNow,
            });
            foreach (var (number, version) in new[] { (12, "27.1"), (13, "27.2") })
            {
                ctx.GitHubUpdatePullRequests.Add(new ALDevToolbox.Domain.Entities.GitHubUpdatePullRequest
                {
                    OrganizationId = TestDb.DefaultOrgId,
                    Repository = "cronus-dk/customer-app",
                    Version = version,
                    PullRequestNumber = number,
                    HtmlUrl = $"https://github.com/cronus-dk/customer-app/pull/{number}",
                    OpenedAt = DateTime.UtcNow,
                });
            }
            await ctx.SaveChangesAsync();
        }
        // Another organisation tracking the same repository, with its own row for the
        // same number: the delivery's installation is not theirs, so it stays as it is.
        var otherOrgId = await SeedOrganizationAsync("Other");
        await ConnectAsync(otherOrgId, 99, "someone-else");
        await using (var ctx = _db.NewContext())
        {
            ctx.GitHubRepositoryFileChecks.Add(new ALDevToolbox.Domain.Entities.GitHubRepositoryFileCheck
            {
                OrganizationId = otherOrgId,
                Repository = "cronus-dk/customer-app",
                PullRequestNumber = 12,
                PullRequestUrl = "https://github.com/cronus-dk/customer-app/pull/12",
                TemplateKey = string.Empty,
                CheckedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        var body = System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest(number: 12, merged: merged));
        GitHubWebhookJob job = merged
            ? GitHubWebhookEndpoints.TryReadMergedPullRequest(body, "delivery", NullLogger.Instance)!
            : GitHubWebhookEndpoints.TryReadClosedPullRequest(body, "delivery", NullLogger.Instance)!;
        await NewWorker().RunOneAsync(job, CancellationToken.None);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync(c => c.OrganizationId == TestDb.DefaultOrgId);
        check.PullRequestNumber.Should().BeNull("the workspace files pull request is no longer open");
        check.PullRequestUrl.Should().BeNull();
        var updates = await read.GitHubUpdatePullRequests.AsNoTracking().ToDictionaryAsync(p => p.PullRequestNumber);
        updates[12].SupersededAt.Should().NotBeNull("the update pull request that closed is no longer shown as open");
        updates[13].SupersededAt.Should().BeNull("a different pull request closing leaves this one open");
        (await read.GitHubRepositoryFileChecks.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.OrganizationId == otherOrgId))
            .PullRequestNumber.Should().Be(12, "another organisation's row is not this delivery's to change");
    }

    // --- A merged or closed pull request stops its builds (#1973) ------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_closed_or_merged_pull_request_has_its_waiting_build_cancelled(bool merged)
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging("app/src/Vat.Codeunit.al");
        var worker = NewWorker(api: api);
        await worker.RunOneAsync(NewJob(), CancellationToken.None);
        (await AllBuildsAsync()).Should().ContainSingle().Which.Status.Should().Be(ProjectBuildStatus.Queued);

        await worker.RunOneAsync(ClosedJob(7, merged), CancellationToken.None);

        var build = (await AllBuildsAsync()).Should().ContainSingle().Subject;
        build.Status.Should().Be(ProjectBuildStatus.Failed, "a cancelled build ends the way a superseded one does");
        build.FailureMessage.Should().Be(merged
            ? GitHubPullRequestBuildWorker.MergedMessage
            : GitHubPullRequestBuildWorker.ClosedMessage);
        build.FinishedAt.Should().NotBeNull();
        var completion = api.Bodies.Should().ContainSingle(b => b.Call.StartsWith("PATCH") && b.Call.EndsWith("/check-runs/555"),
            "the check run is not left in progress").Subject;
        using var json = System.Text.Json.JsonDocument.Parse(completion.Body);
        json.RootElement.GetProperty("status").GetString().Should().Be("completed");
        json.RootElement.GetProperty("conclusion").GetString().Should().Be(GitHubCheckConclusion.Cancelled);
        if (merged)
        {
            await using var ctx = _db.NewContext();
            (await ctx.OeRepositoryMergedPullRequests.IgnoreQueryFilters().AsNoTracking().ToListAsync()) // Test read: the fixture's own rows.
                .Should().ContainSingle("the merge is still recorded for the branch").Which.Number.Should().Be(7);
        }
    }

    [Fact]
    public async Task A_closed_pull_request_has_its_running_build_stopped()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging("app/src/Vat.Codeunit.al");
        var queue = new GitHubWebhookQueue();
        var worker = NewWorker(queue, api: api);
        var job = NewJob();
        await worker.RunOneAsync(job, CancellationToken.None);
        // A build worker took it: the row is building, and its run is registered with
        // the queue the way ReleaseImportWorker registers it.
        var releaseId = (await AllBuildsAsync()).Single().ReleaseId!.Value;
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjectBuilds.IgnoreQueryFilters() // Test setup: the fixture's own build.
                .Where(b => b.ReleaseId == releaseId)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, ProjectBuildStatus.Building));
        }
        using var running = new CancellationTokenSource();
        queue.BeginBuild(job.Key, running, releaseId);

        await worker.RunOneAsync(ClosedJob(7, merged: false), CancellationToken.None);

        running.IsCancellationRequested.Should().BeTrue("the run is stopped, which frees its build slot");
        var build = (await AllBuildsAsync()).Single();
        build.Status.Should().Be(ProjectBuildStatus.Failed);
        build.FailureMessage.Should().Be(GitHubPullRequestBuildWorker.ClosedMessage);
        queue.IsLatest(job.Key, job.HeadSha).Should().BeTrue("the same commit builds again when the pull request is reopened");
        api.Bodies.Should().ContainSingle(b => b.Call.StartsWith("PATCH") && b.Call.EndsWith("/check-runs/555"))
            .Which.Body.Should().Contain("\"cancelled\"");
    }

    [Fact]
    public async Task A_closed_pull_request_leaves_every_other_build_alone()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        var projectId = await SeedSolutionTrackingTheRepositoryAsync();
        var otherProjectId = await SeedSolutionTrackingTheRepositoryAsync(
            "CRONUS Other App", "https://github.com/cronus-dk/other-app.git");
        var api = ApiChanging("app/src/Vat.Codeunit.al")
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls/8/files", HttpStatusCode.OK,
                """[{"filename":"app/src/Vat.Codeunit.al","status":"modified"}]""")
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/git/trees/def5678", HttpStatusCode.OK,
                """{"sha":"def5678","truncated":false,"tree":[{"path":"app","type":"tree","sha":"t1"},{"path":"app/app.json","type":"blob","sha":"b1"}]}""");
        var queue = new GitHubWebhookQueue();
        var worker = NewWorker(queue, api: api);
        // Another pull request on the same repository, building.
        var other = NewJob() with { PullRequestNumber = 8, HeadSha = "def5678" };
        await worker.RunOneAsync(other, CancellationToken.None);
        var otherRelease = (await AllBuildsAsync()).Single().ReleaseId!.Value;
        using var otherRun = new CancellationTokenSource();
        queue.BeginBuild(other.Key, otherRun, otherRelease);
        int pipelineBuildId, sameNumberElsewhereId, finishedId;
        await using (var ctx = _db.NewContext())
        {
            var repositories = await ctx.OeProjectRepositories.IgnoreQueryFilters().AsNoTracking() // Test setup: the fixture's own rows.
                .ToDictionaryAsync(r => r.ProjectId, r => r.Id);
            // A pipeline's build of the merge commit, the same number on another
            // repository, and a build of this pull request that already finished.
            var pipelineBuild = SeedBuild(projectId, repositories[projectId], ProjectBuildTrigger.Push, null, ProjectBuildStatus.Building);
            var sameNumberElsewhere = SeedBuild(
                otherProjectId, repositories[otherProjectId], ProjectBuildTrigger.PullRequest, 7, ProjectBuildStatus.Queued);
            var finished = SeedBuild(projectId, repositories[projectId], ProjectBuildTrigger.PullRequest, 7, ProjectBuildStatus.Ready);
            ctx.OeProjectBuilds.AddRange(pipelineBuild, sameNumberElsewhere, finished);
            await ctx.SaveChangesAsync();
            (pipelineBuildId, sameNumberElsewhereId, finishedId) = (pipelineBuild.Id, sameNumberElsewhere.Id, finished.Id);
        }

        await worker.RunOneAsync(ClosedJob(7, merged: true), CancellationToken.None);

        var builds = (await AllBuildsAsync()).ToDictionary(b => b.Id);
        builds.Values.Single(b => b.PullRequestNumber == 8).Status.Should().Be(ProjectBuildStatus.Queued, "another pull request is not this one");
        otherRun.IsCancellationRequested.Should().BeFalse();
        builds[pipelineBuildId].Status.Should().Be(ProjectBuildStatus.Building, "the build of the branch it merged into is what the slot is freed for");
        builds[sameNumberElsewhereId].Status.Should().Be(ProjectBuildStatus.Queued, "the same number on another repository is another pull request");
        builds[finishedId].Status.Should().Be(ProjectBuildStatus.Ready, "a finished build keeps its answer");
        builds[finishedId].FailureMessage.Should().BeNull();
        api.Calls.Should().NotContain(c => c.StartsWith("PATCH"), "no check run was closed");
    }

    [Fact]
    public async Task A_close_that_arrives_after_the_pull_request_was_reopened_leaves_the_new_build_alone()
    {
        // GitHub does not promise delivery order, and the recovery sweep resends a
        // closed delivery the endpoint refused: either can land after the reopen.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiChanging("app/src/Vat.Codeunit.al");
        var queue = new GitHubWebhookQueue();
        var worker = NewWorker(queue, api: api);
        var job = NewJob();
        await worker.RunOneAsync(job, CancellationToken.None);
        var firstId = (await AllBuildsAsync()).Single().Id;
        // The first build started a minute ago, and the pull request closed after it.
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjectBuilds.IgnoreQueryFilters() // Test setup: the fixture's own build.
                .Where(b => b.Id == firstId)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.StartedAt, DateTime.UtcNow.AddMinutes(-1)));
        }
        var closedAt = DateTime.UtcNow.AddSeconds(-30);
        await worker.RunOneAsync(ClosedJob(7, merged: false, closedAt), CancellationToken.None);

        // Reopened: an ordinary delivery for the same commit, which builds again.
        await worker.RunOneAsync(job, CancellationToken.None);
        var reopened = (await AllBuildsAsync()).Single(b => b.Id != firstId);
        reopened.Status.Should().Be(ProjectBuildStatus.Queued, "a reopened pull request builds as any other");
        using var running = new CancellationTokenSource();
        queue.BeginBuild(job.Key, running, reopened.ReleaseId);
        var closesBefore = api.Calls.Count(c => c.StartsWith("PATCH"));

        // The same close again, resent.
        await worker.RunOneAsync(ClosedJob(7, merged: false, closedAt), CancellationToken.None);

        var builds = (await AllBuildsAsync()).ToDictionary(b => b.Id);
        builds[firstId].Status.Should().Be(ProjectBuildStatus.Failed);
        builds[firstId].FailureMessage.Should().Be(GitHubPullRequestBuildWorker.ClosedMessage);
        builds[reopened.Id].Status.Should().Be(ProjectBuildStatus.Queued, "the build the reopen started began after that close");
        running.IsCancellationRequested.Should().BeFalse();
        api.Calls.Count(c => c.StartsWith("PATCH")).Should().Be(closesBefore, "its check run is not closed either");
    }

    [Fact]
    public async Task A_close_GitHub_put_no_time_on_stops_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var worker = NewWorker(api: ApiChanging("app/src/Vat.Codeunit.al"));
        await worker.RunOneAsync(NewJob(), CancellationToken.None);

        await worker.RunOneAsync(
            new GitHubClosedPullRequestJob(ConnectedInstallation, "cronus-dk/customer-app",
                "https://github.com/cronus-dk/customer-app.git", "delivery", 7),
            CancellationToken.None);

        (await AllBuildsAsync()).Should().ContainSingle().Which.Status.Should().Be(ProjectBuildStatus.Queued,
            "a close that cannot be told from a stale one is not acted on");
    }

    [Fact]
    public async Task A_closed_pull_request_has_every_solutions_build_of_it_cancelled()
    {
        // A repository two solutions still share (#1200) builds once per solution.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedSolutionTrackingTheRepositoryAsync("CRONUS Second Solution");
        var api = ApiChanging("app/src/Vat.Codeunit.al");
        var worker = NewWorker(api: api);
        await worker.RunOneAsync(NewJob(), CancellationToken.None);
        (await AllBuildsAsync()).Should().HaveCount(2).And.OnlyContain(b => b.Status == ProjectBuildStatus.Queued);

        await worker.RunOneAsync(ClosedJob(7, merged: false), CancellationToken.None);

        (await AllBuildsAsync()).Should().HaveCount(2).And.OnlyContain(b =>
            b.Status == ProjectBuildStatus.Failed && b.FailureMessage == GitHubPullRequestBuildWorker.ClosedMessage);
        api.Bodies.Count(b => b.Call.StartsWith("PATCH") && b.Body.Contains("\"cancelled\"")).Should().Be(2, "each build's check run is closed");
    }

    [Fact]
    public async Task A_closed_pull_request_never_reaches_another_organisations_build_of_the_same_number()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        // Another organisation tracks the same repository URL through its own
        // installation, and has a build of the same pull request number waiting.
        var otherOrgId = await SeedOrganizationAsync("Other");
        await ConnectAsync(otherOrgId, 99, "someone-else");
        var otherProjectId = await SeedSolutionTrackingTheRepositoryAsync(organizationId: otherOrgId);
        int otherBuildId;
        await using (var ctx = _db.NewContext())
        {
            var otherRepositoryId = await ctx.OeProjectRepositories.IgnoreQueryFilters().AsNoTracking() // Test setup: the seeded row.
                .Where(r => r.ProjectId == otherProjectId).Select(r => r.Id).SingleAsync();
            var theirs = SeedBuild(otherProjectId, otherRepositoryId, ProjectBuildTrigger.PullRequest, 7, ProjectBuildStatus.Queued);
            theirs.OrganizationId = otherOrgId;
            theirs.StartedAt = DateTime.UtcNow.AddMinutes(-5);
            ctx.OeProjectBuilds.Add(theirs);
            await ctx.SaveChangesAsync();
            otherBuildId = theirs.Id;
        }
        var worker = NewWorker(api: ApiChanging("app/src/Vat.Codeunit.al"));
        await worker.RunOneAsync(NewJob(), CancellationToken.None);

        await worker.RunOneAsync(ClosedJob(7, merged: true), CancellationToken.None);

        var builds = await AllBuildsAsync();
        builds.Single(b => b.OrganizationId == TestDb.DefaultOrgId).Status.Should().Be(ProjectBuildStatus.Failed);
        builds.Single(b => b.Id == otherBuildId).Status.Should().Be(ProjectBuildStatus.Queued,
            "the delivery's installation is not theirs");
    }

    /// <summary>A close or merge GitHub timed at <paramref name="at"/>; by default just now, after every build the test started.</summary>
    private static GitHubWebhookJob ClosedJob(int number, bool merged, DateTime? at = null)
    {
        var stamp = (at ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var body = System.Text.Encoding.UTF8.GetBytes(
            GitHubWebhookPayloads.MergedPullRequest(number: number, merged: merged, mergedAt: stamp, closedAt: stamp));
        return merged
            ? GitHubWebhookEndpoints.TryReadMergedPullRequest(body, "delivery", NullLogger.Instance)!
            : GitHubWebhookEndpoints.TryReadClosedPullRequest(body, "delivery", NullLogger.Instance)!;
    }

    private static ALDevToolbox.Domain.Entities.ObjectExplorer.OeProjectBuild SeedBuild(
        int projectId, int repositoryId, string trigger, int? pullRequestNumber, string status) => new()
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Trigger = trigger,
            PullRequestNumber = pullRequestNumber,
            HeadSha = "abc1234",
            HeadRepositoryId = repositoryId,
            Status = status,
            StartedAt = DateTime.UtcNow,
        };

    [Fact]
    public async Task A_merged_pull_request_the_workbench_did_not_open_asks_GitHub_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = new FakeGitHubApi();

        var job = GitHubWebhookEndpoints.TryReadMergedPullRequest(
            System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest(number: 77)), "delivery", NullLogger.Instance);
        await NewWorker(api: api).RunOneAsync(job!, CancellationToken.None);

        api.Calls.Should().BeEmpty();
    }

    private static GitHubPushJob ReplayPush(string json)
    {
        var job = GitHubWebhookEndpoints.TryReadPush(System.Text.Encoding.UTF8.GetBytes(json), "delivery", NullLogger.Instance);
        job.Should().NotBeNull("the replayed payload is a branch push the parser accepts");
        return job!;
    }

    private async Task<List<ALDevToolbox.Domain.Entities.ObjectExplorer.OeRepositoryBranchHead>> HeadsAsync()
    {
        await using var ctx = _db.NewContext();
        return await ctx.OeRepositoryBranchHeads.AsNoTracking().OrderBy(h => h.Id).ToListAsync();
    }

    // --- Open pull request and branch counts (#1944) -------------------------

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_branch_created_or_deleted_counts_the_repository_again(bool created, bool deleted)
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedCountedCheckAsync();
        var api = CountingApi();

        await NewWorker(api: api).RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push(
            branch: "feature/vat", before: created ? GitHubWebhookPayloads.Zero : GitHubWebhookPayloads.Before,
            created: created, deleted: deleted)), CancellationToken.None);

        await AssertCountedAsync(api);
    }

    [Fact]
    public async Task A_push_to_a_branch_that_already_existed_counts_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedCountedCheckAsync();
        var api = CountingApi();

        await NewWorker(api: api).RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push()), CancellationToken.None);

        api.Calls.Should().NotContain(c => c.Contains("/branches") || c.Contains("/pulls"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_close_counts_again_whether_the_follow_up_stepped_aside_or_ran(bool workbenchPullRequest)
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        // 12 is the workbench's own pull request, so the follow-up marks it closed and
        // reads the repository again (GitHub refusing that read is logged inside it);
        // 77 is somebody else's, so the follow-up steps aside.
        await SeedCountedCheckAsync(pullRequestNumber: 12);
        var api = CountingApi()
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app", HttpStatusCode.InternalServerError, "{\"message\":\"boom\"}");

        var job = GitHubWebhookEndpoints.TryReadClosedPullRequest(
            System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest(number: workbenchPullRequest ? 12 : 77, merged: false)),
            "delivery", NullLogger.Instance);
        await NewWorker(api: api).RunOneAsync(job!, CancellationToken.None);

        await using (var read = _db.NewContext())
        {
            (await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync(c => c.OrganizationId == TestDb.DefaultOrgId))
                .PullRequestNumber.Should().Be(workbenchPullRequest ? null : 12, "only the workbench's own pull request is followed up");
        }
        await AssertCountedAsync(api);
    }

    [Fact]
    public async Task An_opened_pull_request_is_counted_even_when_its_build_fails()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedCountedCheckAsync();
        var api = CountingApi()
            .On(HttpMethod.Post, "/repos/cronus-dk/customer-app/check-runs", HttpStatusCode.InternalServerError, "{\"message\":\"boom\"}");

        try
        {
            await NewWorker(api: api).RunOneAsync(NewJob() with { IsOpened = true }, CancellationToken.None);
        }
        catch (GitHubApiException)
        {
            // Whether the build's failure surfaces is the build's business; the count is this test's.
        }

        api.Calls.Should().Contain(c => c.Contains("/check-runs"), "the build was tried and GitHub refused it");
        await AssertCountedAsync(api);
    }

    [Fact]
    public async Task A_new_commit_on_an_open_pull_request_counts_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedCountedCheckAsync();
        var api = CountingApi();

        await NewWorker(api: api, builds: new ProjectBuildQueue())
            .RunOneAsync(NewJob() with { IsOpened = false }, CancellationToken.None);

        api.Calls.Should().NotContain(c => c.Contains("/branches") || c.Contains("/pulls?"),
            "a synchronize delivery changes neither count");
    }

    /// <summary>The Repositories list's row for the repository, with counts the deliveries should replace.</summary>
    private async Task SeedCountedCheckAsync(int? pullRequestNumber = null)
    {
        await using var ctx = _db.NewContext();
        ctx.GitHubRepositoryFileChecks.Add(new ALDevToolbox.Domain.Entities.GitHubRepositoryFileCheck
        {
            OrganizationId = TestDb.DefaultOrgId,
            Repository = "cronus-dk/customer-app",
            PullRequestNumber = pullRequestNumber,
            PullRequestUrl = pullRequestNumber is { } n ? $"https://github.com/cronus-dk/customer-app/pull/{n}" : null,
            TemplateKey = string.Empty,
            CheckedAt = DateTime.UtcNow,
            OpenPullRequestCount = 0,
            BranchCount = 0,
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>A GitHub with two open pull requests and three branches, on one page each.</summary>
    private static FakeGitHubApi CountingApi() => ApiAnswering(HttpStatusCode.NoContent)
        .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls", HttpStatusCode.OK, "[{\"number\":1},{\"number\":2}]")
        .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/branches", HttpStatusCode.OK,
            "[{\"name\":\"main\"},{\"name\":\"test\"},{\"name\":\"feature/vat\"}]");

    private async Task AssertCountedAsync(FakeGitHubApi api)
    {
        api.Calls.Should().Contain(c => c.Contains("/repos/cronus-dk/customer-app/pulls?state=open&per_page=1"));
        api.Calls.Should().Contain(c => c.Contains("/repos/cronus-dk/customer-app/branches?per_page=1"));
        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync(c => c.OrganizationId == TestDb.DefaultOrgId);
        check.OpenPullRequestCount.Should().Be(2);
        check.BranchCount.Should().Be(3);
    }

    // --- Another organisation tracking the same repository ------------------
    //
    // Any organisation can type any github.com address into a solution, so two
    // tenants tracking one repository is ordinary. A delivery names an
    // installation, and only the organisation that connected it may see anything
    // happen. The reads below cross the tenant filter on purpose, to see every
    // organisation's rows.
    //
    // These workers run on the app's own organisation context rather than the
    // fixture's, which is pinned to the default organisation: off a request it
    // follows the ambient scope the worker enters, so a scope entered for the
    // wrong organisation, or too late, shows up here.

    // --- Check run names (#1940) ----------------------------------------------

    [Fact]
    public async Task The_check_run_has_the_fixed_name_an_organisation_ruleset_can_require()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var api = ApiAnswering(HttpStatusCode.NoContent);

        await NewWorker(api: api, builds: new ProjectBuildQueue()).RunOneAsync(NewJob(), CancellationToken.None);

        CheckRunNames(api).Should().Equal("AL Workbench / Build");
    }

    [Fact]
    public async Task A_build_asked_for_on_one_solution_builds_only_that_one_under_its_own_name()
    {
        // "Build a pull request again" is checked against one solution; another solution
        // sharing the repository is not the asker's to build. The asked-for solution keeps
        // the name it always has, which is not the fixed one when it is not the oldest.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var second = await SeedSolutionTrackingTheRepositoryAsync("CRONUS Second Solution", "https://github.com/CRONUS-dk/customer-app");
        var api = ApiAnswering(HttpStatusCode.NoContent);

        await NewWorker(api: api, builds: new ProjectBuildQueue())
            .RunOneAsync(NewJob() with { OnlyProjectId = second }, CancellationToken.None);

        CheckRunNames(api).Should().Equal("AL Workbench / Build (CRONUS Second Solution)");
    }

    [Fact]
    public async Task A_repository_two_solutions_still_share_gives_the_fixed_name_to_the_oldest_only()
    {
        // From before a repository could belong to only one solution (#1200).
        // Two runs with one name would let the newer hide the older's result.
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        var oldest = await SeedSolutionTrackingTheRepositoryAsync();
        await SeedSolutionTrackingTheRepositoryAsync("CRONUS Second Solution", "https://github.com/CRONUS-dk/customer-app");
        // The oldest solution's repository row re-added last, so it comes back
        // after the newer one's: the name must follow the solution, not row order.
        await using (var ctx = _db.NewContext())
        {
            var row = await ctx.OeProjectRepositories.SingleAsync(r => r.ProjectId == oldest);
            ctx.OeProjectRepositories.Remove(row);
            await ctx.SaveChangesAsync();
            ctx.OeProjectRepositories.Add(new ALDevToolbox.Domain.Entities.ObjectExplorer.OeProjectRepository
            {
                OrganizationId = row.OrganizationId,
                ProjectId = oldest,
                Url = row.Url,
                Provider = row.Provider,
                DisplayName = row.DisplayName,
            });
            await ctx.SaveChangesAsync();
        }
        var api = ApiAnswering(HttpStatusCode.NoContent);

        await NewWorker(api: api, builds: new ProjectBuildQueue()).RunOneAsync(NewJob(), CancellationToken.None);

        CheckRunNames(api).Should().BeEquivalentTo("AL Workbench / Build", "AL Workbench / Build (CRONUS Second Solution)");
        api.Bodies.First(b => b.Call.StartsWith("POST", StringComparison.Ordinal) && b.Call.Contains("/check-runs"))
            .Body.Should().Contain($"\"external_id\":\"{oldest}\"", "the oldest solution's run has the fixed name");
    }

    private static List<string?> CheckRunNames(FakeGitHubApi api) => api.Bodies
        .Where(b => b.Call.StartsWith("POST", StringComparison.Ordinal) && b.Call.Contains("/check-runs"))
        .Select(b => System.Text.Json.JsonDocument.Parse(b.Body).RootElement.GetProperty("name").GetString())
        .ToList();

    [Fact]
    public async Task A_pull_request_builds_only_the_solution_of_the_organisation_that_connected_the_installation()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        var otherOrgId = await SeedOrganizationAsync("Other");
        await ConnectAsync(otherOrgId, 99, "someone-else");
        var ownProjectId = await SeedSolutionTrackingTheRepositoryAsync();
        await SeedSolutionTrackingTheRepositoryAsync("Other Customer App", organizationId: otherOrgId);
        var api = ApiAnswering(HttpStatusCode.NoContent);
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out var queued).Should().BeTrue();
        queued!.Identity.OrganizationId.Should().Be(TestDb.DefaultOrgId);
        queued.Source.Should().BeOfType<ReleaseImportSource.PullRequestBuild>().Which.ProjectId.Should().Be(ownProjectId);
        builds.Reader.TryRead(out _).Should().BeFalse("the other organisation's solution is not built");
        api.Calls.Count(c => c.Contains("/check-runs")).Should().Be(1, "one check run, for the one solution");
        (await AllBuildsAsync()).Should().OnlyContain(b => b.OrganizationId == TestDb.DefaultOrgId);
    }

    [Fact]
    public async Task A_pull_request_never_reaches_another_organisations_solution_when_its_own_tracks_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        var otherOrgId = await SeedOrganizationAsync("Other");
        await ConnectAsync(otherOrgId, 99, "someone-else");
        await SeedSolutionTrackingTheRepositoryAsync("Other Customer App", organizationId: otherOrgId);
        var api = ApiAnswering(HttpStatusCode.NoContent);
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out _).Should().BeFalse();
        api.Calls.Should().NotContain(c => c.Contains("/check-runs"));
        (await AllBuildsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_push_writes_branch_heads_only_for_the_organisation_that_connected_the_installation()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        var otherOrgId = await SeedOrganizationAsync("Other");
        await ConnectAsync(otherOrgId, 99, "someone-else");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedSolutionTrackingTheRepositoryAsync("Other Customer App", organizationId: otherOrgId);

        await NewWorker().RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push()), CancellationToken.None);

        (await AllHeadsAsync()).Should().ContainSingle().Which.OrganizationId.Should().Be(TestDb.DefaultOrgId);
    }

    [Fact]
    public async Task A_push_never_reaches_another_organisations_solution_when_its_own_tracks_nothing()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        var otherOrgId = await SeedOrganizationAsync("Other");
        await ConnectAsync(otherOrgId, 99, "someone-else");
        await SeedSolutionTrackingTheRepositoryAsync("Other Customer App", organizationId: otherOrgId);

        await NewWorker().RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push()), CancellationToken.None);

        (await AllHeadsAsync()).Should().BeEmpty();
        (await AllBuildsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_merged_pull_request_is_recorded_only_for_the_organisation_that_connected_the_installation()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, ConnectedInstallation, "cronus-dk");
        var otherOrgId = await SeedOrganizationAsync("Other");
        await ConnectAsync(otherOrgId, 99, "someone-else");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedSolutionTrackingTheRepositoryAsync("Other Customer App", organizationId: otherOrgId);
        var job = GitHubWebhookEndpoints.TryReadMergedPullRequest(
            System.Text.Encoding.UTF8.GetBytes(GitHubWebhookPayloads.MergedPullRequest()), "delivery", NullLogger.Instance);

        await NewWorker().RunOneAsync(job!, CancellationToken.None);

        await using var ctx = _db.NewContext();
        (await ctx.OeRepositoryMergedPullRequests.IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .Should().ContainSingle().Which.OrganizationId.Should().Be(TestDb.DefaultOrgId);
    }

    // The same two, with the roles turned round: the default organisation is the
    // first one asked and also tracks the repository, but connected a different
    // installation. Picking whichever organisation comes first would pass the
    // cases above and fail these.

    [Fact]
    public async Task A_pull_request_builds_in_the_connecting_organisation_even_when_it_is_not_the_first()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, 99, "someone-else");
        var connectingOrgId = await SeedOrganizationAsync("Connecting");
        await ConnectAsync(connectingOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        var connectingProjectId = await SeedSolutionTrackingTheRepositoryAsync("Connecting Customer App", organizationId: connectingOrgId);
        var api = ApiAnswering(HttpStatusCode.NoContent);
        var builds = new ProjectBuildQueue();

        await NewWorker(api: api, builds: builds).RunOneAsync(NewJob(), CancellationToken.None);

        builds.Reader.TryRead(out var queued).Should().BeTrue();
        queued!.Identity.OrganizationId.Should().Be(connectingOrgId);
        queued.Source.Should().BeOfType<ReleaseImportSource.PullRequestBuild>().Which.ProjectId.Should().Be(connectingProjectId);
        builds.Reader.TryRead(out _).Should().BeFalse("the default organisation's solution is not built");
        (await AllBuildsAsync()).Should().OnlyContain(b => b.OrganizationId == connectingOrgId);
    }

    [Fact]
    public async Task A_push_writes_its_head_in_the_connecting_organisation_even_when_it_is_not_the_first()
    {
        await ConfigureDeploymentAsync();
        await ConnectAsync(TestDb.DefaultOrgId, 99, "someone-else");
        var connectingOrgId = await SeedOrganizationAsync("Connecting");
        await ConnectAsync(connectingOrgId, ConnectedInstallation, "cronus-dk");
        await SeedSolutionTrackingTheRepositoryAsync();
        await SeedSolutionTrackingTheRepositoryAsync("Connecting Customer App", organizationId: connectingOrgId);

        await NewWorker().RunOneAsync(ReplayPush(GitHubWebhookPayloads.Push()), CancellationToken.None);

        (await AllHeadsAsync()).Should().ContainSingle().Which.OrganizationId.Should().Be(connectingOrgId);
    }

    /// <summary>The organisation context the hosted worker gets: no request, so only the ambient scope speaks.</summary>
    private static IOrganizationContext OffRequest() =>
        new HttpOrganizationContext(new Microsoft.AspNetCore.Http.HttpContextAccessor());

    /// <summary>Every organisation's branch heads.</summary>
    private async Task<List<ALDevToolbox.Domain.Entities.ObjectExplorer.OeRepositoryBranchHead>> AllHeadsAsync()
    {
        await using var ctx = _db.NewContext();
        return await ctx.OeRepositoryBranchHeads.IgnoreQueryFilters().AsNoTracking().ToListAsync();
    }

    /// <summary>Every organisation's solution builds.</summary>
    private async Task<List<ALDevToolbox.Domain.Entities.ObjectExplorer.OeProjectBuild>> AllBuildsAsync()
    {
        await using var ctx = _db.NewContext();
        return await ctx.OeProjectBuilds.IgnoreQueryFilters().AsNoTracking().ToListAsync();
    }

    // --- Fixture -----------------------------------------------------------

    private static GitHubPullRequestJob NewJob(bool isMemberFork = false, string authorLogin = "erik") => new(
        InstallationId: ConnectedInstallation,
        RepositoryFullName: "cronus-dk/customer-app",
        CloneUrl: "https://github.com/cronus-dk/customer-app.git",
        PullRequestNumber: 7,
        HeadSha: "abc1234",
        HeadRef: "feature/vat",
        BaseRef: "main",
        DeliveryId: "delivery-1",
        AuthorLogin: authorLogin,
        IsMemberFork: isMemberFork);

    /// <summary>
    /// A GitHub that mints an installation token, answers the membership
    /// question with <paramref name="membership"/>, and takes a check run.
    /// <see cref="FakeGitHubApi.Unreachable"/> is GitHub not answering at all.
    /// </summary>
    private static FakeGitHubApi ApiAnswering(HttpStatusCode membership)
    {
        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{ConnectedInstallation}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Post, "/repos/cronus-dk/customer-app/check-runs",
                HttpStatusCode.Created, "{\"id\":555}");
        return api.On(HttpMethod.Get, "/orgs/cronus-dk/members/erik", membership);
    }

    /// <summary>
    /// <see cref="ApiAnswering"/> plus a pull request that changes <paramref name="paths"/>,
    /// a tree with one extension in <c>app/</c>, and a check run that can be completed.
    /// </summary>
    private static FakeGitHubApi ApiChanging(params string[] paths) =>
        ApiAnswering(HttpStatusCode.NoContent)
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/pulls/7/files", HttpStatusCode.OK,
                System.Text.Json.JsonSerializer.Serialize(paths.Select(p => new { filename = p, status = "modified" })))
            .On(HttpMethod.Get, "/repos/cronus-dk/customer-app/git/trees/abc1234", HttpStatusCode.OK,
                """{"sha":"abc1234","truncated":false,"tree":[{"path":"app","type":"tree","sha":"t1"},{"path":"app/app.json","type":"blob","sha":"b1"},{"path":"CRONUS.code-workspace","type":"blob","sha":"b2"}]}""")
            .On(new HttpMethod("PATCH"), "/repos/cronus-dk/customer-app/check-runs/555", HttpStatusCode.OK, "{}");

    private async Task SetPullRequestBuildsAsync(Domain.ValueObjects.PullRequestBuildBranches branches, params string[] listed)
    {
        await using var ctx = _db.NewContext();
        await ctx.OrganizationSettings.IgnoreQueryFilters() // Test setup: pinned to the fixture's own org.
            .Where(s => s.OrganizationId == TestDb.DefaultOrgId)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.PullRequestBuildBranches, branches)
                .SetProperty(s => s.PullRequestBuildBranchList, listed.ToList()));
    }

    /// <summary>A solution tracking the repository the deliveries are about; answers its id.</summary>
    private async Task<int> SeedSolutionTrackingTheRepositoryAsync(
        string name = "CRONUS Customer App", string url = "https://github.com/cronus-dk/customer-app.git",
        int organizationId = TestDb.DefaultOrgId)
    {
        await using var ctx = _db.NewContext();
        var project = new ALDevToolbox.Domain.Entities.ObjectExplorer.OeProject
        {
            OrganizationId = organizationId,
            Name = name,
            CreatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();

        ctx.OeProjectRepositories.Add(new ALDevToolbox.Domain.Entities.ObjectExplorer.OeProjectRepository
        {
            OrganizationId = organizationId,
            ProjectId = project.Id,
            Url = url,
            Provider = ALDevToolbox.Domain.ValueObjects.RepositoryProvider.GitHub,
            DisplayName = "customer-app",
        });
        await ctx.SaveChangesAsync();
        return project.Id;
    }


    /// <summary>
    /// A worker over a service provider that hands out a fresh scope per
    /// organisation, exactly as the hosted worker's own does - the point of the
    /// test is that each read happens under its own tenant filter.
    /// </summary>
    private GitHubPullRequestBuildWorker NewWorker(
        GitHubWebhookQueue? queue = null,
        MaintenanceModeState? maintenance = null,
        FakeGitHubApi? api = null,
        ProjectBuildQueue? builds = null,
        IOrganizationContext? orgContext = null)
    {
        var services = new ServiceCollection();
        var webhookQueue = queue ?? new GitHubWebhookQueue();
        services.AddSingleton(webhookQueue);
        // Off-request by default, as in production: the worker asks each organisation
        // under its own ambient scope. The fixture's context is pinned to one org and
        // would answer for every org the walk visits (#1441).
        services.AddSingleton<IOrganizationContext>(orgContext ?? OffRequest());
        services.AddDbContext<AppDbContext>(opts =>
            opts.UseNpgsql(_db.ConnectionString).AddInterceptors(_db.CommandTracker));
        services.AddSingleton<IMemoryCache>(new MemoryCache(Options.Create(new MemoryCacheOptions())));
        services.AddSingleton(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>),
            typeof(NullLogger<>));
        services.AddDataProtection();
        _db.AddStorageServices(services);
        services.AddScoped<OrganizationConfigService>();
        services.AddScoped<SystemSettingsService>();
        _db.AddGitHubServices(services, api ?? new FakeGitHubApi());

        // Everything from the check run down: a member fork that passes the gate
        // has to reach a real OpenAsync and a real StartPullRequestBuildAsync, or
        // "it was built" is only the absence of a log line.
        services.AddScoped<GitHubCheckRunService>();
        services.AddSingleton(builds ?? new ProjectBuildQueue());
        services.AddScoped<ALDevToolbox.Services.Translation.TranslationMemoryService>();
        services.AddScoped<TranslationImportService>();
        services.AddScoped<CallSiteReferenceEmitter>();
        // Built by hand rather than by the container: the dependency-drift scan is
        // an optional constructor argument the container would insist on
        // resolving, and it plays no part in a pull-request build.
        services.AddScoped(sp => new ReleaseImportService(
            sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<IOrganizationContext>(),
            sp.GetRequiredService<StorageQuotaGuard>(),
            sp.GetRequiredService<TranslationImportService>(),
            sp.GetRequiredService<CallSiteReferenceEmitter>(),
            NullLogger<ReleaseImportService>.Instance,
            sp.GetRequiredService<ALDevToolbox.Services.ObjectExplorer.ProjectAccess>()));
        services.AddScoped<PersistedImportJobs>();
        services.AddScoped<ProjectAccess>();
        services.AddScoped(sp => new ReleaseManagementService(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IOrganizationContext>(),
            new ALDevToolbox.Services.ObjectExplorer.ProjectAccess(sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IOrganizationContext>()),
            NullLogger<ReleaseManagementService>.Instance));
        services.AddScoped<ProjectBuildImporter>();
        // The importer's credential check is for manual builds; a pull-request build never consults it.
        services.AddScoped<CloneCredentialResolver>(_ => null!);
        services.AddScoped<GitHubBranchActivityService>();
        services.AddScoped<PushBuildService>();
        // A workbench pull request that merges or closes is read again (#1942).
        services.AddScoped<ALDevToolbox.Services.Generation.WorkspaceConfigService>();
        services.AddSingleton<ALDevToolbox.Services.Generation.MustacheRenderer>();
        services.AddScoped<ALDevToolbox.Services.Generation.WorkspaceZipBuilder>();
        services.AddScoped<ALDevToolbox.Services.Generation.GenerationService>();
        services.AddScoped<ALDevToolbox.Services.Templates.CatalogService>();

        var provider = services.BuildServiceProvider();
        return new GitHubPullRequestBuildWorker(
            webhookQueue, provider,
            maintenance ?? new MaintenanceModeState(),
            NullLogger<GitHubPullRequestBuildWorker>.Instance,
            new ALDevToolbox.Services.Workers.WorkerHeartbeatRegistry(TimeProvider.System));
    }

    private async Task ConfigureDeploymentAsync()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
    }

    private async Task<int> SeedOrganizationAsync(string name, bool isPending = false)
    {
        await using var ctx = _db.NewContext();
        var org = new Organization
        {
            Name = name + " " + Guid.NewGuid().ToString("N")[..8],
            IsPending = isPending,
            CreatedAt = DateTime.UtcNow,
        };
        ctx.Organizations.Add(org);
        await ctx.SaveChangesAsync();
        return org.Id;
    }

    /// <summary>Records a connection directly, without the guarded ConnectAsync handshake.</summary>
    private async Task ConnectAsync(int organizationId, long installationId, string orgLogin)
    {
        await using var ctx = _db.NewContext();
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = organizationId,
            GitHubInstallationId = installationId,
            GitHubOrgLogin = orgLogin,
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }
}
