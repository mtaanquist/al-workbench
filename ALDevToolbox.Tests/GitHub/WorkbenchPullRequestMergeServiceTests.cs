using System.Net;
using System.Text.Json;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// The workbench merging the pull requests it opened itself once its build of them is
/// green (#1938). What is pinned here is everything that has to leave a pull request
/// open: the setting off, somebody else's branch or fork, a conflict, another check
/// that has not passed, a push after the build, or GitHub refusing.
/// </summary>
public sealed class WorkbenchPullRequestMergeServiceTests : IDisposable
{
    private const long InstallationId = 42;
    private const string InstallationToken = "ghs_installation";
    private const string Repository = "cronus-dk/customer-app";
    private const int Number = 7;
    private const string HeadSha = "abc123";

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_green_workspace_files_pull_request_is_merged_on_the_built_commit_with_the_installation_token()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);

        var outcome = await TryMergeAsync(api);

        outcome.Should().Be(WorkbenchMergeOutcome.Merged);
        var merge = api.Bodies.Single(b => b.Call.StartsWith("PUT"));
        merge.Call.Should().EndWith($"/repos/{Repository}/pulls/{Number}/merge");
        var body = JsonDocument.Parse(merge.Body).RootElement;
        body.GetProperty("sha").GetString().Should().Be(HeadSha,
            "naming the built commit is what stops a later push from being merged unbuilt");
        body.GetProperty("merge_method").GetString().Should().Be("squash");
        api.Credentials.Single(c => c.Call.StartsWith("PUT")).Token.Should().Be(InstallationToken);
    }

    [Fact]
    public async Task Nothing_is_asked_of_GitHub_while_the_setting_is_off()
    {
        await ConfigureAsync();
        var api = Api(RepositoryFilesService.Branch);

        var outcome = await TryMergeAsync(api);

        outcome.Should().Be(WorkbenchMergeOutcome.TurnedOff);
        api.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_kind_has_its_own_switch()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(DependencyDriftService.BranchPrefix + "27.0");
        var api = Api(DependencyDriftService.BranchPrefix + "27.0");

        var outcome = await TryMergeAsync(api);

        outcome.Should().Be(WorkbenchMergeOutcome.TurnedOff);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task A_recorded_version_update_is_merged()
    {
        await ConfigureAsync(versionUpdates: true);
        await RecordHeadAsync(DependencyDriftService.BranchPrefix + "27.0");
        var api = Api(DependencyDriftService.BranchPrefix + "27.0");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Merged);
    }

    [Fact]
    public async Task A_branch_the_workbench_never_pushed_to_is_left_alone()
    {
        await ConfigureAsync(versionUpdates: true);
        var api = Api(DependencyDriftService.BranchPrefix + "27.0");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.NotWorkbenchCommit);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task A_commit_somebody_else_pushed_to_the_workbenchs_branch_is_not_merged()
    {
        // The merge goes through the app, which a ruleset may let past required reviews:
        // a person's own commit must not ride in on the workbench's pull request.
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch, sha: "workbench1");
        var api = Api(RepositoryFilesService.Branch);

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.NotWorkbenchCommit);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task A_workbench_commit_built_on_somebody_elses_is_not_trusted()
    {
        await ConfigureAsync(workspaceFiles: true);
        await using (var ctx = _db.NewContext())
        {
            await WorkbenchPullRequestMergeService.RecordPushAsync(ctx, TestDb.DefaultOrgId, Repository,
                RepositoryFilesService.Branch, Number, "main1", "workbench1", fromDefaultBranch: true, DateTime.UtcNow, default);
            // Somebody pushed "theirs" on top of workbench1; the workbench then added HeadSha on top of that.
            await WorkbenchPullRequestMergeService.RecordPushAsync(ctx, TestDb.DefaultOrgId, Repository,
                RepositoryFilesService.Branch, Number, "theirs", HeadSha, fromDefaultBranch: false, DateTime.UtcNow, default);
        }
        var api = Api(RepositoryFilesService.Branch);

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.NotWorkbenchCommit);
    }

    [Fact]
    public async Task A_workbench_commit_built_on_its_own_stays_trusted()
    {
        await ConfigureAsync(workspaceFiles: true);
        await using (var ctx = _db.NewContext())
        {
            await WorkbenchPullRequestMergeService.RecordPushAsync(ctx, TestDb.DefaultOrgId, Repository,
                RepositoryFilesService.Branch, Number, "main1", "workbench1", fromDefaultBranch: true, DateTime.UtcNow, default);
            await WorkbenchPullRequestMergeService.RecordPushAsync(ctx, TestDb.DefaultOrgId, Repository,
                RepositoryFilesService.Branch, Number, "workbench1", HeadSha, fromDefaultBranch: false, DateTime.UtcNow, default);
        }
        var api = Api(RepositoryFilesService.Branch);

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Merged);
    }

    [Fact]
    public async Task Another_organisations_record_does_not_count()
    {
        await ConfigureAsync(workspaceFiles: true);
        await using (var ctx = _db.NewContext())
        {
            var other = new Organization { Name = "Other " + Guid.NewGuid().ToString("N")[..8], Slug = "other-" + Guid.NewGuid().ToString("N")[..8] };
            ctx.Organizations.Add(other);
            await ctx.SaveChangesAsync();
            ctx.GitHubWorkbenchBranchHeads.Add(new GitHubWorkbenchBranchHead
            {
                OrganizationId = other.Id, Repository = Repository, Branch = RepositoryFilesService.Branch,
                PullRequestNumber = Number, HeadSha = HeadSha, Trusted = true, UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        var api = Api(RepositoryFilesService.Branch);

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.NotWorkbenchCommit);
    }

    [Fact]
    public async Task A_pull_request_the_repositorys_rules_still_block_stays_open()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch, mergeableState: "blocked");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Blocked);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task A_pull_request_whose_commit_statuses_cannot_be_read_stays_open_and_says_why()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Get, $"/repos/{Repository}/commits/{HeadSha}/status", HttpStatusCode.Forbidden,
            """{"message":"Resource not accessible by integration"}""");
        using var logs = new CapturingLoggerProvider();
        var scheduler = NewScheduler(api, logs);

        (await scheduler.SweepAsync(default)).Should().Be(0);
        await scheduler.SweepAsync(default);

        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
        logs.Messages.Where(m => m.StartsWith("Information: Left the workbench's pull request")).Should().ContainSingle()
            .Which.Should().Contain("Commit statuses: Read");
        logs.Messages.Should().NotContain(m => m.StartsWith("Warning:"));
        await using var ctx = _db.NewContext();
        (await ctx.GitHubWorkbenchBranchHeads.AnyAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_rate_limited_status_read_is_not_reported_as_a_missing_permission()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Get, $"/repos/{Repository}/commits/{HeadSha}/status", HttpStatusCode.Forbidden,
            """{"message":"API rate limit exceeded for installation ID 42."}""");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Refused);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task The_sweep_logs_again_when_the_reason_changes()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        using var logs = new CapturingLoggerProvider();
        var api = Api(RepositoryFilesService.Branch, mergeableState: "blocked");
        var scheduler = NewScheduler(api, logs);
        await scheduler.SweepAsync(default);

        api.On(HttpMethod.Get, $"/repos/{Repository}/pulls/{Number}", HttpStatusCode.OK,
            PullJson(RepositoryFilesService.Branch, Repository, HeadSha, "false", "dirty"));
        await scheduler.SweepAsync(default);

        logs.Messages.Where(m => m.StartsWith("Information: Left the workbench's pull request")).Should().HaveCount(2)
            .And.Contain(m => m.Contains("conflicts"));
    }

    [Fact]
    public async Task A_pull_request_moved_to_another_base_stays_open()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch, baseRef: "release");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.NotTargetingDefaultBranch);
    }

    [Fact]
    public async Task More_checks_than_were_read_keeps_it_open()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch, totalCount: 150);

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.OtherChecksNotPassed);
    }

    [Fact]
    public async Task The_sweep_needs_the_workbenchs_own_green_check_on_the_commit()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch, ourCheck: false);

        await using var ctx = _db.NewContext();
        var outcome = await NewService(ctx, api).TryMergeAsync(InstallationId, Repository, Number, HeadSha, fromSweep: true);

        outcome.Should().Be(WorkbenchMergeOutcome.OtherChecksNotPassed);
    }

    [Fact]
    public async Task A_merge_forgets_the_branch()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);

        await TryMergeAsync(Api(RepositoryFilesService.Branch));

        await using var ctx = _db.NewContext();
        (await ctx.GitHubWorkbenchBranchHeads.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_merge_deletes_the_workbenchs_branch_so_the_next_update_starts_on_the_plain_name()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Merged);

        var delete = api.Credentials.Single(c => c.Call.StartsWith("DELETE"));
        delete.Call.Should().EndWith($"/repos/{Repository}/git/refs/heads/aldt/workspace-files");
        delete.Token.Should().Be(InstallationToken);
        api.Calls.FindIndex(c => c.StartsWith("DELETE")).Should().BeGreaterThan(api.Calls.FindIndex(c => c.StartsWith("PUT")),
            "the branch goes only once the merge has happened");
    }

    [Fact]
    public async Task A_numbered_workspace_files_branch_is_merged_and_deleted()
    {
        // The update steps to -2 when the plain branch is still there; that one is the
        // workbench's too, and has to merge on its own like the first.
        const string branch = RepositoryFilesService.Branch + "-2";
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(branch);
        var api = Api(branch);

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Merged);

        api.Calls.Should().ContainSingle(c => c.StartsWith("DELETE"))
            .Which.Should().EndWith($"/git/refs/heads/{branch}");
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_branch_that_cannot_be_deleted_still_counts_as_merged(HttpStatusCode status)
    {
        // 422 is GitHub's answer when the repository already deleted the branch itself;
        // anything else is logged and left, since the merge is what mattered.
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Delete, $"/repos/{Repository}/git/refs/heads/", status, """{"message":"Reference does not exist"}""");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Merged);

        await using var ctx = _db.NewContext();
        (await ctx.GitHubWorkbenchBranchHeads.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_pull_request_left_open_keeps_its_branch()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Put, $"/repos/{Repository}/pulls/{Number}/merge", HttpStatusCode.MethodNotAllowed,
            """{"message":"Pull Request is not mergeable"}""");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Refused);
        api.Calls.Should().NotContain(c => c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Another_branch_is_never_merged()
    {
        await ConfigureAsync(versionUpdates: true, workspaceFiles: true);
        var api = Api("feature/new-report");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.NotWorkbenchPullRequest);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task A_fork_with_the_same_branch_name_is_never_merged()
    {
        await ConfigureAsync(workspaceFiles: true);
        var api = Api(RepositoryFilesService.Branch, headRepository: "stranger/customer-app");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.NotWorkbenchPullRequest);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task A_pull_request_with_conflicts_stays_open()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch, mergeable: "false", mergeableState: "dirty");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Conflicts);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task It_waits_while_GitHub_is_still_working_out_whether_it_merges()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.OnSequence(HttpMethod.Get, $"/repos/{Repository}/pulls/{Number}",
            (HttpStatusCode.OK, PullJson(RepositoryFilesService.Branch, Repository, HeadSha, "null", "unknown")),
            (HttpStatusCode.OK, PullJson(RepositoryFilesService.Branch, Repository, HeadSha, "true", "clean")));

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Merged);
    }

    [Fact]
    public async Task A_commit_pushed_after_the_build_is_not_merged()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch, headSha: "def456");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.HeadMoved);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Theory]
    [InlineData("in_progress", null)]
    [InlineData("completed", "failure")]
    public async Task Another_check_that_has_not_passed_keeps_it_open(string status, string? conclusion)
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var other = conclusion is null
            ? $$"""{"id":2,"name":"CI / test","status":"{{status}}","conclusion":null}"""
            : $$"""{"id":2,"name":"CI / test","status":"{{status}}","conclusion":"{{conclusion}}"}""";
        var api = Api(RepositoryFilesService.Branch, extraCheckRun: other);

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.OtherChecksNotPassed);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task A_failing_commit_status_keeps_it_open()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Get, $"/repos/{Repository}/commits/{HeadSha}/status", HttpStatusCode.OK,
            """{"state":"failure","total_count":1}""");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.OtherChecksNotPassed);
    }

    [Fact]
    public async Task The_repositorys_own_merge_method_is_used_when_squash_is_not_allowed()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Get, $"/repos/{Repository}", HttpStatusCode.OK,
            """{"default_branch":"main","allow_squash_merge":false,"allow_merge_commit":true,"allow_rebase_merge":true}""");

        await TryMergeAsync(api);

        JsonDocument.Parse(api.Bodies.Single(b => b.Call.StartsWith("PUT")).Body).RootElement
            .GetProperty("merge_method").GetString().Should().Be("merge");
    }

    [Fact]
    public async Task A_merge_GitHub_refuses_leaves_it_open_without_throwing()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Put, $"/repos/{Repository}/pulls/{Number}/merge", HttpStatusCode.MethodNotAllowed,
            """{"message":"Required status check \"build\" is expected."}""");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Refused);
    }

    [Fact]
    public async Task Settings_round_trip_and_start_off()
    {
        await using (var ctx = _db.NewContext())
        {
            var service = NewService(ctx, new FakeGitHubApi());
            (await service.GetSettingsAsync()).Should().Be(new WorkbenchAutoMergeSettings(false, false));
            await service.SaveSettingsAsync(new WorkbenchAutoMergeSettings(true, false));
        }

        await using var read = _db.NewContext();
        (await NewService(read, new FakeGitHubApi()).GetSettingsAsync())
            .Should().Be(new WorkbenchAutoMergeSettings(true, false));
    }

    [Theory]
    [InlineData("aldt/workspace-files", WorkbenchPullRequestKind.WorkspaceFiles)]
    [InlineData("aldt/bump-bc-27.0", WorkbenchPullRequestKind.VersionUpdate)]
    [InlineData("aldt/bump-bc-27.0-2", WorkbenchPullRequestKind.VersionUpdate)]
    [InlineData("aldt/workspace-files-2", WorkbenchPullRequestKind.WorkspaceFiles)]
    [InlineData("aldt/workspace-files-12", WorkbenchPullRequestKind.WorkspaceFiles)]
    [InlineData("aldt/workspace-files-old", WorkbenchPullRequestKind.None)]
    [InlineData("aldt/workspace-files-", WorkbenchPullRequestKind.None)]
    [InlineData("aldt/workspace-files-02", WorkbenchPullRequestKind.None)]
    [InlineData("aldt/workspace-files-2-mine", WorkbenchPullRequestKind.None)]
    [InlineData("main", WorkbenchPullRequestKind.None)]
    public void Branches_are_classified_by_the_names_the_workbench_gives_them(string branch, WorkbenchPullRequestKind kind) =>
        WorkbenchPullRequestMergeService.Classify(branch).Should().Be(kind);

    [Fact]
    public async Task The_sweep_merges_a_pull_request_whose_other_checks_finished_after_the_build()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);

        (await NewScheduler(api).SweepAsync(default)).Should().Be(1);
        api.Calls.Should().Contain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task The_sweep_forgets_a_pull_request_that_was_closed()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Get, $"/repos/{Repository}/pulls/{Number}", HttpStatusCode.OK,
            """{"state":"closed","merged":false,"head":{"ref":"aldt/workspace-files","sha":"abc123"}}""");

        await NewScheduler(api).SweepAsync(default);

        await using var ctx = _db.NewContext();
        (await ctx.GitHubWorkbenchBranchHeads.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task The_sweep_asks_nothing_while_the_setting_is_off()
    {
        await ConfigureAsync();
        await RecordHeadAsync(RepositoryFilesService.Branch);
        var api = Api(RepositoryFilesService.Branch);

        (await NewScheduler(api).SweepAsync(default)).Should().Be(0);
        api.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_sweep_logs_why_a_pull_request_stays_open_once_per_reason()
    {
        await ConfigureAsync(workspaceFiles: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        using var logs = new CapturingLoggerProvider();
        var blocked = Api(RepositoryFilesService.Branch, mergeableState: "blocked");
        var scheduler = NewScheduler(blocked, logs);

        await scheduler.SweepAsync(default);
        await scheduler.SweepAsync(default);

        logs.Messages.Where(m => m.StartsWith("Information: Left the workbench's pull request")).Should().ContainSingle()
            .Which.Should().Contain("the repository's rules do not allow it yet");
    }

    [Fact]
    public async Task The_sweep_says_when_the_kind_of_pull_request_is_turned_off()
    {
        await ConfigureAsync(versionUpdates: true);
        await RecordHeadAsync(RepositoryFilesService.Branch);
        using var logs = new CapturingLoggerProvider();

        (await NewScheduler(Api(RepositoryFilesService.Branch), logs).SweepAsync(default)).Should().Be(0);

        logs.Messages.Should().Contain(m => m.StartsWith("Information: Left the workbench's pull request")
            && m.Contains("merging workspace files pull requests is turned off"));
    }

    private WorkbenchPullRequestMergeScheduler NewScheduler(FakeGitHubApi api, CapturingLoggerProvider? logs = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddScoped(sp =>
        {
            var ctx = sp.GetRequiredService<Data.AppDbContext>();
            return NewService(ctx, api, logs);
        });
        services.AddScoped(sp =>
        {
            var ctx = sp.GetRequiredService<Data.AppDbContext>();
            var client = _db.NewGitHubAppClient(ctx, api);
            return _db.NewGitHubConnectionService(ctx, _db.NewGitHubAccessService(ctx, client));
        });
        return new WorkbenchPullRequestMergeScheduler(
            services.BuildServiceProvider(), TimeProvider.System,
            logs is null
                ? NullLogger<WorkbenchPullRequestMergeScheduler>.Instance
                : new LoggerFactory([logs]).CreateLogger<WorkbenchPullRequestMergeScheduler>(),
            new ALDevToolbox.Services.Workers.WorkerHeartbeatRegistry());
    }

    private async Task<WorkbenchMergeOutcome> TryMergeAsync(FakeGitHubApi api)
    {
        await using var ctx = _db.NewContext();
        return await NewService(ctx, api).TryMergeAsync(InstallationId, Repository, Number, HeadSha);
    }

    private WorkbenchPullRequestMergeService NewService(Data.AppDbContext ctx, FakeGitHubApi api, CapturingLoggerProvider? logs = null) =>
        new(ctx, _db.OrgContext, _db.NewGitHubAppClient(ctx, api, logs: logs), _db.NewOrganizationConfigService(ctx),
            logs is null
                ? NullLogger<WorkbenchPullRequestMergeService>.Instance
                : new LoggerFactory([logs]).CreateLogger<WorkbenchPullRequestMergeService>())
        {
            MergeablePollDelay = TimeSpan.Zero,
        };

    private async Task ConfigureAsync(bool versionUpdates = false, bool workspaceFiles = false)
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
        await using var ctx = _db.NewContext();
        var row = await ctx.OrganizationSettings.FirstOrDefaultAsync(s => s.OrganizationId == TestDb.DefaultOrgId);
        if (row is null)
        {
            row = new OrganizationSettings { OrganizationId = TestDb.DefaultOrgId, UpdatedAt = DateTime.UtcNow };
            ctx.OrganizationSettings.Add(row);
        }
        row.AutoMergeVersionUpdates = versionUpdates;
        row.AutoMergeWorkspaceFiles = workspaceFiles;
        row.GitHubInstallationId = InstallationId;
        row.GitHubOrgLogin = "cronus-dk";
        row.GitHubConnectedAt = DateTime.UtcNow;
        await ctx.SaveChangesAsync();
    }

    private async Task RecordHeadAsync(string branch, string sha = HeadSha)
    {
        await using var ctx = _db.NewContext();
        await WorkbenchPullRequestMergeService.RecordPushAsync(
            ctx, TestDb.DefaultOrgId, Repository, branch, Number, "main1", sha, fromDefaultBranch: true, DateTime.UtcNow, default);
    }

    /// <summary>Everything green: our own check run passed, GitHub sees no conflicts.</summary>
    private static FakeGitHubApi Api(
        string headRef,
        string headRepository = Repository,
        string headSha = HeadSha,
        string mergeable = "true",
        string mergeableState = "clean",
        string? extraCheckRun = null,
        string baseRef = "main",
        int totalCount = 0,
        bool ourCheck = true)
    {
        var ours = ourCheck
            ? """{"id":1,"name":"AL Workbench / Build","status":"completed","conclusion":"success"}"""
            : """{"id":1,"name":"CI / lint","status":"completed","conclusion":"success"}""";
        var runs = extraCheckRun is null ? ours : ours + "," + extraCheckRun;
        var total = totalCount > 0 ? totalCount : extraCheckRun is null ? 1 : 2;
        return new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson(InstallationToken))
            .On(HttpMethod.Get, $"/repos/{Repository}/pulls/{Number}", HttpStatusCode.OK,
                PullJson(headRef, headRepository, headSha, mergeable, mergeableState, baseRef))
            .On(HttpMethod.Get, $"/repos/{Repository}/commits/{HeadSha}/check-runs", HttpStatusCode.OK,
                $$"""{"total_count":{{total}},"check_runs":[{{runs}}]}""")
            .On(HttpMethod.Get, $"/repos/{Repository}/commits/{HeadSha}/status", HttpStatusCode.OK,
                """{"state":"pending","total_count":0}""")
            .On(HttpMethod.Get, $"/repos/{Repository}", HttpStatusCode.OK,
                """{"default_branch":"main","allow_squash_merge":true,"allow_merge_commit":true,"allow_rebase_merge":true}""")
            .On(HttpMethod.Put, $"/repos/{Repository}/pulls/{Number}/merge", HttpStatusCode.OK,
                """{"merged":true}""")
            .On(HttpMethod.Delete, $"/repos/{Repository}/git/refs/heads/", HttpStatusCode.NoContent);
    }

    private static string PullJson(string headRef, string headRepository, string headSha, string mergeable, string mergeableState, string baseRef = "main") =>
        $"{{\"number\":{Number},\"base\":{{\"ref\":\"{baseRef}\"}},\"state\":\"open\",\"merged\":false,\"mergeable\":{mergeable},\"mergeable_state\":\"{mergeableState}\","
        + $"\"head\":{{\"ref\":\"{headRef}\",\"sha\":\"{headSha}\",\"repo\":{{\"full_name\":\"{headRepository}\"}}}}}}";
}
