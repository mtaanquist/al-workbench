using System.Net;
using System.Text.Json;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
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
        await RecordVersionUpdateAsync();
        var api = Api(DependencyDriftService.BranchPrefix + "27.0");

        var outcome = await TryMergeAsync(api);

        outcome.Should().Be(WorkbenchMergeOutcome.TurnedOff);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task A_recorded_version_update_is_merged()
    {
        await ConfigureAsync(versionUpdates: true);
        await RecordVersionUpdateAsync();
        var api = Api(DependencyDriftService.BranchPrefix + "27.0");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Merged);
    }

    [Fact]
    public async Task A_version_update_branch_the_workbench_did_not_record_is_left_alone()
    {
        await ConfigureAsync(versionUpdates: true);
        var api = Api(DependencyDriftService.BranchPrefix + "27.0");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.NotWorkbenchPullRequest);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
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
        var api = Api(RepositoryFilesService.Branch, mergeable: "false", mergeableState: "dirty");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.Conflicts);
        api.Calls.Should().NotContain(c => c.StartsWith("PUT"));
    }

    [Fact]
    public async Task It_waits_while_GitHub_is_still_working_out_whether_it_merges()
    {
        await ConfigureAsync(workspaceFiles: true);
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
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Get, $"/repos/{Repository}/commits/{HeadSha}/status", HttpStatusCode.OK,
            """{"state":"failure","total_count":1}""");

        (await TryMergeAsync(api)).Should().Be(WorkbenchMergeOutcome.OtherChecksNotPassed);
    }

    [Fact]
    public async Task The_repositorys_own_merge_method_is_used_when_squash_is_not_allowed()
    {
        await ConfigureAsync(workspaceFiles: true);
        var api = Api(RepositoryFilesService.Branch);
        api.On(HttpMethod.Get, $"/repos/{Repository}", HttpStatusCode.OK,
            """{"allow_squash_merge":false,"allow_merge_commit":true,"allow_rebase_merge":true}""");

        await TryMergeAsync(api);

        JsonDocument.Parse(api.Bodies.Single(b => b.Call.StartsWith("PUT")).Body).RootElement
            .GetProperty("merge_method").GetString().Should().Be("merge");
    }

    [Fact]
    public async Task A_merge_GitHub_refuses_leaves_it_open_without_throwing()
    {
        await ConfigureAsync(workspaceFiles: true);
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
    [InlineData("aldt/workspace-files-old", WorkbenchPullRequestKind.None)]
    [InlineData("main", WorkbenchPullRequestKind.None)]
    public void Branches_are_classified_by_the_names_the_workbench_gives_them(string branch, WorkbenchPullRequestKind kind) =>
        WorkbenchPullRequestMergeService.Classify(branch).Should().Be(kind);

    private async Task<WorkbenchMergeOutcome> TryMergeAsync(FakeGitHubApi api)
    {
        await using var ctx = _db.NewContext();
        return await NewService(ctx, api).TryMergeAsync(InstallationId, Repository, Number, HeadSha);
    }

    private WorkbenchPullRequestMergeService NewService(Data.AppDbContext ctx, FakeGitHubApi api) =>
        new(ctx, _db.OrgContext, _db.NewGitHubAppClient(ctx, api), _db.NewOrganizationConfigService(ctx),
            NullLogger<WorkbenchPullRequestMergeService>.Instance)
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
        await ctx.SaveChangesAsync();
    }

    private async Task RecordVersionUpdateAsync()
    {
        await using var ctx = _db.NewContext();
        ctx.GitHubUpdatePullRequests.Add(new GitHubUpdatePullRequest
        {
            OrganizationId = TestDb.DefaultOrgId,
            Repository = Repository,
            Version = "27.0",
            PullRequestNumber = Number,
            HtmlUrl = $"https://github.com/{Repository}/pull/{Number}",
            OpenedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>Everything green: our own check run passed, GitHub sees no conflicts.</summary>
    private static FakeGitHubApi Api(
        string headRef,
        string headRepository = Repository,
        string headSha = HeadSha,
        string mergeable = "true",
        string mergeableState = "clean",
        string? extraCheckRun = null)
    {
        var ours = """{"id":1,"name":"AL Workbench / CRONUS","status":"completed","conclusion":"success"}""";
        var runs = extraCheckRun is null ? ours : ours + "," + extraCheckRun;
        return new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson(InstallationToken))
            .On(HttpMethod.Get, $"/repos/{Repository}/pulls/{Number}", HttpStatusCode.OK,
                PullJson(headRef, headRepository, headSha, mergeable, mergeableState))
            .On(HttpMethod.Get, $"/repos/{Repository}/commits/{HeadSha}/check-runs", HttpStatusCode.OK,
                $$"""{"total_count":2,"check_runs":[{{runs}}]}""")
            .On(HttpMethod.Get, $"/repos/{Repository}/commits/{HeadSha}/status", HttpStatusCode.OK,
                """{"state":"pending","total_count":0}""")
            .On(HttpMethod.Get, $"/repos/{Repository}", HttpStatusCode.OK,
                """{"allow_squash_merge":true,"allow_merge_commit":true,"allow_rebase_merge":true}""")
            .On(HttpMethod.Put, $"/repos/{Repository}/pulls/{Number}/merge", HttpStatusCode.OK,
                """{"merged":true}""");
    }

    private static string PullJson(string headRef, string headRepository, string headSha, string mergeable, string mergeableState) =>
        $"{{\"number\":{Number},\"state\":\"open\",\"merged\":false,\"mergeable\":{mergeable},\"mergeable_state\":\"{mergeableState}\","
        + $"\"head\":{{\"ref\":\"{headRef}\",\"sha\":\"{headSha}\",\"repo\":{{\"full_name\":\"{headRepository}\"}}}}}}";
}
