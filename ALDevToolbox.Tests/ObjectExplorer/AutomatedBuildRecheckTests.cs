using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// A push or preview build that waited behind another is checked again when its turn
/// comes, so it does not run once the pipeline no longer asks for it (#1112). A build
/// started by hand gets the part of that check that is not about automation: it does
/// not run once its pipeline is deleted or disabled (#1335).
/// </summary>
public sealed class AutomatedBuildRecheckTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(ProjectBuildTrigger.Push)]
    [InlineData(ProjectBuildTrigger.PreviewCheck)]
    [InlineData(ProjectBuildTrigger.Manual)]
    public async Task A_build_the_pipeline_still_asks_for_starts(string trigger)
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, trigger, alice);

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().BeNull();
        (await StatusAsync(releaseId)).Should().Be(ProjectBuildStatus.Building);
    }

    [Theory]
    [InlineData(ProjectBuildTrigger.Push)]
    [InlineData(ProjectBuildTrigger.PreviewCheck)]
    [InlineData(ProjectBuildTrigger.Manual)]
    public async Task A_deleted_pipeline_refuses_its_waiting_builds(string trigger)
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, trigger, alice);
        await UpdatePipelineAsync(pipelineId, p => p.DeletedAt = DateTime.UtcNow);

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be("The pipeline was deleted before this build started.");
        (await StatusAsync(releaseId)).Should().Be(ProjectBuildStatus.Queued, "the worker fails it with the reason");
    }

    [Theory]
    [InlineData(ProjectBuildTrigger.Push)]
    [InlineData(ProjectBuildTrigger.PreviewCheck)]
    [InlineData(ProjectBuildTrigger.Manual)]
    public async Task A_disabled_pipeline_refuses_its_waiting_builds(string trigger)
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, trigger, alice);
        await UpdatePipelineAsync(pipelineId, p => p.DisabledAt = DateTime.UtcNow);

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be("The pipeline was disabled before this build started.");
    }

    [Fact]
    public async Task A_manual_build_is_not_held_to_the_pipelines_automation_settings()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var bob = await SeedUserAsync("bob@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Manual, bob);
        await UpdatePipelineAsync(pipelineId, p => { p.BuildOnPush = false; p.PreviewCheck = false; });

        var refusal = await RefusalAsync(projectId, releaseId, bob);

        refusal.Should().BeNull("a build by hand runs as the person who pressed Build, whatever the automatic builds do");
        (await StatusAsync(releaseId)).Should().Be(ProjectBuildStatus.Building);
    }

    /// <summary>
    /// A build by hand, or a Retry, can wait in the queue too, and it clones as the person
    /// who asked. One whose account was disabled meanwhile is refused at pickup, as an
    /// automatic build is (#1551).
    /// </summary>
    [Theory]
    // A build by hand Bob pressed Build for, still on its first run.
    [InlineData(ProjectBuildTrigger.Manual, false)]
    // Bob's Retry of a finished push build Alice's automation started: it runs as Bob.
    [InlineData(ProjectBuildTrigger.Push, true)]
    public async Task A_build_by_hand_is_refused_once_the_person_who_asked_has_left(string trigger, bool retry)
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var bob = await SeedUserAsync("bob@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, trigger, retry ? alice : bob, finished: retry);
        await using (var ctx = _db.NewContext())
        {
            await ctx.Users.Where(u => u.Id == bob)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.Disabled));
        }

        var refusal = await RefusalAsync(projectId, releaseId, bob);

        refusal.Should().Be("The person this build runs as no longer has an active account.");
    }

    [Fact]
    public async Task A_build_by_hand_is_refused_once_the_person_who_asked_can_no_longer_manage_the_solution()
    {
        var owner = await SeedUserAsync("owner@cronus.test");
        var alice = await SeedUserAsync("alice@cronus.test", UserRole.User);
        var (projectId, pipelineId) = await SeedPipelineAsync(owner, projectOwner: owner);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Manual, alice);

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be("The person this build runs as can no longer manage this solution.");
    }

    [Fact]
    public async Task Turning_building_on_push_off_refuses_the_waiting_push_builds()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Push, alice);
        await UpdatePipelineAsync(pipelineId, p => p.BuildOnPush = false);

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be("Building automatically on push was turned off before this build started.");
    }

    [Fact]
    public async Task Turning_the_preview_check_off_refuses_the_waiting_check()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.PreviewCheck, alice);
        await UpdatePipelineAsync(pipelineId, p => p.PreviewCheck = false);

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be("The nightly preview check was turned off before this build started.");
    }

    [Fact]
    public async Task Someone_else_taking_the_builds_over_refuses_the_ones_waiting_as_the_old_person()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var bob = await SeedUserAsync("bob@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Push, alice);
        await UpdatePipelineAsync(pipelineId, p => p.BuildOnPushByUserId = bob);

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be("Someone else took over this pipeline's automatic builds before this build started.");
    }

    [Fact]
    public async Task A_person_who_left_refuses_the_builds_waiting_as_them()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Push, alice);
        await using (var ctx = _db.NewContext())
        {
            await ctx.Users.Where(u => u.Id == alice)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.Disabled));
        }

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be("The person this build runs as no longer has an active account.");
    }

    [Fact]
    public async Task A_person_who_can_no_longer_manage_the_solution_refuses_the_builds_waiting_as_them()
    {
        var owner = await SeedUserAsync("owner@cronus.test");
        var alice = await SeedUserAsync("alice@cronus.test", UserRole.User);
        var (projectId, pipelineId) = await SeedPipelineAsync(alice, projectOwner: owner);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Push, alice);

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be("The person this build runs as can no longer manage this solution.");
    }

    [Theory]
    [InlineData(ProjectBuildTrigger.Push)]
    [InlineData(ProjectBuildTrigger.PreviewCheck)]
    public async Task Retrying_a_finished_build_runs_as_the_person_who_asked_whatever_the_pipeline_says(string trigger)
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var admin = await SeedUserAsync("admin@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, trigger, alice, finished: true);
        await UpdatePipelineAsync(pipelineId, p => { p.BuildOnPush = false; p.PreviewCheck = false; });

        var refusal = await RefusalAsync(projectId, releaseId, admin);

        refusal.Should().BeNull("a retry is a person's choice, not the pipeline's automation");
        (await StatusAsync(releaseId)).Should().Be(ProjectBuildStatus.Building);
    }

    /// <summary>
    /// A Retry or Recover symbols waits in the queue like any build, and keeps the
    /// earlier attempt's finish time while it does. Disabling or deleting the pipeline
    /// after it was queued still stops it when its turn comes (#1335).
    /// </summary>
    [Theory]
    [InlineData(ProjectBuildTrigger.Manual, false)]
    [InlineData(ProjectBuildTrigger.Manual, true)]
    [InlineData(ProjectBuildTrigger.Push, false)]
    public async Task A_rebuild_waiting_in_the_queue_is_refused_once_its_pipeline_is_stopped(string trigger, bool deleted)
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, trigger, alice, finished: true);
        await UpdatePipelineAsync(pipelineId, p =>
        {
            if (deleted) p.DeletedAt = DateTime.UtcNow;
            else p.DisabledAt = DateTime.UtcNow;
        });

        var refusal = await RefusalAsync(projectId, releaseId, alice);

        refusal.Should().Be(deleted
            ? "The pipeline was deleted before this build started."
            : "The pipeline was disabled before this build started.");
        (await StatusAsync(releaseId)).Should().Be(ProjectBuildStatus.Queued, "the worker fails it with the reason");
    }

    [Fact]
    public async Task Starting_a_build_stamps_when_it_left_the_queue_and_clears_the_earlier_attempts_failure()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Manual, alice, finished: true);
        await using (var ctx = _db.NewContext())
        {
            // A retry of a build that failed: the row still carries the old reason.
            await ctx.OeProjectBuilds.Where(b => b.ReleaseId == releaseId)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.FailureMessage, "Compile failed."));
        }
        var clock = new ALDevToolbox.Tests.Auth.FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 30, 0, TimeSpan.Zero));

        (await RefusalAsync(projectId, releaseId, alice, clock)).Should().BeNull();

        await using var read = _db.NewContext();
        var build = await read.OeProjectBuilds.AsNoTracking().SingleAsync(b => b.ReleaseId == releaseId);
        build.Status.Should().Be(ProjectBuildStatus.Building);
        build.BuildingStartedAt.Should().Be(clock.GetUtcNow().UtcDateTime,
            "the build history times the build from here, not from when it was queued (#1137)");
        build.FailureMessage.Should().BeNull("the earlier attempt's reason is no longer the build's");
    }

    // ── GitHub is asked again about the person as the build's turn comes (#1990) ──

    private const string Repo = "cronus-dk/customer-app";

    private static FakeGitHubApi InstallationApi() =>
        new FakeGitHubApi().On(HttpMethod.Post, "/app/installations/42/access_tokens",
            System.Net.HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson());

    /// <summary>
    /// A build that was started while GitHub answered, and whose turn comes while it does
    /// not: it is refused with that as its reason, which is one of the reasons that send
    /// no build email - a nightly check that compiled nothing because GitHub was down is
    /// not a compatibility failure.
    /// </summary>
    [Theory]
    [InlineData(ProjectBuildTrigger.Push)]
    [InlineData(ProjectBuildTrigger.PreviewCheck)]
    public async Task A_waiting_build_is_refused_when_GitHub_can_no_longer_be_asked_about_the_person(string trigger)
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        await TrackAndLinkAsync(projectId, alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, trigger, alice);
        var api = InstallationApi().On(HttpMethod.Get, "/user/4711", FakeGitHubApi.Unreachable);

        var refusal = await RefusalAsync(projectId, releaseId, alice, github: api);

        refusal.Should().Be(ProjectBuildService.GitHubUnansweredRefusal);
        ProjectBuildService.AutomationRefusals.Should().Contain(refusal, "such a build is not reported as a failure");
        (await StatusAsync(releaseId)).Should().Be(ProjectBuildStatus.Queued, "nothing was cloned; the worker fails it with the reason");
    }

    [Fact]
    public async Task A_waiting_build_is_refused_when_the_person_lost_every_repository_since_it_was_started()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        await TrackAndLinkAsync(projectId, alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.PreviewCheck, alice);

        var refusal = await RefusalAsync(projectId, releaseId, alice, github: InstallationApi().LinkedAccountCan("none", Repo));

        refusal.Should().Be(ProjectBuildService.GitHubNoAccessRefusal);
        ProjectBuildService.AutomationRefusals.Should().Contain(refusal);
    }

    [Fact]
    public async Task A_waiting_build_is_refused_when_the_GitHub_App_was_uninstalled_since_it_was_started()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        await TrackAndLinkAsync(projectId, alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Push, alice);
        var api = new FakeGitHubApi().On(HttpMethod.Post, "/app/installations/42/access_tokens",
            System.Net.HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");

        var refusal = await RefusalAsync(projectId, releaseId, alice, github: api);

        refusal.Should().Be(ProjectBuildService.GitHubAppNotInstalledRefusal);
        ProjectBuildService.AutomationRefusals.Should().Contain(refusal);
    }

    [Fact]
    public async Task A_build_by_hand_does_not_ask_GitHub_about_the_person()
    {
        var alice = await SeedUserAsync("alice@cronus.test");
        var (projectId, pipelineId) = await SeedPipelineAsync(alice);
        await TrackAndLinkAsync(projectId, alice);
        var releaseId = await SeedBuildAsync(projectId, pipelineId, ProjectBuildTrigger.Manual, alice);
        var api = InstallationApi().On(HttpMethod.Get, "/user/4711", FakeGitHubApi.Unreachable);

        var refusal = await RefusalAsync(projectId, releaseId, alice, github: api);

        refusal.Should().BeNull();
        api.Calls.Should().BeEmpty("a build a person started clones with their own credentials");
    }

    /// <summary>
    /// Connects the organisation to GitHub, puts a confirmed repository of that
    /// organisation on the solution, and links <paramref name="userId"/> to GitHub
    /// account 4711.
    /// </summary>
    private async Task TrackAndLinkAsync(int projectId, int userId)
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
            GitHubOrgLogin = "cronus-dk",
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        ctx.OeProjectRepositories.Add(new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Url = $"https://github.com/{Repo}.git",
            Provider = RepositoryProvider.GitHub,
            DisplayName = "customer-app",
            AccessConfirmedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        await _db.LinkGitHubAccountAsync(userId);
        await ctx.UserExternalLogins.Where(l => l.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Subject, "4711"));
    }

    /// <summary>
    /// Runs the build as <paramref name="userId"/>, the way the worker does, and returns
    /// the refusal it gave, or null when it got past the check. Past it, the build goes
    /// on to clone with dependencies this test does not provide, so whatever fails there
    /// is not a refusal.
    /// </summary>
    private async Task<string?> RefusalAsync(
        int projectId, int releaseId, int userId, TimeProvider? clock = null, FakeGitHubApi? github = null)
    {
        var context = _db.OrgContext;
        context.CurrentUserId = userId;
        await using var ctx = _db.NewContext();
        // Never reached when the build is refused: the check runs before anything is cloned.
        // Only a test that puts a repository on the solution asks about clone credentials.
        CloneCredentialResolver? credentials = null;
        if (github is not null)
        {
            var client = _db.NewGitHubAppClient(ctx, github);
            credentials = new CloneCredentialResolver(
                new ALDevToolbox.Services.Account.UserRepositoryTokenService(
                    ctx, context, NullLogger<ALDevToolbox.Services.Account.UserRepositoryTokenService>.Instance, _db.DataProtectionProvider),
                _db.NewGitHubAccessService(ctx, client), context, NullLogger<CloneCredentialResolver>.Instance);
        }
        var service = new ProjectBuildService(
            ctx, context, new ProjectAccess(ctx, context),
            null!, null!, null!, null!, null!, credentials!, null!, clock ?? TimeProvider.System, NullLogger<ProjectBuildService>.Instance);
        try
        {
            await service.BuildAsync(projectId, releaseId, ct: TestContext.Current.CancellationToken);
            return null;
        }
        catch (PlanValidationException ex)
        {
            return ex.Errors["Build"];
        }
        catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            context.CurrentUserId = null;
        }
    }

    private async Task<string> StatusAsync(int releaseId)
    {
        await using var ctx = _db.NewContext();
        return await ctx.OeProjectBuilds.AsNoTracking().Where(b => b.ReleaseId == releaseId).Select(b => b.Status).SingleAsync();
    }

    private async Task<int> SeedUserAsync(string email, UserRole role = UserRole.Admin)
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

    private async Task<(int ProjectId, int PipelineId)> SeedPipelineAsync(int runsAs, int? projectOwner = null)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS " + Guid.NewGuid().ToString("N")[..8],
            CreatedByUserId = projectOwner ?? runsAs,
            DefaultArtifactCountry = "dk",
            Visibility = projectOwner is null ? ProjectVisibility.Public : ProjectVisibility.ReadOnly,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = project.Id,
            Name = "main " + Guid.NewGuid().ToString("N")[..8],
            BuildOnPush = true,
            BuildOnPushByUserId = runsAs,
            PreviewCheck = true,
            PreviewCheckByUserId = runsAs,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return (project.Id, pipeline.Id);
    }

    private async Task<int> SeedBuildAsync(int projectId, int pipelineId, string trigger, int startedBy, bool finished = false)
    {
        await using var ctx = _db.NewContext();
        var release = new OeRelease
        {
            OrganizationId = TestDb.DefaultOrgId, Label = "CRONUS " + Guid.NewGuid().ToString("N"), Kind = "project",
            Status = "ingesting", ImportedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjectBuilds.Add(new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipelineId,
            Status = ProjectBuildStatus.Queued, Trigger = trigger, StartedByUserId = startedBy,
            BcTarget = trigger == ProjectBuildTrigger.PreviewCheck ? ProjectBuildTarget.NextMajor : ProjectBuildTarget.Current,
            StartedAt = DateTime.UtcNow, Release = release,
            // A finished build put back in the queue by Retry keeps its finish time.
            FinishedAt = finished ? DateTime.UtcNow : null,
        });
        await ctx.SaveChangesAsync();
        return release.Id;
    }

    private async Task UpdatePipelineAsync(int pipelineId, Action<OePipeline> change)
    {
        await using var ctx = _db.NewContext();
        var pipeline = await ctx.OePipelines.SingleAsync(p => p.Id == pipelineId);
        change(pipeline);
        await ctx.SaveChangesAsync();
    }
}
