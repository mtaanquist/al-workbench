using System.Security.Cryptography;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Endpoints;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Account;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Services.Organizations;
using ALDevToolbox.Tests.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// Building on push (#1079): which pipelines a GitHub push builds, and the whole
/// path from a replayed delivery through <see cref="GitHubPullRequestBuildWorker"/>
/// to a queued build that runs as the person who turned it on.
/// </summary>
public sealed class PushBuildTests : IDisposable
{
    private const long ConnectedInstallation = 42;

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    // --- Which pipelines a push builds ---------------------------------------

    [Fact]
    public async Task A_push_to_the_watched_branch_is_due_with_the_pushed_repository_and_the_person()
    {
        var owner = await SeedUserAsync();
        var (repositoryId, pipelineId) = await SeedSolutionAsync(owner, branch: "main");

        var due = await ListDueAsync(Push());

        due.Should().ContainSingle().Which.Should().Be(new PushBuildDue(pipelineId, repositoryId, owner, null));
    }

    [Fact]
    public async Task A_pipeline_without_a_branch_builds_pushes_to_the_default_branch_only()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: null);

        (await ListDueAsync(Push())).Should().ContainSingle().Which.PipelineId.Should().Be(pipelineId);
        (await ListDueAsync(Push(branch: "feature/vat"))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_push_to_another_branch_or_a_pipeline_that_does_not_build_on_push_is_not_due()
    {
        var owner = await SeedUserAsync();
        await SeedSolutionAsync(owner, branch: "release/25.0");
        await SeedSolutionAsync(owner, branch: "main", buildOnPush: false);

        (await ListDueAsync(Push())).Should().BeEmpty();
    }

    [Fact]
    public async Task A_push_to_a_disabled_pipeline_is_not_due()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        await using (var ctx = _db.NewContext())
        {
            await ctx.OePipelines.Where(p => p.Id == pipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.DisabledAt, DateTime.UtcNow));
        }

        (await ListDueAsync(Push())).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_forced_push_or_a_deleted_branch_builds_nothing(bool forced, bool deleted)
    {
        var owner = await SeedUserAsync();
        await SeedSolutionAsync(owner, branch: "main");
        var push = Push(forced: forced, deleted: deleted);

        PushBuildService.IsBuildable(push).Should().BeFalse();
        (await ListDueAsync(push)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pipeline_whose_person_is_gone_is_due_with_the_reason()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        await using (var ctx = _db.NewContext())
        {
            await ctx.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, UserStatus.Disabled));
        }

        var due = (await ListDueAsync(Push())).Should().ContainSingle().Subject;

        due.PipelineId.Should().Be(pipelineId);
        due.UserId.Should().BeNull();
        due.Blocked.Should().Be(AutomatedBuilds.NoOwnerMessage);
    }

    [Fact]
    public async Task A_commit_already_built_on_push_is_not_due_again()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        await using (var ctx = _db.NewContext())
        {
            var projectId = await ctx.OePipelines.Where(p => p.Id == pipelineId).Select(p => p.ProjectId).SingleAsync();
            ctx.OeProjectBuilds.Add(new OeProjectBuild
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipelineId,
                Trigger = ProjectBuildTrigger.Push, HeadSha = GitHubWebhookPayloads.After,
                Status = ProjectBuildStatus.Ready, StartedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        (await ListDueAsync(Push())).Should().BeEmpty("GitHub redelivering a push does not build it twice");
    }

    /// <summary>
    /// A waiting push build refused because someone else took the automatic builds over
    /// never built its commit, so a redelivery of that push builds it as the new person
    /// (#1551). A build that failed on its own merits still counts as built.
    /// </summary>
    [Theory]
    [InlineData("Someone else took over this pipeline's automatic builds before this build started.", true)]
    [InlineData("The compiler reported 3 errors.", false)]
    public async Task A_commit_whose_push_build_was_refused_at_pickup_is_due_again(string failure, bool due)
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        await using (var ctx = _db.NewContext())
        {
            var projectId = await ctx.OePipelines.Where(p => p.Id == pipelineId).Select(p => p.ProjectId).SingleAsync();
            ctx.OeProjectBuilds.Add(new OeProjectBuild
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipelineId,
                Trigger = ProjectBuildTrigger.Push, HeadSha = GitHubWebhookPayloads.After,
                Status = ProjectBuildStatus.Failed, FailureMessage = failure, StartedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        (await ListDueAsync(Push())).Should().HaveCount(due ? 1 : 0);
    }

    /// <summary>
    /// Every reason a waiting build is refused at pickup, not only a takeover: none of them
    /// built the commit, so the next delivery of that commit builds it (#1551).
    /// </summary>
    [Theory]
    [MemberData(nameof(PickupRefusals))]
    public async Task Any_pickup_refusal_leaves_the_commit_due(string refusal)
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        await using (var ctx = _db.NewContext())
        {
            var projectId = await ctx.OePipelines.Where(p => p.Id == pipelineId).Select(p => p.ProjectId).SingleAsync();
            ctx.OeProjectBuilds.Add(new OeProjectBuild
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipelineId,
                Trigger = ProjectBuildTrigger.Push, HeadSha = GitHubWebhookPayloads.After,
                Status = ProjectBuildStatus.Failed, FailureMessage = refusal, StartedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        (await ListDueAsync(Push())).Should().ContainSingle();
    }

    public static TheoryData<string> PickupRefusals() => new(ProjectBuildService.AutomationRefusals);

    [Fact]
    public async Task A_push_older_than_the_branch_head_already_recorded_is_not_due()
    {
        var owner = await SeedUserAsync();
        var (repositoryId, _) = await SeedSolutionAsync(owner, branch: "main");
        var push = Push();
        await using (var ctx = _db.NewContext())
        {
            ctx.OeRepositoryBranchHeads.Add(new OeRepositoryBranchHead
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectRepositoryId = repositoryId, Branch = "main",
                HeadSha = "4444444444444444444444444444444444444444", PushedAt = push.PushedAt.AddMinutes(1),
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        (await ListDueAsync(push)).Should().BeEmpty("a late or redelivered push must not build older code after newer");
    }

    // --- From the delivery to a queued build ---------------------------------

    [Fact]
    public async Task A_push_queues_a_build_of_the_pushed_commit_as_the_person_who_turned_it_on()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (repositoryId, pipelineId) = await SeedSolutionAsync(owner, branch: "main", blocked: "an old reason.");
        var builds = new ProjectBuildQueue();

        await NewWorker(builds).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        var build = await read.OeProjectBuilds.SingleAsync(b => b.PipelineId == pipelineId);
        build.Trigger.Should().Be(ProjectBuildTrigger.Push);
        build.StartedByUserId.Should().Be(owner);
        build.HeadSha.Should().Be(GitHubWebhookPayloads.After);
        build.HeadRepositoryId.Should().Be(repositoryId);
        builds.Reader.TryRead(out _).Should().BeTrue();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked
            .Should().BeNull("a build that started lifts the pause");
        (await read.OeRepositoryBranchHeads.CountAsync()).Should().Be(1, "the push is still recorded for freshness");
    }

    [Fact]
    public async Task Pushes_in_quick_succession_each_get_their_own_build_in_order()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var worker = NewWorker(new ProjectBuildQueue());
        var second = GitHubWebhookPayloads.Sha(77);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(Push(before: GitHubWebhookPayloads.After, after: second), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).OrderBy(b => b.Id).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal(GitHubWebhookPayloads.After, second);
    }

    [Fact]
    public async Task A_push_pauses_building_when_the_person_has_nothing_to_clone_with()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");

        await NewWorker(new ProjectBuildQueue()).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AnyAsync()).Should().BeFalse();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked
            .Should().Be(ProjectBuildImporter.NothingToCloneWithOnPush(RepositoryProvider.GitHub));
    }

    [Fact]
    public async Task A_push_pauses_building_when_the_person_can_no_longer_manage_the_solution()
    {
        await ConnectAsync();
        var solutionOwner = await SeedUserAsync("owner@cronus.test");
        var former = await SeedUserAsync("former@cronus.test", UserRole.User);
        await GiveTokenAsync(former);
        var (_, pipelineId) = await SeedSolutionAsync(former, branch: "main", projectOwner: solutionOwner);

        await NewWorker(new ProjectBuildQueue()).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AnyAsync()).Should().BeFalse();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked
            .Should().Be(AutomatedBuilds.NoAccessMessage);
    }

    // --- The GitHub App builds, on the standing of the person who turned it on (#1990) ---

    private const string Repo = "cronus-dk/customer-app";

    /// <summary>
    /// Connects <paramref name="userId"/>'s GitHub account (id 4711, cronus-dev), then
    /// lets its token lapse with nothing to renew it: the account is still the one
    /// linked, and nothing can be done as the person any more.
    /// </summary>
    private async Task LinkWithADeadTokenAsync(int userId)
    {
        var previous = _db.OrgContext.CurrentUserId;
        _db.OrgContext.CurrentUserId = userId;
        try
        {
            var oauth = new FakeGitHubApi()
                .On(HttpMethod.Post, "login/oauth/access_token", System.Net.HttpStatusCode.OK, FakeGitHubApi.TokenJson())
                .On(HttpMethod.Get, "/user", System.Net.HttpStatusCode.OK, FakeGitHubApi.UserJson());
            await using var ctx = _db.NewContext();
            await _db.NewGitHubAccessService(ctx, _db.NewGitHubAppClient(ctx, oauth)).LinkAsync("the-code");
            await ctx.UserExternalLogins.ExecuteUpdateAsync(s => s
                .SetProperty(l => l.AccessTokenExpiresAt, DateTime.UtcNow.AddDays(-1))
                .SetProperty(l => l.RefreshTokenEncrypted, (string?)null));
        }
        finally
        {
            _db.OrgContext.CurrentUserId = previous;
        }
    }

    /// <summary>A GitHub whose installation can mint a token.</summary>
    private static FakeGitHubApi InstallationApi() =>
        new FakeGitHubApi().On(HttpMethod.Post, $"/app/installations/{ConnectedInstallation}/access_tokens",
            System.Net.HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson());

    [Theory]
    [InlineData("read")]
    [InlineData("write")]
    public async Task A_push_is_built_with_the_GitHub_App_when_the_person_can_still_read_the_repository(string permission)
    {
        // No build token, and a personal token that no longer works: before #1990 this paused.
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await LinkWithADeadTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main", blocked: "an old reason.");
        var api = InstallationApi().LinkedAccountCan(permission, Repo);
        var builds = new ProjectBuildQueue();

        await NewWorker(builds, api).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        var build = await read.OeProjectBuilds.SingleAsync(b => b.PipelineId == pipelineId);
        (build.Trigger, build.StartedByUserId).Should().Be((ProjectBuildTrigger.Push, owner), "the person is still who the build is started by");
        builds.Reader.TryRead(out _).Should().BeTrue();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked.Should().BeNull();
        api.Credentials.Where(c => c.Call.Contains("/collaborators/")).Should().ContainSingle()
            .Which.Token.Should().Be("ghs_installation");
    }

    [Fact]
    public async Task A_push_pauses_building_when_GitHub_says_the_person_can_no_longer_open_the_repository()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await LinkWithADeadTokenAsync(owner);
        // A build token does not stand in for the answer: GitHub said no about this person.
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var api = InstallationApi().LinkedAccountCan("none", Repo);

        await NewWorker(new ProjectBuildQueue(), api).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AnyAsync()).Should().BeFalse();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked
            .Should().Be("alice@cronus.test no longer has access on GitHub.", "the pause names the person (#1990)");
    }

    [Fact]
    public async Task A_push_is_not_built_and_nothing_is_paused_when_GitHub_cannot_be_asked_about_the_person()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await LinkWithADeadTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main", blocked: "an old reason.");
        var api = InstallationApi()
            .On(HttpMethod.Get, "/user/4711", System.Net.HttpStatusCode.OK, FakeGitHubApi.UserJson())
            .On(HttpMethod.Get, $"/repos/{Repo}/collaborators/", FakeGitHubApi.Unreachable);

        await NewWorker(new ProjectBuildQueue(), api).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AnyAsync()).Should().BeFalse("no answer is never access");
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked
            .Should().Be("an old reason.", "no answer neither pauses nor lifts a pause");
    }

    /// <summary>
    /// A minute's trouble at GitHub must not leave the commit unbuilt until somebody
    /// pushes again: the push is put back once, and only once.
    /// </summary>
    [Fact]
    public async Task A_push_GitHub_could_not_answer_for_is_put_back_on_the_queue_once()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await LinkWithADeadTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var unreachable = InstallationApi()
            .On(HttpMethod.Get, "/user/4711", System.Net.HttpStatusCode.OK, FakeGitHubApi.UserJson())
            .On(HttpMethod.Get, $"/repos/{Repo}/collaborators/", FakeGitHubApi.Unreachable);
        var queue = new GitHubWebhookQueue();
        var worker = NewWorker(new ProjectBuildQueue(), unreachable, queue);
        worker.SkippedPushRetryDelay = TimeSpan.Zero;

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.PendingPushRetry;

        queue.Backlog.Should().Be(1);
        queue.Reader.TryRead(out var again).Should().BeTrue();
        var retry = again.Should().BeOfType<GitHubPushJob>().Subject;
        retry.Retried.Should().BeTrue();
        retry.HeadSha.Should().Be(Push().HeadSha);

        // Still no answer on the retry: it is left for the next push.
        await worker.RunOneAsync(retry, CancellationToken.None);
        await worker.PendingPushRetry;
        queue.Backlog.Should().Be(0, "a push is put back once, not for as long as GitHub is down");

        // GitHub is back by the time another worker picks the retry up: the commit is built.
        var healthy = NewWorker(new ProjectBuildQueue(), InstallationApi().LinkedAccountCan("read", Repo));
        await healthy.RunOneAsync(retry, CancellationToken.None);
        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.CountAsync(b => b.PipelineId == pipelineId && b.HeadSha == retry.HeadSha)).Should().Be(1);
    }

    [Fact]
    public async Task A_push_is_not_built_and_building_on_push_is_paused_when_the_GitHub_App_is_no_longer_installed()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await LinkWithADeadTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var api = new FakeGitHubApi().On(HttpMethod.Post, $"/app/installations/{ConnectedInstallation}/access_tokens",
            System.Net.HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
        var queue = new GitHubWebhookQueue();
        var worker = NewWorker(new ProjectBuildQueue(), api, queue);
        worker.SkippedPushRetryDelay = TimeSpan.Zero;

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.PendingPushRetry;

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AnyAsync()).Should().BeFalse();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked
            .Should().Be(AutomatedBuilds.AppNotInstalledMessage, "asking again gets the same refusal, so it is said rather than skipped");
        queue.Backlog.Should().Be(0, "a standing refusal is not retried");
    }

    [Fact]
    public async Task Losing_the_repositories_the_GitHub_App_covers_does_not_pause_while_another_still_builds_with_the_persons_token()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await LinkWithADeadTokenAsync(owner);
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        await using (var ctx = _db.NewContext())
        {
            var projectId = await ctx.OePipelines.Where(p => p.Id == pipelineId).Select(p => p.ProjectId).SingleAsync();
            ctx.OeProjectRepositories.Add(new OeProjectRepository
            {
                OrganizationId = TestDb.DefaultOrgId,
                ProjectId = projectId,
                Url = "https://github.com/customer-org/their-app",
                Provider = RepositoryProvider.GitHub,
                DisplayName = "their-app",
                AccessConfirmedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        var api = InstallationApi().LinkedAccountCan("none", Repo);

        await NewWorker(new ProjectBuildQueue(), api).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.CountAsync(b => b.PipelineId == pipelineId)).Should().Be(1, "something is still buildable");
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked
            .Should().BeNull("\"no access to this solution's repositories\" would not be true");
    }

    [Fact]
    public async Task Losing_one_repository_of_several_still_builds_the_rest()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await LinkWithADeadTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        await using (var ctx = _db.NewContext())
        {
            var projectId = await ctx.OePipelines.Where(p => p.Id == pipelineId).Select(p => p.ProjectId).SingleAsync();
            ctx.OeProjectRepositories.Add(new OeProjectRepository
            {
                OrganizationId = TestDb.DefaultOrgId,
                ProjectId = projectId,
                Url = "https://github.com/cronus-dk/shared-library",
                Provider = RepositoryProvider.GitHub,
                DisplayName = "shared-library",
                AccessConfirmedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        var api = InstallationApi()
            .LinkedAccountCan("read", Repo)
            .LinkedAccountCan("none", "cronus-dk/shared-library");

        await NewWorker(new ProjectBuildQueue(), api).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.CountAsync(b => b.PipelineId == pipelineId)).Should().Be(1, "the build leaves that one repository out and says why");
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).BuildOnPushBlocked.Should().BeNull();
    }

    [Fact]
    public async Task A_repository_the_GitHub_App_cannot_see_still_builds_with_the_persons_own_token()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await LinkWithADeadTokenAsync(owner);
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var api = InstallationApi()
            .On(HttpMethod.Get, "/user/4711", System.Net.HttpStatusCode.OK, FakeGitHubApi.UserJson())
            .On(HttpMethod.Get, $"/repos/{Repo}/collaborators/", System.Net.HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");

        await NewWorker(new ProjectBuildQueue(), api).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.CountAsync(b => b.PipelineId == pipelineId)).Should().Be(1);
    }

    [Fact]
    public async Task One_pipelines_refusal_does_not_stop_the_others()
    {
        await ConnectAsync();
        var withToken = await SeedUserAsync("alice@cronus.test");
        var withoutToken = await SeedUserAsync("bob@cronus.test");
        await GiveTokenAsync(withToken);
        var (_, refused) = await SeedSolutionAsync(withoutToken, branch: "main");
        var (_, built) = await SeedSolutionAsync(withToken, branch: "main");

        await NewWorker(new ProjectBuildQueue()).RunOneAsync(Push(), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.CountAsync(b => b.PipelineId == built)).Should().Be(1);
        (await read.OeProjectBuilds.CountAsync(b => b.PipelineId == refused)).Should().Be(0);
        (await read.OePipelines.SingleAsync(p => p.Id == refused)).BuildOnPushBlocked.Should().NotBeNull();
    }

    // --- Documentation-only pushes ------------------------------------------

    [Theory]
    [InlineData("README.md", true)]
    [InlineData("docs/Setup.MD", true)]
    [InlineData("app/CHANGELOG.markdown", true)]
    [InlineData(".gitignore", true)]
    [InlineData("app/.gitignore", true)]
    [InlineData(".gitattributes", false)]
    [InlineData(".editorconfig", true)]
    [InlineData("LICENSE", true)]
    [InlineData(".github/CODEOWNERS", true)]
    [InlineData(".github/workflows/ci.yml", true)]
    [InlineData("app/src/Vat.Codeunit.al", false)]
    [InlineData("app/app.json", false)]
    [InlineData("app/Translations/Customer App.da-DK.xlf", false)]
    [InlineData("app/src/Customer.PermissionSet.al", false)]
    [InlineData("app/logo.png", false)]
    [InlineData(".vscode/settings.json", false)]
    [InlineData("app/.github/notes.txt", false)]
    [InlineData("README.md.al", false)]
    public void Documentation_is_told_from_what_the_build_compiles(string path, bool documentation) =>
        DocumentationPaths.IsDocumentation(path).Should().Be(documentation);

    [Fact]
    public void A_push_reads_as_documentation_only_when_every_file_it_touched_is()
    {
        Push(paths: ["README.md", ".gitignore"]).DocumentationOnly.Should().BeTrue();
        Push(paths: ["README.md", "app/src/Vat.Codeunit.al"]).DocumentationOnly.Should().BeFalse();
        Push().DocumentationOnly.Should().BeFalse();
    }

    [Fact]
    public void A_push_whose_payload_cannot_vouch_for_every_file_is_not_documentation_only()
    {
        Push(paths: ["README.md"], commitCount: GitHubWebhookEndpoints.ListedPushCommitLimit).DocumentationOnly
            .Should().BeFalse("a payload listing that many commits may have been cut short");
        Push(paths: ["README.md"], commitCount: GitHubWebhookEndpoints.ListedPushCommitLimit - 1).DocumentationOnly
            .Should().BeTrue();
        Push(paths: [], commitCount: 0).DocumentationOnly
            .Should().BeFalse("a new branch at an existing commit lists no commits at all");
        Push(paths: []).DocumentationOnly.Should().BeFalse("a commit that touched nothing is not documentation");

        var withoutFileLists = System.Text.Json.Nodes.JsonNode.Parse(GitHubWebhookPayloads.Push(paths: ["README.md"]))!;
        withoutFileLists["commits"]![0]!.AsObject().Remove("removed");
        GitHubWebhookEndpoints.TryReadPush(
                System.Text.Encoding.UTF8.GetBytes(withoutFileLists.ToJsonString()), "delivery", NullLogger.Instance)!
            .DocumentationOnly.Should().BeFalse();
    }

    [Fact]
    public async Task A_documentation_only_push_after_a_built_push_is_not_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var worker = NewWorker(new ProjectBuildQueue());
        var docs = GitHubWebhookPayloads.Sha(77);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: docs, paths: ["README.md", ".gitignore"], pushedAt: 1_790_000_060),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal([GitHubWebhookPayloads.After], "the documentation change compiles the same apps");
        (await read.OeRepositoryBranchHeads.SingleAsync()).HeadSha
            .Should().Be(docs, "the push is still recorded, so the branch head stays true");
    }

    [Fact]
    public async Task A_documentation_only_push_from_a_commit_no_build_covers_is_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var worker = NewWorker(new ProjectBuildQueue());

        // The push that changed code may still be on its way, and would be dropped as
        // older when it arrives; this push's build is the only one that carries it.
        await worker.RunOneAsync(Push(paths: ["README.md"]), CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal(GitHubWebhookPayloads.After);
    }

    [Fact]
    public async Task A_documentation_only_push_after_a_forced_push_is_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var worker = NewWorker(new ProjectBuildQueue());
        var docs = GitHubWebhookPayloads.Sha(77);

        await worker.RunOneAsync(Push(forced: true), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: docs, paths: ["README.md"], pushedAt: 1_790_000_060),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal([docs], "the forced push was left to a person, so its code is still unbuilt");
    }

    [Fact]
    public async Task A_documentation_only_push_after_a_failed_build_is_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var worker = NewWorker(new ProjectBuildQueue());
        var docs = GitHubWebhookPayloads.Sha(77);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjectBuilds.Where(b => b.PipelineId == pipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, ProjectBuildStatus.Failed));
        }
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: docs, paths: ["README.md"], pushedAt: 1_790_000_060),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).OrderBy(b => b.Id).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal(GitHubWebhookPayloads.After, docs);
    }

    [Fact]
    public async Task A_documentation_only_push_from_a_commit_a_manual_build_pinned_is_not_built()
    {
        var owner = await SeedUserAsync();
        var (repositoryId, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        await using (var ctx = _db.NewContext())
        {
            var build = new OeProjectBuild
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = (await ctx.OePipelines.SingleAsync(p => p.Id == pipelineId)).ProjectId,
                PipelineId = pipelineId, Status = ProjectBuildStatus.Ready, StartedAt = DateTime.UtcNow,
            };
            build.RepoCommits.Add(new OeProjectBuildRepoCommit
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectRepositoryId = repositoryId,
                RepoUrl = "https://github.com/cronus-dk/customer-app.git", RepoDisplayName = "customer-app",
                CommitHash = GitHubWebhookPayloads.Before,
            });
            ctx.OeProjectBuilds.Add(build);
            await ctx.SaveChangesAsync();
        }

        (await ListDueAsync(Push(paths: ["README.md"]))).Should().BeEmpty();
        (await ListDueAsync(Push())).Should().ContainSingle("a push that changed code still builds");
    }

    [Fact]
    public async Task A_redelivered_documentation_only_push_is_still_not_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var worker = NewWorker(new ProjectBuildQueue());
        var docs = Push(before: GitHubWebhookPayloads.After, after: GitHubWebhookPayloads.Sha(77), paths: ["README.md"], pushedAt: 1_790_000_060);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(docs, CancellationToken.None);
        await worker.RunOneAsync(docs, CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.CountAsync(b => b.PipelineId == pipelineId)).Should().Be(1);
    }

    // --- Pushes that change no extension ------------------------------------

    [Fact]
    public async Task A_push_that_changes_only_workspace_files_after_a_built_push_is_not_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var workspace = GitHubWebhookPayloads.Sha(77);
        var api = ApiWithExtensionIn("app", workspace);
        var worker = NewWorker(new ProjectBuildQueue(), api);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: workspace, paths: ["CRONUS.code-workspace", ".vscode/settings.json"], pushedAt: 1_790_000_060),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal([GitHubWebhookPayloads.After], "nothing a build compiles changed");
        api.Calls.Should().Contain(c => c.Contains($"/git/trees/{workspace}"));
    }

    [Fact]
    public async Task A_push_that_changes_an_extension_after_a_built_push_is_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var change = GitHubWebhookPayloads.Sha(77);
        var worker = NewWorker(new ProjectBuildQueue(), ApiWithExtensionIn("app", change));

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: change, paths: ["CRONUS.code-workspace", "app/src/Vat.Codeunit.al"], pushedAt: 1_790_000_060),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).OrderBy(b => b.Id).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal(GitHubWebhookPayloads.After, change);
    }

    [Fact]
    public async Task A_first_push_is_built_without_asking_GitHub_what_changed()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        await SeedSolutionAsync(owner, branch: "main");
        var api = ApiWithExtensionIn("app", GitHubWebhookPayloads.After);

        await NewWorker(new ProjectBuildQueue(), api)
            .RunOneAsync(Push(paths: ["CRONUS.code-workspace"]), CancellationToken.None);

        api.Calls.Should().NotContain(c => c.Contains("/git/trees/"),
            "no build covers the commit it started from, so nothing could be skipped");
    }

    // --- Merges that land one after another ---------------------------------

    [Fact]
    public async Task A_second_workspace_only_push_after_a_skipped_one_is_not_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var (first, second) = (GitHubWebhookPayloads.Sha(77), GitHubWebhookPayloads.Sha(78));
        var api = ApiWithExtensionIn("app", first)
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/git/trees/{second}", System.Net.HttpStatusCode.OK,
                TreeJson("app", second))
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/compare/{GitHubWebhookPayloads.After}...{second}",
                System.Net.HttpStatusCode.OK, CompareJson("ahead", "CRONUS.code-workspace", ".github/workflows/refresh-test.yml"));
        var worker = NewWorker(new ProjectBuildQueue(), api);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: first, paths: ["CRONUS.code-workspace"], pushedAt: 1_790_000_060),
            CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: first, after: second, paths: [".github/workflows/refresh-test.yml"], pushedAt: 1_790_000_120),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal([GitHubWebhookPayloads.After], "nothing a build compiles changed since the last build");
        api.Calls.Should().Contain(c => c.Contains($"/compare/{GitHubWebhookPayloads.After}...{second}"));
    }

    [Theory]
    [InlineData("ahead", "app/src/Vat.Codeunit.al")]
    [InlineData("diverged", "CRONUS.code-workspace")]
    [InlineData("behind", "CRONUS.code-workspace")]
    public async Task A_push_after_a_skipped_one_is_built_when_the_stretch_since_the_last_build_changed_an_extension_or_left_it(
        string status, string changed)
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var (first, second) = (GitHubWebhookPayloads.Sha(77), GitHubWebhookPayloads.Sha(78));
        var api = ApiWithExtensionIn("app", first)
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/git/trees/{second}", System.Net.HttpStatusCode.OK,
                TreeJson("app", second))
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/compare/{GitHubWebhookPayloads.After}...{second}",
                System.Net.HttpStatusCode.OK, CompareJson(status, changed));
        var worker = NewWorker(new ProjectBuildQueue(), api);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: first, paths: ["CRONUS.code-workspace"], pushedAt: 1_790_000_060),
            CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: first, after: second, paths: ["CRONUS.code-workspace"], pushedAt: 1_790_000_120),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).OrderBy(b => b.Id).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal(GitHubWebhookPayloads.After, second);
    }

    [Fact]
    public async Task A_push_after_a_skipped_one_that_is_identical_to_the_last_build_is_not_built()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var (first, second) = (GitHubWebhookPayloads.Sha(77), GitHubWebhookPayloads.Sha(78));
        var api = ApiWithExtensionIn("app", first)
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/git/trees/{second}", System.Net.HttpStatusCode.OK,
                TreeJson("app", second))
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/compare/{GitHubWebhookPayloads.After}...{second}",
                System.Net.HttpStatusCode.OK, """{"status":"identical","ahead_by":0}""");
        var worker = NewWorker(new ProjectBuildQueue(), api);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: first, paths: ["CRONUS.code-workspace"], pushedAt: 1_790_000_060),
            CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: first, after: second, paths: ["CRONUS.code-workspace"], pushedAt: 1_790_000_120),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal([GitHubWebhookPayloads.After]);
    }

    [Fact]
    public async Task A_push_after_a_skipped_one_that_changes_an_extension_itself_is_built_without_comparing()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var (first, second) = (GitHubWebhookPayloads.Sha(77), GitHubWebhookPayloads.Sha(78));
        var api = ApiWithExtensionIn("app", first)
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/git/trees/{second}", System.Net.HttpStatusCode.OK,
                TreeJson("app", second));
        var worker = NewWorker(new ProjectBuildQueue(), api);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: first, paths: ["CRONUS.code-workspace"], pushedAt: 1_790_000_060),
            CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: first, after: second, paths: ["app/src/Vat.Codeunit.al"], pushedAt: 1_790_000_120),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).OrderBy(b => b.Id).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal(GitHubWebhookPayloads.After, second);
        api.Calls.Should().NotContain(c => c.Contains("/compare/"));
    }

    [Fact]
    public async Task A_push_after_a_skipped_one_is_built_when_GitHub_cannot_compare()
    {
        await ConnectAsync();
        var owner = await SeedUserAsync();
        await GiveTokenAsync(owner);
        var (_, pipelineId) = await SeedSolutionAsync(owner, branch: "main");
        var (first, second) = (GitHubWebhookPayloads.Sha(77), GitHubWebhookPayloads.Sha(78));
        var api = ApiWithExtensionIn("app", first)
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/compare/{GitHubWebhookPayloads.After}...{second}",
                System.Net.HttpStatusCode.InternalServerError, """{"message":"Server Error"}""");
        var worker = NewWorker(new ProjectBuildQueue(), api);

        await worker.RunOneAsync(Push(), CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: GitHubWebhookPayloads.After, after: first, paths: ["CRONUS.code-workspace"], pushedAt: 1_790_000_060),
            CancellationToken.None);
        await worker.RunOneAsync(
            Push(before: first, after: second, paths: ["CRONUS.code-workspace"], pushedAt: 1_790_000_120),
            CancellationToken.None);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).OrderBy(b => b.Id).Select(b => b.HeadSha).ToListAsync())
            .Should().Equal(GitHubWebhookPayloads.After, second);
    }

    private static string TreeJson(string folder, string sha) =>
        $$"""{"sha":"{{sha}}","truncated":false,"tree":[{"path":"{{folder}}/app.json","type":"blob","sha":"b1"},{"path":"CRONUS.code-workspace","type":"blob","sha":"b2"}]}""";

    private static string CompareJson(string status, params string[] files) =>
        $$"""{"status":"{{status}}","ahead_by":2,"files":[{{string.Join(',', files.Select(f => $$"""{"filename":"{{f}}","status":"modified"}"""))}}]}""";

    /// <summary>A GitHub that mints an installation token and lists one extension in <paramref name="folder"/> at <paramref name="sha"/>.</summary>
    private static FakeGitHubApi ApiWithExtensionIn(string folder, string sha) =>
        new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{ConnectedInstallation}/access_tokens",
                System.Net.HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, $"/repos/cronus-dk/customer-app/git/trees/{sha}", System.Net.HttpStatusCode.OK,
                $$"""{"sha":"{{sha}}","truncated":false,"tree":[{"path":"{{folder}}/app.json","type":"blob","sha":"b1"},{"path":"CRONUS.code-workspace","type":"blob","sha":"b2"}]}""");

    // --- Fixture -------------------------------------------------------------

    private static GitHubPushJob Push(
        string branch = "main", bool forced = false, bool deleted = false,
        string before = GitHubWebhookPayloads.Before, string after = GitHubWebhookPayloads.After,
        string[]? paths = null, int commitCount = 1, long pushedAt = 1_790_000_000)
    {
        var json = GitHubWebhookPayloads.Push(branch: branch, forced: forced, deleted: deleted, before: before,
            after: deleted ? GitHubWebhookPayloads.Zero : after, paths: paths, commitCount: commitCount, pushedAt: pushedAt);
        var job = GitHubWebhookEndpoints.TryReadPush(System.Text.Encoding.UTF8.GetBytes(json), "delivery", NullLogger.Instance);
        job.Should().NotBeNull();
        return job!;
    }

    private async Task<List<PushBuildDue>> ListDueAsync(GitHubPushJob push)
    {
        await using var ctx = _db.NewContext();
        return await new PushBuildService(ctx, _db.NewAutomationPauseService(ctx)).ListDueAsync(push);
    }

    private async Task<int> SeedUserAsync(string email = "alice@cronus.test", UserRole role = UserRole.Admin)
    {
        await using var ctx = _db.NewContext();
        var user = new User
        {
            OrganizationId = TestDb.DefaultOrgId, Email = email, DisplayName = email, PasswordHash = "x",
            Role = role, Status = UserStatus.Active, CreatedAt = DateTime.UtcNow,
        };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>A GitHub build token for <paramref name="userId"/>, saved as that person.</summary>
    private async Task GiveTokenAsync(int userId)
    {
        var previous = _db.OrgContext.CurrentUserId;
        _db.OrgContext.CurrentUserId = userId;
        try
        {
            await using var ctx = _db.NewContext();
            await new UserRepositoryTokenService(ctx, _db.OrgContext, NullLogger<UserRepositoryTokenService>.Instance, _db.DataProtectionProvider)
                .SaveTokenAsync(RepositoryProvider.GitHub, "ghp_pasted", clear: false);
        }
        finally
        {
            _db.OrgContext.CurrentUserId = previous;
        }
    }

    /// <summary>A solution tracking the repository the deliveries name, with one pipeline.</summary>
    private async Task<(int RepositoryId, int PipelineId)> SeedSolutionAsync(
        int buildOnPushBy, string? branch, bool buildOnPush = true, int? projectOwner = null, string? blocked = null)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS " + Guid.NewGuid().ToString("N")[..8],
            CreatedByUserId = projectOwner ?? buildOnPushBy,
            Visibility = projectOwner is null ? ProjectVisibility.Public : ProjectVisibility.ReadOnly,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = project.Id,
            Url = "https://github.com/cronus-dk/customer-app.git",
            Provider = RepositoryProvider.GitHub,
            DisplayName = "customer-app",
            AccessConfirmedAt = DateTime.UtcNow,
        };
        ctx.OeProjectRepositories.Add(repository);
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = project.Id,
            Name = "main " + Guid.NewGuid().ToString("N")[..8],
            Branch = branch,
            BuildOnPush = buildOnPush,
            BuildOnPushByUserId = buildOnPush ? buildOnPushBy : null,
            BuildOnPushBlocked = blocked,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return (repository.Id, pipeline.Id);
    }

    private async Task ConnectAsync()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
        await using var ctx = _db.NewContext();
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = TestDb.DefaultOrgId,
            GitHubInstallationId = ConnectedInstallation,
            GitHubOrgLogin = "cronus-dk",
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>
    /// The worker over a provider shaped like the app's, with no request behind it:
    /// the organisation and the acting person come only from the ambient scope the
    /// worker enters, which is what makes "runs as the person who turned it on" real.
    /// </summary>
    private GitHubPullRequestBuildWorker NewWorker(ProjectBuildQueue builds, FakeGitHubApi? api = null, GitHubWebhookQueue? queue = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOrganizationContext>(new AmbientOnlyOrganizationContext());
        services.AddDbContext<AppDbContext>(opts =>
            opts.UseNpgsql(_db.ConnectionString).AddInterceptors(_db.CommandTracker));
        services.AddSingleton<IMemoryCache>(new MemoryCache(Options.Create(new MemoryCacheOptions())));
        services.AddSingleton(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddDataProtection();
        _db.AddStorageServices(services);
        services.AddScoped<OrganizationConfigService>();
        services.AddScoped<SystemSettingsService>();
        _db.AddGitHubServices(services, api ?? new FakeGitHubApi());
        services.AddSingleton(builds);
        services.AddScoped<ALDevToolbox.Services.Translation.TranslationMemoryService>();
        services.AddScoped<TranslationImportService>();
        services.AddScoped<CallSiteReferenceEmitter>();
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
        services.AddScoped(sp => new UserRepositoryTokenService(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IOrganizationContext>(),
            NullLogger<UserRepositoryTokenService>.Instance, _db.DataProtectionProvider));
        services.AddScoped<CloneCredentialResolver>();
        services.AddScoped<GitHubBranchActivityService>();
        _db.AddAutomationPauseService(services);
        services.AddScoped<PushBuildService>();
        services.AddScoped<GitHubCheckRunService>();

        return new GitHubPullRequestBuildWorker(
            queue ?? new GitHubWebhookQueue(), services.BuildServiceProvider(), new MaintenanceModeState(),
            NullLogger<GitHubPullRequestBuildWorker>.Instance,
            new ALDevToolbox.Services.Workers.WorkerHeartbeatRegistry(TimeProvider.System));
    }

    private sealed class AmbientOnlyOrganizationContext : IOrganizationContext
    {
        public int? CurrentOrganizationId => AmbientOrganizationScope.Current?.OrganizationId;
        public int OrganizationIdForFilter => CurrentOrganizationId ?? 0;
        public int? CurrentUserId => AmbientOrganizationScope.Current?.UserId;
        public bool IsSiteAdmin => AmbientOrganizationScope.Current?.IsSiteAdmin ?? false;
        public bool IsSystemOrganization => AmbientOrganizationScope.Current?.IsSystemOrganization ?? false;
    }
}
