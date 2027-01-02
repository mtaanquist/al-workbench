using System.Net;
using System.Text.Json;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Translation;
using ALDevToolbox.Services.Workers;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ALDevToolbox.Tests.Auth;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// The nightly preview check (#994): which pipelines' checks are due
/// (<see cref="PreviewCheckService.ListDueAsync"/>), and the sweep that starts them
/// as the person who turned the check on (<see cref="PreviewCheckScheduler"/>).
/// Microsoft's artifact indexes are faked; nothing is cloned or compiled here.
/// See <c>.design/object-explorer-project-builds.md</c>, "The nightly preview check".
/// </summary>
public sealed class PreviewCheckTests : IDisposable
{
    private const string Released = "29.0.1.2";
    private const string NextMinor = "29.1.3.4";
    private const string NextMajor = "30.0.7.8";

    private static readonly DateTime Tonight = new(2026, 10, 2, 1, 15, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();
    private readonly ArtifactCdn _cdn = new();

    public void Dispose() => _db.Dispose();

    // ── Which checks are due ────────────────────────────────────────────

    [Fact]
    public async Task A_pipeline_without_the_check_is_never_due()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner, previewCheck: false);

        var due = await ListDueAsync();

        due.Should().NotContain(d => d.PipelineId == pipelineId);
    }

    [Fact]
    public async Task A_disabled_pipeline_is_never_due()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner);
        await using (var ctx = _db.NewContext())
        {
            await ctx.OePipelines.Where(p => p.Id == pipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.DisabledAt, DateTime.UtcNow));
        }

        (await ListDueAsync()).Should().NotContain(d => d.PipelineId == pipelineId);
    }

    [Fact]
    public async Task A_first_check_is_due_against_both_upcoming_versions_as_its_owner()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner);

        var due = await ListDueAsync();

        due.Should().BeEquivalentTo(new[]
        {
            new PreviewCheckDue(pipelineId, owner, ProjectBuildTarget.NextMinor, null),
            new PreviewCheckDue(pipelineId, owner, ProjectBuildTarget.NextMajor, null),
        });
    }

    [Fact]
    public async Task A_check_that_already_ran_tonight_or_is_still_running_is_not_due_again()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddMinutes(-10), NextMinor);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-1), NextMajor,
            status: ProjectBuildStatus.Building);

        var due = await ListDueAsync();

        due.Should().BeEmpty();
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("none")]
    public async Task A_check_stuck_without_a_live_release_does_not_stop_tonights_check(string releaseStatus)
    {
        // Its job was lost (a restart, or the release deleted mid-build) and nothing
        // reset the row. It must not hold the target back for good (#1111).
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-1), NextMinor);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-5), "30.0.1.1",
            status: ProjectBuildStatus.Building, releaseStatus: releaseStatus);

        var due = await ListDueAsync();

        due.Where(d => d.BcTarget is not null).Select(d => d.BcTarget)
            .Should().Equal(ProjectBuildTarget.NextMajor);
    }

    [Fact]
    public async Task The_startup_sweep_fails_build_rows_left_without_an_importing_release()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        // Interrupted at this start, left behind by an earlier one, its release deleted,
        // being resumed, and a pull-request build.
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-1), NextMajor,
            status: ProjectBuildStatus.Building, releaseStatus: "failed");
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-2), NextMinor,
            status: ProjectBuildStatus.Queued, releaseStatus: "failed");
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-3), NextMinor,
            status: ProjectBuildStatus.Queued, releaseStatus: "none");
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-1), NextMinor,
            status: ProjectBuildStatus.Queued);
        int deleted, resumed, pullRequest;
        await using (var ctx = _db.NewContext())
        {
            var rows = await ctx.OeProjectBuilds.OrderBy(b => b.Id).ToListAsync();
            deleted = rows[2].Id;
            resumed = rows[3].Id;
            ctx.OeProjectBuilds.Add(new OeProjectBuild
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipelineId,
                Status = ProjectBuildStatus.Building, Trigger = ProjectBuildTrigger.PullRequest, StartedAt = Tonight,
                Release = new OeRelease
                {
                    OrganizationId = TestDb.DefaultOrgId, Label = "CRONUS pr", Kind = "project", Status = "failed",
                    ImportedAt = Tonight, CreatedAt = Tonight, UpdatedAt = Tonight,
                },
            });
            await ctx.SaveChangesAsync();
            pullRequest = (await ctx.OeProjectBuilds.SingleAsync(b => b.Trigger == ProjectBuildTrigger.PullRequest)).Id;
        }

        var failed = await InterruptedBuilds.FailAsync(NewProvider(), Tonight, TestContext.Current.CancellationToken);

        failed.Should().Be(3);
        await using var check = _db.NewContext();
        var builds = await check.OeProjectBuilds.AsNoTracking().OrderBy(b => b.Id).ToListAsync();
        foreach (var build in builds.Take(3))
        {
            build.Status.Should().Be(ProjectBuildStatus.Failed);
            build.FailureMessage.Should().Be(InterruptedBuilds.RestartedMessage);
            build.FinishedAt.Should().Be(Tonight);
        }
        builds.Single(b => b.Id == deleted).ReleaseId.Should().BeNull();
        builds.Single(b => b.Id == resumed).Status.Should().Be(ProjectBuildStatus.Queued, "its release is still importing");
        builds.Single(b => b.Id == pullRequest).Status.Should().Be(ProjectBuildStatus.Building, "pull-request builds are closed with their check runs");
    }

    [Fact]
    public async Task The_startup_sweep_skips_an_organisation_still_pending_approval_like_the_other_sweeps()
    {
        int pendingBuild, activeBuild;
        await using (var ctx = _db.NewContext())
        {
            var other = await ctx.Organizations.SingleAsync(o => o.Id == TestDb.OtherOrgId);
            other.IsPending = true;
            pendingBuild = await AddInterruptedBuildAsync(ctx, TestDb.OtherOrgId);
            activeBuild = await AddInterruptedBuildAsync(ctx, TestDb.DefaultOrgId);
        }

        var failed = await InterruptedBuilds.FailAsync(NewProvider(), Tonight, TestContext.Current.CancellationToken);

        failed.Should().Be(1);
        await using var check = _db.NewContext();
        var statuses = await check.OeProjectBuilds.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.Id == pendingBuild || b.Id == activeBuild)
            .ToDictionaryAsync(b => b.Id, b => b.Status);
        statuses[activeBuild].Should().Be(ProjectBuildStatus.Failed);
        statuses[pendingBuild].Should().Be(ProjectBuildStatus.Queued, "an organisation awaiting approval is not swept");

        static async Task<int> AddInterruptedBuildAsync(AppDbContext ctx, int orgId)
        {
            var project = new OeProject
            {
                OrganizationId = orgId, Name = "CRONUS " + orgId, CreatedAt = Tonight, UpdatedAt = Tonight,
            };
            ctx.OeProjects.Add(project);
            await ctx.SaveChangesAsync();
            // Queued with no release: what a restart leaves behind.
            var build = new OeProjectBuild
            {
                OrganizationId = orgId, ProjectId = project.Id, Status = ProjectBuildStatus.Queued,
                Trigger = ProjectBuildTrigger.Manual, StartedAt = Tonight.AddHours(-1),
            };
            ctx.OeProjectBuilds.Add(build);
            await ctx.SaveChangesAsync();
            return build.Id;
        }
    }

    [Fact]
    public async Task Nothing_changed_since_the_last_check_means_it_is_not_due()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedBuildAsync(projectId, pipelineId, Tonight.AddDays(-3));
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-1), NextMinor);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-1), NextMajor);

        var due = await ListDueAsync();

        due.Should().BeEmpty("Microsoft has published nothing new and the pipeline has not built since");
    }

    [Fact]
    public async Task A_new_preview_from_Microsoft_makes_that_check_due()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-1), NextMinor);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-1), "30.0.5.5");

        var due = await ListDueAsync();

        due.Select(d => d.BcTarget).Should().Equal(ProjectBuildTarget.NextMajor);
    }

    [Fact]
    public async Task A_build_of_the_pipeline_since_the_last_check_makes_both_due()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-1), NextMinor);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-1), NextMajor);
        await SeedBuildAsync(projectId, pipelineId, Tonight.AddHours(-8));

        var due = await ListDueAsync();

        due.Select(d => d.BcTarget).Should().Equal(ProjectBuildTarget.NextMinor, ProjectBuildTarget.NextMajor);
    }

    [Fact]
    public async Task A_check_runs_at_least_weekly_even_when_nothing_it_can_see_changed()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-8), NextMinor);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-2), NextMajor);

        var due = await ListDueAsync();

        due.Select(d => d.BcTarget).Should().Equal(ProjectBuildTarget.NextMinor);
    }

    private const string ShaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ShaB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task A_clean_check_of_the_same_commit_and_preview_is_not_run_again_however_long_ago()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedHeadAsync(projectId, ShaA);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-30), NextMinor, commit: ShaA);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-30), NextMajor, commit: ShaA);
        // A build of the same commit since says nothing new either.
        await SeedBuildAsync(projectId, pipelineId, Tonight.AddDays(-2));

        var due = await ListDueAsync();

        due.Where(d => d.BcTarget is not null).Should().BeEmpty("neither the code nor Microsoft's preview changed (#1140)");
    }

    [Fact]
    public async Task A_new_commit_on_the_branch_makes_both_due_without_a_build_of_the_pipeline()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedHeadAsync(projectId, ShaB, pushedAt: Tonight.AddHours(-5));
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-1), NextMinor, commit: ShaA);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-1), NextMajor, commit: ShaA);

        var due = await ListDueAsync();

        due.Select(d => d.BcTarget).Should().Equal(ProjectBuildTarget.NextMinor, ProjectBuildTarget.NextMajor);
    }

    [Fact]
    public async Task A_head_stored_before_the_check_that_differs_from_it_does_not_make_it_due()
    {
        // A push the app missed: the check cloned the newer tip, the stored head is behind it.
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedHeadAsync(projectId, ShaA, pushedAt: Tonight.AddDays(-5));
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-2), NextMinor, commit: ShaB);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-2), NextMajor, commit: ShaB);

        var due = await ListDueAsync();

        due.Where(d => d.BcTarget is not null).Should().BeEmpty("nothing pushed since the check, so the quiet period decides");
    }

    [Fact]
    public async Task A_check_that_went_ready_with_an_extension_that_failed_is_not_clean()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedHeadAsync(projectId, ShaA);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-8), NextMinor,
            commit: ShaA, failedApp: true);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-8), NextMajor, commit: ShaA);

        var due = await ListDueAsync();

        due.Where(d => d.BcTarget is not null).Select(d => d.BcTarget).Should().Equal(ProjectBuildTarget.NextMinor);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(8, true)]
    public async Task A_failed_check_of_the_same_code_is_tried_again_after_the_quiet_period(int daysAgo, bool expectDue)
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner);
        await SeedHeadAsync(projectId, ShaA);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-daysAgo), NextMinor,
            status: ProjectBuildStatus.Failed, commit: ShaA);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-1), NextMajor, commit: ShaA);

        var due = await ListDueAsync();

        due.Where(d => d.BcTarget is not null).Select(d => d.BcTarget).Should()
            .Equal(expectDue ? [ProjectBuildTarget.NextMinor] : Array.Empty<string>());
    }

    private static readonly DateTime CheckedAt = Tonight.AddDays(-1);

    private static PreviewCheckService.BranchHead Head(int repo, string branch, string sha, bool isDefault = false, int pushedHoursAgo = 48) =>
        new(repo, branch, isDefault, sha, Tonight.AddHours(-pushedHoursAgo));

    [Fact]
    public void SameCode_reads_the_pipelines_named_branch_rather_than_the_default()
    {
        var heads = new[] { Head(1, "main", ShaB, isDefault: true, pushedHoursAgo: 2), Head(1, "release", ShaA) };

        PreviewCheckService.SameCode([1], new Dictionary<int, string> { [1] = ShaA }, heads, "release", CheckedAt)
            .Should().BeTrue();
        PreviewCheckService.SameCode([1], new Dictionary<int, string> { [1] = ShaA }, heads, null, CheckedAt)
            .Should().BeFalse("the default branch moved after the check");
    }

    [Fact]
    public void SameCode_across_repositories_needs_every_one_to_say()
    {
        var checkedCommits = new Dictionary<int, string> { [1] = ShaA, [2] = ShaA };
        var bothSame = new[] { Head(1, "main", ShaA, isDefault: true), Head(2, "main", ShaA, isDefault: true) };
        var oneMissing = new[] { Head(1, "main", ShaA, isDefault: true) };
        var oneMoved = new[] { Head(1, "main", ShaB, isDefault: true, pushedHoursAgo: 2) };

        PreviewCheckService.SameCode([1, 2], checkedCommits, bothSame, null, CheckedAt).Should().BeTrue();
        PreviewCheckService.SameCode([1, 2], checkedCommits, oneMissing, null, CheckedAt).Should().BeNull();
        PreviewCheckService.SameCode([1, 2], checkedCommits, oneMoved, null, CheckedAt).Should().BeFalse(
            "a push after the check is a change, whatever the other repository says");
        // A repository added after the check has no commit in it.
        PreviewCheckService.SameCode([1, 2, 3], checkedCommits,
            [.. bothSame, Head(3, "main", ShaA, isDefault: true)], null, CheckedAt).Should().BeNull();
    }

    [Fact]
    public async Task No_preview_from_Microsoft_yet_means_nothing_to_check()
    {
        var owner = await SeedUserAsync();
        await SeedPipelineAsync(owner);
        _cdn.Insider = [];

        var due = await ListDueAsync();

        due.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_whose_owner_is_gone_or_disabled_is_paused(bool deleted)
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner);
        await using (var ctx = _db.NewContext())
        {
            if (deleted)
            {
                await ctx.Users.Where(u => u.Id == owner).ExecuteDeleteAsync();
            }
            else
            {
                await ctx.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, UserStatus.Disabled));
            }
        }

        var due = await ListDueAsync();

        due.Should().ContainSingle().Which.Should().Be(
            new PreviewCheckDue(pipelineId, null, null, AutomatedBuilds.NoOwnerMessage));
    }

    [Fact]
    public async Task A_solution_without_a_country_is_paused_with_the_reason()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner, country: null);

        var due = await ListDueAsync();

        var paused = due.Should().ContainSingle().Subject;
        paused.PipelineId.Should().Be(pipelineId);
        paused.BcTarget.Should().BeNull();
        paused.Blocked.Should().Contain("country");
    }

    [Fact]
    public async Task SetBlockedAsync_records_and_clears_the_reason()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner);
        _db.OrgContext.CurrentOrganizationId = TestDb.DefaultOrgId;

        await using (var ctx = _db.NewContext())
        {
            await NewService(ctx).SetBlockedAsync(pipelineId, AutomatedBuilds.NoAccessMessage);
        }
        await using (var read = _db.NewContext())
        {
            (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).PreviewCheckBlocked.Should().Be(AutomatedBuilds.NoAccessMessage);
        }

        await using (var ctx = _db.NewContext())
        {
            await NewService(ctx).SetBlockedAsync(pipelineId, null);
        }
        await using (var read = _db.NewContext())
        {
            (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).PreviewCheckBlocked.Should().BeNull();
        }
    }

    // ── The nightly sweep ───────────────────────────────────────────────

    [Fact]
    public void The_sweep_runs_once_in_its_hour()
    {
        var today = DateOnly.FromDateTime(Tonight);
        PreviewCheckScheduler.IsDue(Tonight, null).Should().BeTrue();
        PreviewCheckScheduler.IsDue(Tonight, today).Should().BeFalse("it already ran tonight");
        PreviewCheckScheduler.IsDue(Tonight.AddHours(1), null).Should().BeFalse("it is past the hour");
        PreviewCheckScheduler.IsDue(Tonight.AddDays(1), today).Should().BeTrue();
    }

    [Fact]
    public async Task The_sweep_starts_both_builds_as_the_person_who_turned_the_check_on()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner, projectOwner: owner);

        var queued = await NewScheduler().SweepAsync(CancellationToken.None);

        queued.Should().Be(2);
        await using var read = _db.NewContext();
        var builds = await read.OeProjectBuilds
            .Where(b => b.PipelineId == pipelineId)
            .OrderBy(b => b.BcTarget)
            .ToListAsync();
        builds.Select(b => b.BcTarget).Should().Equal(ProjectBuildTarget.NextMajor, ProjectBuildTarget.NextMinor);
        builds.Should().OnlyContain(b => b.Trigger == ProjectBuildTrigger.PreviewCheck
                                         && b.StartedByUserId == owner
                                         && b.Status == ProjectBuildStatus.Queued);
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId))
            .PreviewCheckBlocked.Should().BeNull();

        // A second sweep the same night finds both already started.
        (await NewScheduler().SweepAsync(CancellationToken.None)).Should().Be(0);
    }

    // --- The GitHub App builds, on the standing of the person who turned the check on (#1990) ---

    /// <summary>
    /// The organisation connected to the GitHub organisation the seeded repository is
    /// in, and <paramref name="userId"/>'s GitHub account (id 4711, cronus-dev) linked.
    /// </summary>
    private async Task ConnectAndLinkAsync(int userId)
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new ALDevToolbox.Services.Operations.GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
        await using var ctx = _db.NewContext();
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = TestDb.DefaultOrgId,
            GitHubInstallationId = 42,
            GitHubOrgLogin = "cronus",
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        var previous = _db.OrgContext.CurrentUserId;
        _db.OrgContext.CurrentUserId = userId;
        try
        {
            var oauth = new ALDevToolbox.Tests.GitHub.FakeGitHubApi()
                .On(HttpMethod.Post, "login/oauth/access_token", HttpStatusCode.OK, ALDevToolbox.Tests.GitHub.FakeGitHubApi.TokenJson())
                .On(HttpMethod.Get, "/user", HttpStatusCode.OK, ALDevToolbox.Tests.GitHub.FakeGitHubApi.UserJson());
            await _db.NewGitHubAccessService(ctx, _db.NewGitHubAppClient(ctx, oauth)).LinkAsync("the-code");
        }
        finally
        {
            _db.OrgContext.CurrentUserId = previous;
        }
    }

    private static ALDevToolbox.Tests.GitHub.FakeGitHubApi InstallationApi() =>
        new ALDevToolbox.Tests.GitHub.FakeGitHubApi().On(HttpMethod.Post, "/app/installations/42/access_tokens",
            HttpStatusCode.Created, ALDevToolbox.Tests.GitHub.FakeGitHubApi.InstallationTokenJson());

    [Fact]
    public async Task The_sweep_starts_the_checks_when_GitHub_says_the_person_can_still_read_the_repository()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner, projectOwner: owner);
        await ConnectAndLinkAsync(owner);
        var api = InstallationApi().LinkedAccountCan("read", "cronus/core");

        (await NewScheduler(api).SweepAsync(CancellationToken.None)).Should().Be(2);

        api.Credentials.Where(c => c.Call.Contains("/collaborators/")).Should().NotBeEmpty()
            .And.OnlyContain(c => c.Token == "ghs_installation");
        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.Where(b => b.PipelineId == pipelineId).ToListAsync())
            .Should().OnlyContain(b => b.StartedByUserId == owner);
    }

    [Fact]
    public async Task The_sweep_pauses_a_check_when_GitHub_says_the_person_can_no_longer_open_the_repository()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner, projectOwner: owner);
        await ConnectAndLinkAsync(owner);
        var api = InstallationApi().LinkedAccountCan("none", "cronus/core");

        (await NewScheduler(api).SweepAsync(CancellationToken.None)).Should().Be(0);

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AnyAsync(b => b.PipelineId == pipelineId)).Should().BeFalse();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).PreviewCheckBlocked
            .Should().Be("alice@cronus.test no longer has access on GitHub.", "the pause names the person (#1990)");
    }

    [Fact]
    public async Task The_sweep_skips_a_check_for_the_night_when_GitHub_cannot_be_asked_about_the_person()
    {
        var owner = await SeedUserAsync();
        var (_, pipelineId) = await SeedPipelineAsync(owner, projectOwner: owner);
        await ConnectAndLinkAsync(owner);
        await using (var ctx = _db.NewContext())
        {
            await ctx.OePipelines.Where(p => p.Id == pipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PreviewCheckBlocked, "an old reason."));
        }
        var api = InstallationApi().On(HttpMethod.Get, "/user/4711", ALDevToolbox.Tests.GitHub.FakeGitHubApi.Unreachable);

        (await NewScheduler(api).SweepAsync(CancellationToken.None)).Should().Be(0);

        api.Calls.Count(c => c.EndsWith("/user/4711")).Should().Be(1, "the second target is not tried once GitHub gave no answer");
        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AnyAsync(b => b.PipelineId == pipelineId)).Should().BeFalse();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).PreviewCheckBlocked
            .Should().Be("an old reason.", "no answer neither pauses nor lifts a pause");
    }

    [Fact]
    public async Task The_sweep_pauses_a_check_whose_owner_can_no_longer_manage_the_solution()
    {
        var solutionOwner = await SeedUserAsync("owner@cronus.test");
        var former = await SeedUserAsync("former@cronus.test", UserRole.User);
        var (_, pipelineId) = await SeedPipelineAsync(former, projectOwner: solutionOwner, visibility: ProjectVisibility.ReadOnly);

        var queued = await NewScheduler().SweepAsync(CancellationToken.None);

        queued.Should().Be(0);
        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AnyAsync(b => b.PipelineId == pipelineId))
            .Should().BeFalse();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId))
            .PreviewCheckBlocked.Should().Be(AutomatedBuilds.NoAccessMessage);
    }

    [Fact]
    public async Task The_sweep_lifts_a_pause_whose_cause_has_gone_even_with_nothing_to_build()
    {
        var owner = await SeedUserAsync();
        var (projectId, pipelineId) = await SeedPipelineAsync(owner, projectOwner: owner);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMinor, Tonight.AddDays(-1), NextMinor);
        await SeedCheckAsync(projectId, pipelineId, ProjectBuildTarget.NextMajor, Tonight.AddDays(-1), NextMajor);
        await using (var ctx = _db.NewContext())
        {
            await ctx.OePipelines.Where(p => p.Id == pipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PreviewCheckBlocked, AutomatedBuilds.NoOwnerMessage));
        }

        var queued = await NewScheduler().SweepAsync(CancellationToken.None);

        queued.Should().Be(0, "nothing changed since last night's check");
        await using var read = _db.NewContext();
        (await read.OePipelines.SingleAsync(p => p.Id == pipelineId)).PreviewCheckBlocked.Should().BeNull();
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<List<PreviewCheckDue>> ListDueAsync()
    {
        _db.OrgContext.CurrentOrganizationId = TestDb.DefaultOrgId;
        await using var ctx = _db.NewContext();
        // Leave out the "can run" marker each healthy pipeline also returns; the sweep
        // test below covers what it is for.
        return (await NewService(ctx).ListDueAsync(Tonight))
            .Where(d => d.BcTarget is not null || d.Blocked is not null)
            .ToList();
    }

    private PreviewCheckService NewService(AppDbContext ctx) =>
        new(ctx, new BcArtifactService(_cdn, ctx, _db.OrgContext, NullLogger<BcArtifactService>.Instance),
            NullLogger<PreviewCheckService>.Instance, _db.NewAutomationPauseService(ctx));

    /// <summary>A service provider with only the database, scoped by the ambient organisation.</summary>
    private ServiceProvider NewProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOrganizationContext>(new AmbientOnlyOrganizationContext());
        services.AddDbContext<AppDbContext>(opts =>
            opts.UseNpgsql(_db.ConnectionString).AddInterceptors(_db.CommandTracker));
        return services.BuildServiceProvider();
    }

    /// <summary>The scheduler over a service provider shaped like the app's, with no request behind it.</summary>
    private PreviewCheckScheduler NewScheduler(ALDevToolbox.Tests.GitHub.FakeGitHubApi? api = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOrganizationContext>(new AmbientOnlyOrganizationContext());
        services.AddDbContext<AppDbContext>(opts =>
            opts.UseNpgsql(_db.ConnectionString).AddInterceptors(_db.CommandTracker));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        _db.AddStorageServices(services);
        services.AddSingleton<IHttpClientFactory>(_cdn);
        services.AddSingleton(new ProjectBuildQueue());
        services.AddScoped<ProjectAccess>();
        services.AddScoped<TranslationMemoryService>();
        services.AddScoped<TranslationImportService>();
        services.AddScoped<CallSiteReferenceEmitter>();
        services.AddScoped<ReleaseImportService>();
        services.AddScoped<PersistedImportJobs>();
        services.AddScoped<BcArtifactService>();
        _db.AddAutomationPauseService(services);
        services.AddScoped<PreviewCheckService>();
        services.AddScoped(sp => new ReleaseManagementService(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IOrganizationContext>(),
            new ALDevToolbox.Services.ObjectExplorer.ProjectAccess(sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IOrganizationContext>()),
            NullLogger<ReleaseManagementService>.Instance));
        services.AddScoped<ProjectBuildImporter>();
        // The importer asks whether the person who turned the check on can still read
        // each repository the GitHub App covers (#1990).
        services.AddScoped(sp => _db.NewGitHubAppClient(
            sp.GetRequiredService<AppDbContext>(), api ?? new ALDevToolbox.Tests.GitHub.FakeGitHubApi()));
        services.AddScoped(sp => _db.NewGitHubAccessService(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<ALDevToolbox.Services.GitHub.GitHubAppClient>()));
        services.AddScoped(sp => new ALDevToolbox.Services.Account.UserRepositoryTokenService(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IOrganizationContext>(),
            NullLogger<ALDevToolbox.Services.Account.UserRepositoryTokenService>.Instance, _db.DataProtectionProvider));
        services.AddScoped<CloneCredentialResolver>();

        return new PreviewCheckScheduler(
            services.BuildServiceProvider(),
            new FakeTimeProvider(new DateTimeOffset(Tonight)),
            NullLogger<PreviewCheckScheduler>.Instance,
            new WorkerHeartbeatRegistry());
    }

    private sealed class AmbientOnlyOrganizationContext : IOrganizationContext
    {
        public int? CurrentOrganizationId => AmbientOrganizationScope.Current?.OrganizationId;
        public int OrganizationIdForFilter => CurrentOrganizationId ?? 0;
        public int? CurrentUserId => AmbientOrganizationScope.Current?.UserId;
        public bool IsSiteAdmin => AmbientOrganizationScope.Current?.IsSiteAdmin ?? false;
        public bool IsSystemOrganization => AmbientOrganizationScope.Current?.IsSystemOrganization ?? false;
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

    private async Task<(int ProjectId, int PipelineId)> SeedPipelineAsync(
        int checkOwner, bool previewCheck = true, string? country = "dk", int? projectOwner = null,
        ProjectVisibility visibility = ProjectVisibility.Public)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS " + Guid.NewGuid().ToString("N"),
            DefaultArtifactCountry = country,
            CreatedByUserId = projectOwner,
            Visibility = visibility,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        ctx.OeProjectRepositories.Add(new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Provider = RepositoryProvider.GitHub,
            Url = "https://github.com/cronus/core", DisplayName = "core",
            AccessConfirmedAt = DateTime.UtcNow,
        });
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = project.Id,
            Name = "Production",
            PreviewCheck = previewCheck,
            PreviewCheckByUserId = previewCheck ? checkOwner : null,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return (project.Id, pipeline.Id);
    }

    private async Task SeedBuildAsync(int projectId, int pipelineId, DateTime startedAt)
    {
        await using var ctx = _db.NewContext();
        ctx.OeProjectBuilds.Add(new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipelineId,
            Status = ProjectBuildStatus.Ready, StartedAt = startedAt, FinishedAt = startedAt.AddMinutes(3),
        });
        await ctx.SaveChangesAsync();
    }

    private async Task SeedCheckAsync(int projectId, int pipelineId, string target, DateTime startedAt, string version,
        string status = ProjectBuildStatus.Ready, string? releaseStatus = null, string? commit = null, bool failedApp = false)
    {
        await using var ctx = _db.NewContext();
        // A check in flight has a live release by default; pass another status (or
        // "none") for a row whose job was lost. One with a failed extension needs a
        // release to hang the result on.
        releaseStatus ??= status is ProjectBuildStatus.Queued or ProjectBuildStatus.Building ? "ingesting"
            : failedApp ? "ready" : "none";
        OeRelease? release = releaseStatus == "none" ? null : new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId,
            Label = "CRONUS " + Guid.NewGuid().ToString("N"),
            Kind = "project",
            Status = releaseStatus,
            ImportedAt = startedAt,
            CreatedAt = startedAt,
            UpdatedAt = startedAt,
        };
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipelineId,
            Status = status, BcTarget = target, Trigger = ProjectBuildTrigger.PreviewCheck, BcArtifactVersion = version,
            StartedAt = startedAt, FinishedAt = status == ProjectBuildStatus.Ready ? startedAt.AddMinutes(3) : null,
            Release = release,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        if (failedApp)
        {
            ctx.OeProjectBuildResults.Add(new OeProjectBuildResult
            {
                OrganizationId = TestDb.DefaultOrgId, ReleaseId = release!.Id, AppName = "CRONUS Sales",
                Status = ProjectBuildResultStatus.Failed, Message = "A dependency could not be found.",
            });
        }
        if (commit is not null)
        {
            var repositoryId = await ctx.OeProjectRepositories.Where(r => r.ProjectId == projectId).Select(r => r.Id).SingleAsync();
            ctx.OeProjectBuildRepoCommits.Add(new OeProjectBuildRepoCommit
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = build.Id, ProjectRepositoryId = repositoryId,
                RepoUrl = "https://github.com/cronus/core", RepoDisplayName = "core", CommitHash = commit,
            });
        }
        await ctx.SaveChangesAsync();
    }

    /// <summary>The head of the repository's default branch, as the push webhook last reported it.</summary>
    private async Task SeedHeadAsync(int projectId, string sha, DateTime? pushedAt = null)
    {
        await using var ctx = _db.NewContext();
        var repositoryId = await ctx.OeProjectRepositories.Where(r => r.ProjectId == projectId).Select(r => r.Id).SingleAsync();
        ctx.OeRepositoryBranchHeads.Add(new OeRepositoryBranchHead
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectRepositoryId = repositoryId, Branch = "main", HeadSha = sha,
            PushedAt = pushedAt ?? Tonight.AddDays(-40), PusherLogin = "erik", CommitCount = 1, IsDefaultBranch = true,
            UpdatedAt = Tonight.AddDays(-20),
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>Microsoft's two artifact indexes for <c>dk</c>: one shipped version, and the insider previews.</summary>
    private sealed class ArtifactCdn : HttpMessageHandler, IHttpClientFactory
    {
        public string[] Insider { get; set; } = [NextMinor, NextMajor];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            string[]? versions = uri.Host == BcArtifactIndex.CdnHost ? [Released]
                : uri.Host == BcArtifactIndex.InsiderCdnHost ? Insider
                : null;
            if (versions is null || !uri.AbsolutePath.EndsWith("/indexes/dk.json", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(versions.Select(v => new { Version = v }))),
            });
        }
    }
}
