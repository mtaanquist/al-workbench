using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Domain.ValueObjects.ObjectExplorer;
using ALDevToolbox.Services.Notifications;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Delivery;
using ALDevToolbox.Services.ObjectExplorer.Bc;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// Create + run for <see cref="DeliveryService"/> against the shared <see cref="TestDb"/>,
/// driving the publish orchestration through fake <see cref="IBcAppManagementClient"/>
/// and <see cref="IDeliveryTokenSource"/> seams (no real BC). Covers the snapshot at
/// creation, the validation guards, the happy-path upload→install→poll in dependency
/// order, partial failure (fail + skip the rest), a clean token failure, the claim
/// no-op, and the rules that exist only because Business Central does its own
/// scheduling: a deferred install is handed off rather than watched, and it is refused
/// where BC wouldn't honour our ordering. See <c>.design/saas-delivery.md</c>.
/// </summary>
public sealed class DeliveryServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeAppManagementClient _apps = new();
    private readonly FakeTokenSource _tokens = new();
    private readonly FakeAdminClient _admin = new();
    private readonly DeliveryQueue _queue = new();

    public DeliveryServiceTests()
    {
        _db.OrgContext.IsSiteAdmin = true; // manage rights via the project owner
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task ReleaseBuildNowAsync_creates_delivery_with_snapshot_and_pending_results()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries
            .Include(d => d.Results.OrderBy(r => r.Ordering))
            .SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        delivery.EnvironmentName.Should().Be("Production");
        delivery.DeploymentSchedule.Should().Be(BcDeploymentSchedule.Immediate);
        delivery.SchemaSyncMode.Should().Be(BcSyncMode.Add);
        delivery.Results.Should().HaveCount(2);
        delivery.Results.Select(r => r.AppName).Should().Equal("CRONUS Core", "CRONUS Sales");
        delivery.Results.Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Pending);
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_rejects_a_non_successful_build()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, buildStatus: ProjectBuildStatus.Failed);

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Build");
    }

    [Theory]
    [InlineData(ProjectBuildTarget.NextMinor)]
    [InlineData(ProjectBuildTarget.NextMajor)]
    public async Task ReleaseBuildNowAsync_refuses_a_preview_build(string target)
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await MakePreviewAsync(ctx, seed.BuildId, target);

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        var errors = (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors;
        errors.Should().ContainKey("Build");
        errors["Build"].Should().Contain("preview build");
        (await _db.NewContext().OeProjectDeliveries.AnyAsync(d => d.ProjectBuildId == seed.BuildId)).Should().BeFalse();
    }

    [Fact]
    public async Task ScheduleDeliveryAsync_refuses_a_preview_build_for_later_too()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await MakePreviewAsync(ctx, seed.BuildId, ProjectBuildTarget.NextMajor);

        var act = () => NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddDays(1));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Build");
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_refuses_an_environment_that_is_upgrading()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await ctx.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, "Upgrading"));
        _admin.OnGet = name => new BcEnvironment(name, "Production") { Status = "Upgrading" };

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        var error = (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["ProjectEnvironment"];
        error.Should().Contain("Upgrading", "the refusal names the status the consultant will see in Business Central");
        _admin.Requested.Should().Equal(["Production"], "a refusing stored status is asked again before it turns anyone away");
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_does_not_ask_Business_Central_when_the_stored_status_is_active()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });

        await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        _admin.Requested.Should().BeEmpty("only a refusing status is re-read; the run re-reads before uploading anyway");
    }

    /// <summary>A failed deployment whose environment was Preparing when last read.</summary>
    private async Task<(Seed Seed, int FailedId)> FailedOnPreparingAsync()
    {
        var (seed, failedId) = await FailedReleaseAsync(new[] { "CRONUS Core" }, failOn: "CRONUS Core");
        await using var ctx = _db.NewContext();
        await ctx.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, "Preparing"));
        _admin.Requested.Clear();
        return (seed, failedId);
    }

    [Fact]
    public async Task ReleaseAgainAsync_rereads_a_Preparing_environment_and_deploys_once_it_is_active()
    {
        var (seed, failedId) = await FailedOnPreparingAsync();
        _admin.OnGet = name => new BcEnvironment(name, "Production") { Status = "Active" };

        int againId;
        await using (var ctx = _db.NewContext()) againId = await NewService(ctx).ReleaseAgainAsync(failedId, forceSyncOnce: false);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == againId)).Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        _admin.Requested.Should().Equal(["Production"]);
        var env = await read.OeProjectEnvironments.AsNoTracking().SingleAsync(e => e.Id == seed.EnvironmentId);
        env.Status.Should().Be("Active", "the environment's page shows what Business Central just said");
        env.StatusFetchedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ReleaseAgainAsync_still_refuses_an_environment_that_is_still_Preparing()
    {
        var (seed, failedId) = await FailedOnPreparingAsync();
        _admin.OnGet = name => new BcEnvironment(name, "Production") { Status = "Preparing" };

        await using var ctx = _db.NewContext();
        var act = () => NewService(ctx).ReleaseAgainAsync(failedId, forceSyncOnce: false);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["ProjectEnvironment"].Should().Contain("Preparing right now").And.Contain("Wait for it to finish");
        _admin.Requested.Should().Equal(["Production"]);
        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.CountAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId)).Should().Be(1, "nothing new was queued");
    }

    [Fact]
    public async Task ReleaseAgainAsync_keeps_the_stored_refusal_when_Business_Central_does_not_answer()
    {
        var (_, failedId) = await FailedOnPreparingAsync();
        _admin.OnGet = _ => throw new BcApiException(null, "Couldn't reach the Admin Center API.");

        await using var ctx = _db.NewContext();
        var act = () => NewService(ctx).ReleaseAgainAsync(failedId, forceSyncOnce: false);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["ProjectEnvironment"].Should().Contain("Preparing").And.Contain("couldn't be asked again just now");
    }

    [Fact]
    public async Task ReleaseAgainAsync_says_what_to_fix_when_the_connection_cannot_sign_in()
    {
        var (_, failedId) = await FailedOnPreparingAsync();
        _tokens.Throw = new BcApiException(null, "The Business Central client secret has expired.");

        await using var ctx = _db.NewContext();
        var act = () => NewService(ctx).ReleaseAgainAsync(failedId, forceSyncOnce: false);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["ProjectEnvironment"].Should().Be("The Business Central client secret has expired.",
                "waiting would never help, so the person is told what to fix rather than to try again");
    }

    [Fact]
    public async Task ReleaseAgainAsync_says_so_when_the_environment_is_gone_from_Business_Central()
    {
        var (_, failedId) = await FailedOnPreparingAsync();
        _admin.OnGet = _ => null;

        await using var ctx = _db.NewContext();
        var act = () => NewService(ctx).ReleaseAgainAsync(failedId, forceSyncOnce: false);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["ProjectEnvironment"].Should().Contain("no longer has an environment called 'Production'");
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_refuses_an_on_premises_environment_with_no_service_tier_linked()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await ctx.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Kind, OeEnvironmentKind.OnPremises)
                .SetProperty(e => e.TenantId, "default"));

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        var error = (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["ProjectEnvironment"];
        error.Should().Contain("no longer linked");
        _queue.Reader.TryRead(out _).Should().BeFalse("nothing is queued for a tier there is no way to reach");
    }

    [Fact]
    public async Task RunDeliveryAsync_fails_the_run_when_the_environment_started_upgrading_after_it_was_scheduled()
    {
        int deliveryId;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            // Active at scheduling time - the cached-status gate lets this through.
            deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        }

        // ...and an update lands in Business Central before the worker picks it up.
        _admin.OnGet = name => new BcEnvironment(name, "Production") { Status = "Upgrading" };

        await using (var run = _db.NewContext())
        {
            await NewService(run).RunDeliveryAsync(deliveryId);
        }

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries
            .Include(d => d.Results)
            .SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Contain("Upgrading");
        _admin.Requested.Should().Contain("Production", "the run re-reads the environment before uploading");
        _apps.UploadedOrder.Should().BeEmpty("nothing may be uploaded to an environment that can't take it");

        // The page shouldn't keep showing the status the delivery just contradicted.
        var env = await read.OeProjectEnvironments.AsNoTracking().SingleAsync(e => e.Name == "Production" && e.ProjectId == delivery.ProjectId);
        env.Status.Should().Be("Upgrading");
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_rejects_a_build_from_a_different_build_pipeline()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        // A second build pipeline in the same project, with its own successful build.
        var otherPipeline = await SeedPipelineAsync(ctx, seed.ProjectId);
        var otherBuild = await SeedBuildAsync(ctx, seed.ProjectId, otherPipeline, ProjectBuildStatus.Ready, new[] { "CRONUS Core" });

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, otherBuild);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Build");
    }

    /// <summary>
    /// A release pipeline that draws from a repository's GitHub releases takes the
    /// build that was staged from one - no pipeline of its own, the tag recorded on it -
    /// and nothing else. See <c>.design/github-integration-phase2.md</c> (#632).
    /// </summary>
    [Fact]
    public async Task ReleaseBuildNowAsync_accepts_a_build_staged_from_a_github_release()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);
        var staged = await SeedStagedBuildAsync(ctx, seed.ProjectId, "v1.0.0.0", new[] { "CRONUS Core" });

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, staged);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.AsNoTracking().SingleAsync(d => d.Id == deliveryId);
        delivery.ProjectBuildId.Should().Be(staged);
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_rejects_a_release_staged_from_another_repository_of_the_solution()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);
        var other = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = seed.ProjectId,
            Provider = RepositoryProvider.GitHub, Url = "https://github.com/cronus-dk/cronus-warehouse.git",
            DisplayName = "cronus-warehouse",
        };
        ctx.OeProjectRepositories.Add(other);
        await ctx.SaveChangesAsync();
        // A release of the solution's other repository (#1118).
        var staged = await SeedStagedBuildAsync(ctx, seed.ProjectId, "v2.0.0.0", new[] { "CRONUS Warehouse" }, repositoryId: other.Id);

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, staged);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Build"].Should().Contain("GitHub releases");
        (await _db.NewContext().OeProjectDeliveries.AnyAsync(d => d.ProjectBuildId == staged)).Should().BeFalse();
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_accepts_a_release_staged_through_another_row_for_the_same_github_repository()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);
        var staged = await SeedStagedBuildAsync(ctx, seed.ProjectId, "v1.0.0.0", new[] { "CRONUS Core" });
        // The solution lists the same repository a second time, typed differently, and the
        // deployment pipeline draws from that row (#1178).
        var twin = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = seed.ProjectId,
            Provider = RepositoryProvider.GitHub, Url = "https://www.github.com/CRONUS-dk/cronus-customer",
            DisplayName = "cronus-customer (again)",
        };
        ctx.OeProjectRepositories.Add(twin);
        await ctx.SaveChangesAsync();
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.GithubReleaseRepositoryId, (int?)twin.Id));

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, staged);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.AsNoTracking().SingleAsync(d => d.Id == deliveryId)).ProjectBuildId.Should().Be(staged);
    }

    [Fact]
    public async Task Removing_the_repository_a_release_was_staged_from_clears_the_record_and_keeps_the_build()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = seed.ProjectId,
            Provider = RepositoryProvider.GitHub, Url = "https://github.com/cronus-dk/cronus-customer.git",
            DisplayName = "cronus-customer",
        };
        ctx.OeProjectRepositories.Add(repository);
        await ctx.SaveChangesAsync();
        var staged = await SeedStagedBuildAsync(ctx, seed.ProjectId, "v1.0.0.0", new[] { "CRONUS Core" }, repositoryId: repository.Id);

        await ctx.OeProjectRepositories.Where(r => r.Id == repository.Id).ExecuteDeleteAsync();

        await using var read = _db.NewContext();
        (await read.OeProjectBuilds.AsNoTracking().SingleAsync(b => b.Id == staged))
            .StagedFromRepositoryId.Should().BeNull();
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_rejects_a_staged_build_on_a_pipeline_that_releases_builds()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var staged = await SeedStagedBuildAsync(ctx, seed.ProjectId, "v1.0.0.0", new[] { "CRONUS Core" });

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, staged);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Build");
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_rejects_a_pipeline_build_on_a_release_sourced_pipeline()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Build"].Should().Contain("GitHub releases");
    }

    [Fact]
    public async Task RunDeliveryAsync_publishes_all_apps_in_order_and_marks_deployed()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales", "CRONUS Reports" });
        _apps.StatusByApp["CRONUS Core"] = "succeeded";
        _apps.StatusByApp["CRONUS Sales"] = "succeeded";
        _apps.StatusByApp["CRONUS Reports"] = "succeeded";

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var runCtx = _db.NewContext();
        (await NewService(runCtx).RunDeliveryAsync(deliveryId)).Should().BeTrue();

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries
            .Include(d => d.Results.OrderBy(r => r.Ordering))
            .SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        delivery.ClaimedAt.Should().NotBeNull();
        delivery.StartedAt.Should().NotBeNull();
        delivery.FinishedAt.Should().NotBeNull();
        delivery.Results.Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Completed);
        delivery.Results.Should().OnlyContain(r => r.OperationId != null, "the operation id is what the poll and the admin center key on");
        delivery.Results.Should().OnlyContain(r => r.AppId != null, "BC reads the app id out of the uploaded package");
        // One upload triggered per app, in dependency (stored) order.
        _apps.UploadedOrder.Should().Equal("CRONUS Core", "CRONUS Sales", "CRONUS Reports");
    }

    [Fact]
    public async Task RunDeliveryAsync_marks_failed_and_skips_remaining_when_an_install_fails()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales", "CRONUS Reports" });
        _apps.StatusByApp["CRONUS Core"] = "succeeded";
        _apps.StatusByApp["CRONUS Sales"] = "failed";
        _apps.StatusByApp["CRONUS Reports"] = "succeeded";

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var runCtx = _db.NewContext();
        await NewService(runCtx).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries
            .Include(d => d.Results.OrderBy(r => r.Ordering))
            .SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Contain("CRONUS Sales");
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results[0].Status.Should().Be(ProjectDeliveryResultStatus.Completed);
        results[1].Status.Should().Be(ProjectDeliveryResultStatus.Failed);
        results[2].Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
        // The failed app's dependent was never triggered.
        _apps.UploadedOrder.Should().Equal("CRONUS Core", "CRONUS Sales");
    }

    [Fact]
    public async Task RunDeliveryAsync_fails_cleanly_when_the_token_cannot_be_acquired()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        _tokens.Throw = new BcApiException(null, "The Business Central client secret has expired. Rotate it in Entra and re-enter it before releasing.");

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var runCtx = _db.NewContext();
        await NewService(runCtx).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries
            .Include(d => d.Results)
            .SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Contain("expired");
        delivery.Results.Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Skipped);
        _apps.UploadedOrder.Should().BeEmpty(); // never reached the publish
    }

    [Fact]
    public async Task RunDeliveryAsync_fetches_a_new_token_when_it_expires_between_apps()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales", "CRONUS Service" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        // Each install takes long enough for the token in hand to run out; the token
        // source then has a fresh one (#1113).
        _apps.AfterUpload = () =>
        {
            _apps.ExpiredTokens.Add(_tokens.Token);
            _tokens.Token = "token-" + _tokens.Acquired;
        };

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        delivery.Results.Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Completed);
        _apps.UploadedOrder.Should().Equal("CRONUS Core", "CRONUS Sales", "CRONUS Service");
    }

    [Fact]
    public async Task RunDeliveryAsync_keeps_waiting_with_a_new_token_when_it_expires_during_an_install()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        _apps.AfterUpload = () =>
        {
            _apps.ExpiredTokens.Add(_tokens.Token);
            _tokens.Token = "fresh-token";
        };

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status
            .Should().Be(ProjectDeliveryStatus.Deployed, "a 401 while waiting is the token running out, not the install failing");
    }

    [Fact]
    public async Task A_401_while_waiting_asks_for_a_token_past_the_cache()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        _apps.AfterUpload = () =>
        {
            _apps.ExpiredTokens.Add(_tokens.Token);
            _tokens.Token = "fresh-token";
        };

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        _tokens.Forced.Should().Be(1, "the cached token was just refused, so the cache can't be trusted for the next one");
    }

    [Fact]
    public async Task When_signing_in_again_fails_partway_the_reason_is_kept_and_the_rest_are_skipped()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales", "CRONUS Service" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        // The secret expires while the first app installs.
        _apps.AfterUpload = () => _tokens.Throw = new BcApiException(null, "This solution's own Business Central client secret has expired.");

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results[0].Status.Should().Be(ProjectDeliveryResultStatus.Completed);
        results[1].Status.Should().Be(ProjectDeliveryResultStatus.Failed);
        results[1].Message.Should().Contain("client secret has expired");
        results[2].Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
        _apps.UploadedOrder.Should().Equal("CRONUS Core");
    }

    [Fact]
    public async Task RunDeliveryAsync_is_a_noop_when_the_delivery_is_not_scheduled()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        // Simulate another worker already past the scheduled state.
        await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, ProjectDeliveryStatus.Deployed));

        await using var runCtx = _db.NewContext();
        (await NewService(runCtx).RunDeliveryAsync(deliveryId)).Should().BeFalse("this run claimed nothing, so nothing is announced");

        _apps.UploadedOrder.Should().BeEmpty(); // the claim CAS found it already taken
        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status
            .Should().Be(ProjectDeliveryStatus.Deployed);
    }

    [Fact]
    public async Task RunDeliveryAsync_leaves_a_delivery_scheduled_while_another_deploys_to_the_same_environment()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        var target = await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .Select(d => new { d.ProjectId, d.Project!.BcTenantId }).SingleAsync();

        using (_queue.TryEnterEnvironment(target.BcTenantId, target.ProjectId, "Production"))
        {
            await using var run = _db.NewContext();
            (await NewService(run).RunDeliveryAsync(deliveryId)).Should().BeFalse("another deployment holds the environment");
        }

        _apps.UploadedOrder.Should().BeEmpty();
        await using (var read = _db.NewContext())
        {
            (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status
                .Should().Be(ProjectDeliveryStatus.Scheduled, "it waits for the next sweep rather than failing");
        }

        await using var again = _db.NewContext();
        (await NewService(again).RunDeliveryAsync(deliveryId)).Should().BeTrue("the environment is free once the other deployment ends");
        _queue.TryEnterEnvironment(target.BcTenantId, target.ProjectId, "Production").Should().NotBeNull("the run frees the environment when it ends");
    }

    [Fact]
    public async Task RunDeliveryAsync_waits_for_an_earlier_deployment_to_the_same_environment()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var earlier = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddMinutes(1));
        var later = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddMinutes(2));
        await ctx.OeProjectDeliveries.Where(d => d.Id == earlier || d.Id == later)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ScheduledFor, d => d.ScheduledFor.AddMinutes(-10)));

        await using (var run = _db.NewContext())
        {
            (await NewService(run).RunDeliveryAsync(later)).Should().BeFalse("the earlier deployment goes first");
        }
        await using (var run = _db.NewContext())
        {
            (await NewService(run).RunDeliveryAsync(earlier)).Should().BeTrue();
        }
        await using (var run = _db.NewContext())
        {
            (await NewService(run).RunDeliveryAsync(later)).Should().BeTrue("its turn came once the earlier one ran");
        }
    }

    [Theory]
    [InlineData("not due yet")]
    [InlineData("waiting for approval")]
    [InlineData("pipeline deleted")]
    [InlineData("pipeline disabled")]
    public async Task RunDeliveryAsync_does_not_wait_for_an_earlier_deployment_that_cannot_run_now(string why)
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var earlier = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddMinutes(1));
        var later = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddMinutes(2));
        await ctx.OeProjectDeliveries.Where(d => d.Id == earlier || d.Id == later)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ScheduledFor, d => d.ScheduledFor.AddMinutes(-10)));
        switch (why)
        {
            case "not due yet":
                // Moved to the window's next opening, say (#1124).
                await ctx.OeProjectDeliveries.Where(d => d.Id == earlier)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddHours(5)));
                break;
            case "waiting for approval":
                await ctx.OeProjectDeliveries.Where(d => d.Id == earlier)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, ProjectDeliveryStatus.Proposed));
                break;
            case "pipeline deleted":
            case "pipeline disabled":
                // Only the earlier one's pipeline: give the later one a pipeline of its own.
                var other = await NewReleasePipelineService(ctx).CreateReleasePipelineAsync(new ReleasePipelineInput(
                    seed.ProjectId, null, seed.BuildPipelineId, seed.EnvironmentId, BcDeploymentSchedule.NextMinorUpdate, BcSyncMode.Add));
                await NewReleasePipelineService(ctx).SetReleasePipelineDisabledAsync(other, false);
                await ctx.OeProjectDeliveries.Where(d => d.Id == later)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.ReleasePipelineId, other));
                if (why == "pipeline deleted")
                    await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, DateTime.UtcNow));
                else
                    await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.DisabledAt, DateTime.UtcNow));
                break;
        }

        await using var run = _db.NewContext();
        (await NewService(run).RunDeliveryAsync(later)).Should().BeTrue($"the earlier one is {why}");
    }

    [Fact]
    public async Task EnqueueDueDeliveriesAsync_leaves_what_does_not_fit_a_full_queue_for_the_next_sweep()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddMinutes(5));
        var identity = new ALDevToolbox.Services.AmbientOrganizationScope.OrganizationIdentity(TestDb.DefaultOrgId, UserId: 1, IsSiteAdmin: false, IsSystemOrganization: false);
        var filler = 100_000;
        while (_queue.TryEnqueue(new DeliveryJob(filler++, identity))) { }

        await using var sweep = _db.NewContext();
        var sweepTask = NewService(sweep).EnqueueDueDeliveriesAsync(DateTime.UtcNow.AddMinutes(10));
        (await Task.WhenAny(sweepTask, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(sweepTask, "a full queue never holds the sweep up");
        await sweepTask;

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        while (_queue.Reader.TryRead(out var job)) _queue.Complete(job.DeliveryId);
        await using var next = _db.NewContext();
        await NewService(next).EnqueueDueDeliveriesAsync(DateTime.UtcNow.AddMinutes(10));
        _queue.Reader.TryRead(out var queued).Should().BeTrue("the next sweep picks it up");
        queued!.DeliveryId.Should().Be(deliveryId);
    }

    [Fact]
    public async Task ListDeliveryHistoryAsync_returns_deliveries_with_their_app_rows()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        _apps.StatusByApp["CRONUS Core"] = "succeeded";
        _apps.StatusByApp["CRONUS Sales"] = "succeeded";
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var runCtx = _db.NewContext()) await NewService(runCtx).RunDeliveryAsync(deliveryId);

        var history = await NewService(_db.NewContext()).ListDeliveryHistoryAsync(seed.ReleasePipelineId);

        var row = history.Should().ContainSingle().Subject;
        row.Id.Should().Be(deliveryId);
        row.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        row.IsLive.Should().BeFalse();
        row.Apps.Select(a => a.AppName).Should().Equal("CRONUS Core", "CRONUS Sales");
        row.Apps.Should().OnlyContain(a => a.Status == ProjectDeliveryResultStatus.Completed);
    }

    [Fact]
    public async Task ScheduleDeliveryAsync_for_a_future_time_stays_scheduled_and_is_not_enqueued()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });

        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(3));

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status
            .Should().Be(ProjectDeliveryStatus.Scheduled);
        _queue.Reader.TryRead(out _).Should().BeFalse("a future delivery is left for the scheduler, not enqueued now");
    }

    [Fact]
    public async Task ScheduleDeliveryAsync_due_now_is_enqueued_immediately()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });

        await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow);

        _queue.Reader.TryRead(out _).Should().BeTrue("a release due now is enqueued straight away");
    }

    [Fact]
    public async Task ScheduleDeliveryAsync_flags_a_time_outside_the_window()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await SetWindowAsync(ctx, seed.EnvironmentId, new TimeOnly(22, 0), new TimeOnly(6, 0)); // UTC project tz

        // 12:00 UTC tomorrow is outside a 22:00–06:00 window.
        var outside = new DateTime(DateTime.UtcNow.Year, 1, 2, 12, 0, 0, DateTimeKind.Utc).AddYears(1);
        var insideId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId,
            new DateTime(outside.Year, outside.Month, outside.Day, 23, 0, 0, DateTimeKind.Utc));
        var outsideId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, outside);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == insideId)).ScheduledOutsideWindow.Should().BeFalse();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == outsideId)).ScheduledOutsideWindow.Should().BeTrue();
    }

    [Fact]
    public async Task A_delivery_window_pipeline_records_Immediate_as_sent_and_that_its_rule_chose_the_time()
    {
        await using var ctx = _db.NewContext();
        // Two apps: a deferred schedule would be refused, and the window is not one.
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" },
            deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
        await SetWindowAsync(ctx, seed.EnvironmentId, new TimeOnly(22, 0), new TimeOnly(4, 0)); // UTC project tz
        var opening = UpdateWindow.NextOpeningUtc(new TimeOnly(22, 0), new TimeOnly(4, 0), TimeZoneInfo.Utc,
            DateTime.UtcNow.AddHours(1));
        var byRule = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, opening.AddMinutes(1));

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == byRule);
        delivery.DeploymentSchedule.Should().Be(BcDeploymentSchedule.Immediate,
            "the window is ours: Business Central is told to install on arrival");
        delivery.ScheduledByDeliveryWindow.Should().BeTrue();
        delivery.ScheduledOutsideWindow.Should().BeFalse();
    }

    [Fact]
    public async Task A_delivery_window_pipeline_released_now_sends_Immediate_and_records_the_override()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
        // A one-minute window that has just closed, so "now" is outside it.
        var closed = TimeOnly.FromDateTime(DateTime.UtcNow.AddHours(-2));
        await SetWindowAsync(ctx, seed.EnvironmentId, closed, closed.AddMinutes(1));
        _apps.StatusByApp["CRONUS Core"] = "succeeded";

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using var runCtx = _db.NewContext();
        await NewService(runCtx).RunDeliveryAsync(deliveryId);

        _apps.LastSchedule.Should().Be(BcDeploymentSchedule.Immediate, "our own value never reaches the API");
        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        delivery.ScheduledByDeliveryWindow.Should().BeTrue();
        delivery.ScheduledOutsideWindow.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deployment_the_window_chose_is_moved_when_its_turn_comes_after_the_window_closed(bool personOverrode)
    {
        int deliveryId;
        // Whole minutes, as people set windows: the database keeps microseconds, not ticks.
        var twoHoursAgo = DateTime.UtcNow.AddHours(-2);
        var closed = new TimeOnly(twoHoursAgo.Hour, twoHoursAgo.Minute);
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
            // A one-hour window that closed an hour ago (#1124).
            await SetWindowAsync(ctx, seed.EnvironmentId, closed, closed.AddHours(1));
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddHours(-2))
                    .SetProperty(d => d.ScheduledByDeliveryWindow, true)
                    .SetProperty(d => d.ScheduledOutsideWindow, personOverrode));
        }

        var ran = await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        if (personOverrode)
        {
            ran.Should().BeTrue("someone placed it outside the window on purpose");
            delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
            return;
        }
        ran.Should().BeFalse();
        _apps.UploadedOrder.Should().BeEmpty();
        delivery.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        delivery.ScheduledFor.Should().BeAfter(DateTime.UtcNow);
        UpdateWindow.IsWithin(closed, closed.AddHours(1), TimeZoneInfo.Utc, delivery.ScheduledFor).Should().BeTrue();
        delivery.DiagnosticsLog.Should().Contain("window had closed");
    }

    [Theory]
    // Winter and summer time, on a clock of their own rather than whatever today is (#1179).
    [InlineData("2026-01-14T10:00:00Z")]
    [InlineData("2026-07-14T10:00:00Z")]
    public async Task A_moved_deployment_lands_in_the_window_in_the_solutions_time_zone(string at)
    {
        int deliveryId;
        var clock = new ALDevToolbox.Tests.Auth.FakeTimeProvider(DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture));
        var utcNow = clock.GetUtcNow().UtcDateTime;
        var tz = UpdateWindow.ResolveTimeZone("Europe/Copenhagen");
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(utcNow, tz);
        var nowClock = new TimeOnly(localNow.Hour, localNow.Minute);
        // Closed for the three hours around now and open the rest of the day, so on most
        // clocks the window runs through midnight (start after end).
        var start = nowClock.AddHours(2);
        var end = nowClock.AddHours(-1);
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
            await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.BcTimeZone, "Europe/Copenhagen"));
            await SetWindowAsync(ctx, seed.EnvironmentId, start, end);
            // Scheduled on the clock the run below reads, so no step of the test sees today.
            deliveryId = await NewService(ctx, clock: clock).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, utcNow.AddHours(1));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.ScheduledFor, utcNow.AddMinutes(-90))
                    .SetProperty(d => d.ScheduledByDeliveryWindow, true)
                    .SetProperty(d => d.ScheduledOutsideWindow, false));
        }

        (await NewService(_db.NewContext(), clock: clock).RunDeliveryAsync(deliveryId)).Should().BeFalse();

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.ScheduledFor.Should().BeAfter(utcNow);
        var movedLocal = TimeZoneInfo.ConvertTimeFromUtc(delivery.ScheduledFor, tz);
        new TimeOnly(movedLocal.Hour, movedLocal.Minute).Should().Be(start, "it moves to the window's opening in the solution's own time");
        delivery.DiagnosticsLog.Should().Contain($"at {UpdateWindow.Clock(start)} (Europe/Copenhagen)");
        delivery.DiagnosticsLog.Should().Contain("10:00:00  ", "the log is stamped on the same clock as the row");
    }

    [Fact]
    public async Task A_deployment_the_window_chose_runs_while_the_window_is_open()
    {
        int deliveryId;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
            var opened = TimeOnly.FromDateTime(DateTime.UtcNow.AddMinutes(-30));
            await SetWindowAsync(ctx, seed.EnvironmentId, opened, opened.AddHours(2));
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddMinutes(-10))
                    .SetProperty(d => d.ScheduledByDeliveryWindow, true)
                    .SetProperty(d => d.ScheduledOutsideWindow, false));
        }

        (await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId)).Should().BeTrue();

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status.Should().Be(ProjectDeliveryStatus.Deployed);
    }

    [Fact]
    public async Task A_deployment_the_window_chose_waits_for_a_day_the_window_opens_on()
    {
        int deliveryId;
        var now = DateTime.UtcNow;
        // Whole minutes, as people set windows: the database keeps microseconds, not ticks.
        var openedAt = now.AddMinutes(-30);
        var opened = new TimeOnly(openedAt.Hour, openedAt.Minute);
        // Open at this hour, but only on the day after tomorrow (UTC project tz).
        var onlyDay = now.AddDays(2).DayOfWeek;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
            await SetWindowAsync(ctx, seed.EnvironmentId, opened, opened.AddHours(2), onlyDay.ToDeliveryDay());
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddMinutes(-10))
                    .SetProperty(d => d.ScheduledByDeliveryWindow, true)
                    .SetProperty(d => d.ScheduledOutsideWindow, false));
        }

        (await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId)).Should().BeFalse("today is not one of the window's days");

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        delivery.ScheduledFor.DayOfWeek.Should().Be(onlyDay);
        new TimeOnly(delivery.ScheduledFor.Hour, delivery.ScheduledFor.Minute).Should().Be(opened);
    }

    [Theory]
    [InlineData("still-allowed")]
    [InlineData("disabled")]
    [InlineData("removed")]
    public async Task A_waiting_deployment_checks_again_that_its_person_may_still_deploy(string change)
    {
        var personId = await SeedUserAsync("Ann");
        int deliveryId;
        Seed seed;
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = personId;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.CreatedByUserId, personId)
                    .SetProperty(p => p.Visibility, ProjectVisibility.Private));
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddMinutes(-1)));
        }

        // Hours later (#1125).
        await using (var ctx = _db.NewContext())
        {
            if (change == "disabled")
            {
                await ctx.Users.Where(u => u.Id == personId)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, ALDevToolbox.Domain.Entities.UserStatus.Disabled));
            }
            if (change == "removed")
            {
                // The solution was handed to someone else; Ann is on none of its teams.
                var otherId = await SeedUserAsync("Bo");
                await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.CreatedByUserId, otherId));
            }
        }

        // The worker runs it as the person who scheduled it.
        await using (var run = _db.NewContext())
        {
            (await NewService(run).RunDeliveryAsync(deliveryId)).Should().BeTrue();
        }

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        if (change == "still-allowed")
        {
            delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
            return;
        }
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Be(DeliveryService.SchedulerLostAccess);
        delivery.Results.Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Skipped);
        _apps.UploadedOrder.Should().BeEmpty();
    }

    [Fact]
    public async Task A_site_admins_deployment_queued_for_later_still_runs()
    {
        var adminId = await SeedUserAsync("Ann");
        int deliveryId;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            // A private solution Ann is on no team of; only being a site admin lets her deploy.
            var ownerId = await SeedUserAsync("Bo");
            await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.CreatedByUserId, ownerId)
                    .SetProperty(p => p.Visibility, ProjectVisibility.Private));
            await ctx.Users.Where(u => u.Id == adminId).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsSiteAdmin, true));
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddMinutes(-1))
                    .SetProperty(d => d.TriggeredByUserId, adminId));
        }

        // The scheduler's sweep runs it as Ann, without the site-admin flag on the identity.
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = adminId;
        (await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId)).Should().BeTrue();

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status.Should().Be(ProjectDeliveryStatus.Deployed);
    }

    [Fact]
    public async Task Rescheduling_makes_the_deployment_run_as_the_person_who_rescheduled_it()
    {
        var annId = await SeedUserAsync("Ann");
        var boId = await SeedUserAsync("Bo");
        int deliveryId;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.TriggeredByUserId, annId));
        }

        _db.OrgContext.CurrentUserId = boId;
        await NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.AtTime, DateTime.UtcNow.AddHours(3));

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).TriggeredByUserId.Should().Be(boId);
    }

    [Fact]
    public async Task A_run_queued_for_one_person_leaves_a_deployment_rescheduled_by_another_to_run_as_them()
    {
        var annId = await SeedUserAsync("Ann");
        var boId = await SeedUserAsync("Bo");
        int deliveryId;
        _db.OrgContext.CurrentUserId = annId;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        }
        // Ann's run is waiting in the queue under her identity.
        _queue.Reader.TryRead(out var annsJob).Should().BeTrue();
        annsJob!.Identity.UserId.Should().Be(annId);

        // Bo moves it to now before a worker gets to it. It runs as him from here (#1125),
        // and the queue already holds this deployment, so his run is not added (#1179).
        _db.OrgContext.CurrentUserId = boId;
        await NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.Now);
        _queue.Reader.TryRead(out _).Should().BeFalse();

        // A worker takes Ann's job, as Ann: it leaves the deployment alone.
        _db.OrgContext.CurrentUserId = annId;
        (await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId)).Should().BeFalse();
        _queue.Complete(deliveryId);
        _apps.UploadedOrder.Should().BeEmpty();
        await using (var read = _db.NewContext())
        {
            var waiting = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
            waiting.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
            waiting.TriggeredByUserId.Should().Be(boId);
        }

        // The scheduler's next sweep queues it as Bo, and it runs as him.
        (await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow.AddMinutes(1))).Should().Be(1);
        _queue.Reader.TryRead(out var bosJob).Should().BeTrue();
        bosJob!.Identity.UserId.Should().Be(boId);
        _db.OrgContext.CurrentUserId = boId;
        (await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId)).Should().BeTrue();

        await using var after = _db.NewContext();
        (await after.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status.Should().Be(ProjectDeliveryStatus.Deployed);
    }

    [Fact]
    public async Task EnqueueDueDeliveriesAsync_enqueues_due_rows_and_skips_future_ones()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var svc = NewService(ctx);
        await svc.ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        await svc.ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(5));
        DrainQueue();

        // Sweep at now+2h: the first is due, the second isn't.
        var enqueued = await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow.AddHours(2));

        enqueued.Should().Be(1);
    }

    // ── Stopping a deployment pipeline (#1108, #1131) ─────────────────────────

    [Fact]
    public async Task Disabling_the_pipeline_cancels_its_scheduled_and_dismisses_its_prepared_deployments()
    {
        int scheduledId, proposedId;
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
            proposedId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
            scheduledId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            DrainQueue();
        }

        await using (var ctx = _db.NewContext())
        {
            var counts = await NewReleasePipelineService(ctx).CountWaitingDeploymentsAsync(seed.ReleasePipelineId);
            counts.Should().Be(new WaitingDeploymentCounts(2, 0));
            await NewReleasePipelineService(ctx).SetReleasePipelineDisabledAsync(seed.ReleasePipelineId, true);
        }

        // The time comes: neither the sweep nor a stale queue entry runs it.
        (await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow.AddHours(2))).Should().Be(0);
        (await NewService(_db.NewContext()).RunDeliveryAsync(scheduledId)).Should().BeFalse();
        _apps.UploadedOrder.Should().BeEmpty();

        await using var read = _db.NewContext();
        var rows = await read.OeProjectDeliveries.Include(d => d.Results)
            .Where(d => d.Id == scheduledId || d.Id == proposedId)
            .ToDictionaryAsync(d => d.Id);
        rows[scheduledId].Status.Should().Be(ProjectDeliveryStatus.Cancelled);
        rows[scheduledId].FinishedAt.Should().NotBeNull();
        rows[scheduledId].DiagnosticsLog.Should().Contain("The deployment pipeline was disabled");
        rows[proposedId].Status.Should().Be(ProjectDeliveryStatus.Dismissed);
        rows[proposedId].DismissReason.Should().Be("The deployment pipeline was disabled");
        rows.Values.SelectMany(d => d.Results).Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Skipped);
    }

    // ── Deleting the solution (#1229) ──────────────────────────────────────────

    [Fact]
    public async Task Deleting_the_solution_stops_its_pipelines_and_sets_aside_what_waits()
    {
        int scheduledId, proposedId;
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
            proposedId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
            scheduledId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            DrainQueue();
        }

        await using (var ctx = _db.NewContext())
        {
            await NewProjectService(ctx).SoftDeleteProjectAsync(seed.ProjectId);
        }

        (await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow.AddHours(2))).Should().Be(0);
        (await NewService(_db.NewContext()).RunDeliveryAsync(scheduledId)).Should().BeFalse();
        _apps.UploadedOrder.Should().BeEmpty();

        await using var read = _db.NewContext();
        var rows = await read.OeProjectDeliveries.Include(d => d.Results)
            .Where(d => d.Id == scheduledId || d.Id == proposedId)
            .ToDictionaryAsync(d => d.Id);
        rows[scheduledId].Status.Should().Be(ProjectDeliveryStatus.Cancelled);
        rows[scheduledId].DiagnosticsLog.Should().Contain("The solution was deleted");
        rows[proposedId].Status.Should().Be(ProjectDeliveryStatus.Dismissed);
        rows[proposedId].DismissReason.Should().Be("The solution was deleted");
        rows.Values.SelectMany(d => d.Results).Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Skipped);

        (await read.OePipelines.SingleAsync(p => p.Id == seed.BuildPipelineId)).DeletedAt.Should().NotBeNull();
        (await read.OeReleasePipelines.SingleAsync(r => r.Id == seed.ReleasePipelineId)).DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Pipelines_of_a_solution_deleted_before_they_were_stopped_are_neither_listed_nor_deployed()
    {
        int deliveryId;
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(5));
            DrainQueue();
            // A solution deleted before the delete stopped its pipelines.
            await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.DeletedAt, DateTime.UtcNow));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddMinutes(-1)));
        }

        (await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId)).Should().BeFalse();
        (await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow)).Should().Be(0);
        _apps.UploadedOrder.Should().BeEmpty();

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Cancelled);
        delivery.DiagnosticsLog.Should().Contain("The solution was deleted");

        (await NewReleasePipelineService(read).ListReleasePipelinesAsync()).Should().BeEmpty();
        (await NewPipelineService(read).ListPipelinesAsync()).Should().BeEmpty();
    }

    // ── Disabling a deployment pipeline (#1131) ───────────────────────────────

    [Fact]
    public async Task Disabling_the_pipeline_cancels_what_waits_and_refuses_new_deployments_until_enabled()
    {
        int scheduledId, proposedId;
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
            proposedId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
            scheduledId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            DrainQueue();
        }

        await NewReleasePipelineService(_db.NewContext()).SetReleasePipelineDisabledAsync(seed.ReleasePipelineId, true);

        await using (var read = _db.NewContext())
        {
            var rows = await read.OeProjectDeliveries.Where(d => d.Id == scheduledId || d.Id == proposedId).ToDictionaryAsync(d => d.Id);
            rows[scheduledId].Status.Should().Be(ProjectDeliveryStatus.Cancelled);
            rows[scheduledId].DiagnosticsLog.Should().Contain(ReleasePipelineService.DisabledPipelineReason);
            rows[proposedId].Status.Should().Be(ProjectDeliveryStatus.Dismissed);
            rows[proposedId].DismissReason.Should().Be(ReleasePipelineService.DisabledPipelineReason);
            (await read.OeReleasePipelines.SingleAsync(r => r.Id == seed.ReleasePipelineId)).DisabledAt.Should().NotBeNull();
        }

        var deploy = () => NewService(_db.NewContext()).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        (await deploy.Should().ThrowAsync<PlanValidationException>()).Which.Errors["ReleasePipeline"]
            .Should().Be(DeliveryService.DisabledRefusal);
        (await NewService(_db.NewContext()).ProposeReleasesForBuildAsync(seed.BuildId)).Should().BeEmpty("a disabled pipeline prepares nothing");

        await NewReleasePipelineService(_db.NewContext()).SetReleasePipelineDisabledAsync(seed.ReleasePipelineId, false);

        (await _db.NewContext().OeReleasePipelines.SingleAsync(r => r.Id == seed.ReleasePipelineId)).DisabledAt.Should().BeNull();
        (await NewService(_db.NewContext()).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1)))
            .Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task The_sweep_cancels_a_scheduled_deployment_of_a_disabled_pipeline()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        // Disabled behind the service's back: what a disable racing the schedule leaves behind.
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.DisabledAt, DateTime.UtcNow));

        (await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow.AddHours(2))).Should().Be(0);

        var row = await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        row.Status.Should().Be(ProjectDeliveryStatus.Cancelled);
        row.DiagnosticsLog.Should().Contain(ReleasePipelineService.DisabledPipelineReason);
    }

    [Fact]
    public async Task A_prepared_deployment_on_a_disabled_pipeline_cannot_be_approved_and_the_sweep_dismisses_it()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        var proposedId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
        // Disabled behind the service's back: what a proposal racing the disable leaves behind.
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.DisabledAt, DateTime.UtcNow));

        var approve = () => NewService(_db.NewContext()).ApproveProposalAsync(proposedId);
        (await approve.Should().ThrowAsync<PlanValidationException>()).Which.Errors["ReleasePipeline"]
            .Should().Be(DeliveryService.DisabledRefusal);

        await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow);

        var row = await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == proposedId);
        row.Status.Should().Be(ProjectDeliveryStatus.Dismissed);
        row.DismissReason.Should().Be(ReleasePipelineService.DisabledPipelineReason);
    }

    [Fact]
    public async Task Someone_who_manages_the_solution_can_disable_and_archive_a_deployment_pipeline()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = await SeedUserAsync("Team Member");

        var svc = NewReleasePipelineService(_db.NewContext());
        (await svc.CanManageAsync(seed.ReleasePipelineId)).Should().BeTrue("the solution is open to everyone in the organisation");
        await svc.SetReleasePipelineDisabledAsync(seed.ReleasePipelineId, true);
        await NewReleasePipelineService(_db.NewContext()).SetReleasePipelineArchivedAsync(seed.ReleasePipelineId, true);

        var rp = await _db.NewContext().OeReleasePipelines.SingleAsync(r => r.Id == seed.ReleasePipelineId);
        rp.DeletedAt.Should().BeNull();
        rp.DisabledAt.Should().NotBeNull();
        rp.ArchivedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Disabling_the_pipeline_leaves_a_deployment_already_running_alone()
    {
        int deliveryId;
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, ProjectDeliveryStatus.Installing));
        }

        await using (var ctx = _db.NewContext())
        {
            (await NewReleasePipelineService(ctx).CountWaitingDeploymentsAsync(seed.ReleasePipelineId))
                .Should().Be(new WaitingDeploymentCounts(0, 0));
            await NewReleasePipelineService(ctx).SetReleasePipelineDisabledAsync(seed.ReleasePipelineId, true);
        }

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status
            .Should().Be(ProjectDeliveryStatus.Installing, "a deployment already under way is not cancelled under the worker");
    }

    [Fact]
    public async Task CountWaitingDeploymentsAsync_counts_only_what_business_central_still_holds()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var svc = NewService(ctx);
        // An old handed-off run a later one replaced, and the newest, which BC still holds.
        var replaced = await svc.ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        var held = await svc.ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(2));
        foreach (var id in new[] { replaced, held })
        {
            await ctx.OeProjectDeliveries.Where(d => d.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, ProjectDeliveryStatus.HandedOff));
            await ctx.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, ProjectDeliveryResultStatus.Scheduled)
                    .SetProperty(r => r.AppId, Guid.NewGuid().ToString()));
        }
        await svc.ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(3));

        var counts = await NewReleasePipelineService(_db.NewContext()).CountWaitingDeploymentsAsync(seed.ReleasePipelineId);

        counts.Should().Be(new WaitingDeploymentCounts(1, 1), "the older handed-off run was replaced, so Business Central no longer holds it");
    }

    [Fact]
    public async Task A_scheduled_deployment_left_on_a_deleted_pipeline_is_cancelled_by_the_sweep()
    {
        int deliveryId;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(5));
            DrainQueue();
            // Deleted before the delete cancelled anything, or while a deployment was being made.
            await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, DateTime.UtcNow));
            await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddMinutes(-1)));
        }

        // A queue entry from before the delete is refused by the claim...
        (await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId)).Should().BeFalse();
        // ...and the sweep cancels the row, due or not.
        (await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow)).Should().Be(0);

        _apps.UploadedOrder.Should().BeEmpty();
        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Cancelled);
        delivery.Results.Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Skipped);
    }

    [Fact]
    public async Task A_prepared_deployment_left_on_a_deleted_pipeline_is_dismissed_by_the_sweep_and_stops_asking()
    {
        int deliveryId, ownerId;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
            // Prepared just after the delete's own pass over the pipeline (#1179).
            deliveryId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
            await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, DateTime.UtcNow));
            ownerId = await SeedUserAsync("Ann");
            ctx.UserNotifications.Add(new ALDevToolbox.Domain.Entities.UserNotification
            {
                UserId = ownerId, OrganizationId = TestDb.DefaultOrgId,
                Category = ALDevToolbox.Domain.Entities.NotificationCategory.Deployments,
                Title = "Waiting for approval: CRONUS Core to Production", Path = $"/pipelines/deployments/{seed.ReleasePipelineId}",
                CreatedAt = DateTime.UtcNow, Subject = NotificationSubject.Delivery(deliveryId),
            });
            await ctx.SaveChangesAsync();
        }

        (await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow)).Should().Be(0);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Dismissed);
        delivery.DismissReason.Should().Be("The deployment pipeline was deleted");
        delivery.FinishedAt.Should().NotBeNull();
        delivery.Results.Should().OnlyContain(r =>
            r.Status == ProjectDeliveryResultStatus.Skipped && r.Message == "Not sent: the deployment pipeline was deleted.");
        (await read.UserNotifications.SingleAsync(n => n.UserId == ownerId)).ReadAt
            .Should().NotBeNull("nobody can approve a deployment of a deleted pipeline");
    }

    [Fact]
    public async Task FailInterruptedDeliveriesAsync_fails_orphaned_in_progress_runs()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        // Simulate a crash mid-publish.
        await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Uploading)
                .SetProperty(d => d.ClaimedAt, DateTime.UtcNow.AddMinutes(-5)));

        var failed = await NewService(_db.NewContext()).FailInterruptedDeliveriesAsync(claimedBeforeUtc: DateTime.UtcNow);

        failed.Should().HaveCount(1);
        await using var read = _db.NewContext();
        var d = await read.OeProjectDeliveries.Include(x => x.Results).SingleAsync(x => x.Id == deliveryId);
        d.Status.Should().Be(ProjectDeliveryStatus.Failed);
        d.FailureMessage.Should().Contain("interrupted");
        d.Results.Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Skipped);
    }

    [Fact]
    public async Task FailInterruptedDeliveriesAsync_leaves_a_deployment_claimed_since_the_restart_running()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var svc = NewService(ctx);
        var orphan = await svc.ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        var running = await svc.ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(2));
        var startedAt = DateTime.UtcNow;
        // One was mid-publish when the old process died; the other was claimed by this
        // process's worker before the scheduler's first sweep came round (#1114).
        await ctx.OeProjectDeliveries.Where(d => d.Id == orphan)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Installing)
                .SetProperty(d => d.ClaimedAt, startedAt.AddMinutes(-3)));
        await ctx.OeProjectDeliveries.Where(d => d.Id == running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Installing)
                .SetProperty(d => d.ClaimedAt, startedAt.AddSeconds(10)));

        var failed = await NewService(_db.NewContext()).FailInterruptedDeliveriesAsync(startedAt);

        failed.Should().Equal(orphan);
        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == running)).Status.Should().Be(ProjectDeliveryStatus.Installing);
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == running)).FailureMessage.Should().BeNull();
    }

    [Fact]
    public async Task A_deployment_interrupted_by_shutdown_is_saved_as_failed_with_the_installing_app_not_confirmed()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        _apps.StatusByApp["CRONUS Core"] = "running";
        using var shutdown = new CancellationTokenSource();
        // The app stops while Business Central is installing the first app (#1115).
        _apps.AfterUpload = shutdown.Cancel;

        await using (var run = _db.NewContext())
        {
            // Reported as a run that happened, so the worker still tells the person behind
            // it: after the restart nothing else will (#1179).
            (await NewService(run).RunDeliveryAsync(deliveryId, shutdown.Token)).Should().BeTrue();
        }

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed, "the failure is saved although the token was cancelled");
        delivery.FailureMessage.Should().Contain("shutting down");
        var core = delivery.Results.Single(r => r.AppName == "CRONUS Core");
        core.Status.Should().Be(ProjectDeliveryResultStatus.Unconfirmed, "Business Central may still install it");
        core.Message.Should().Be(DeliveryService.InterruptedAppMessage);
        delivery.Results.Single(r => r.AppName == "CRONUS Sales").Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
    }

    [Fact]
    public async Task FailInterruptedDeliveriesAsync_does_not_call_an_installing_app_skipped()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, ProjectDeliveryStatus.Installing)
                .SetProperty(d => d.ClaimedAt, DateTime.UtcNow.AddMinutes(-5)));
        await ctx.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == deliveryId && r.AppName == "CRONUS Core")
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ProjectDeliveryResultStatus.Installing));

        await using (var sweep = _db.NewContext())
        {
            await NewService(sweep).FailInterruptedDeliveriesAsync(DateTime.UtcNow);
        }

        await using var read = _db.NewContext();
        var results = await read.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == deliveryId).ToListAsync();
        var core = results.Single(r => r.AppName == "CRONUS Core");
        core.Status.Should().Be(ProjectDeliveryResultStatus.Unconfirmed);
        core.Message.Should().Be(DeliveryService.InterruptedAppMessage);
        results.Single(r => r.AppName == "CRONUS Sales").Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
    }

    [Fact]
    public async Task CancelDeliveryAsync_cancels_a_scheduled_delivery_but_refuses_a_claimed_one()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var scheduledId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));

        await NewService(_db.NewContext()).CancelDeliveryAsync(scheduledId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == scheduledId)).Status
            .Should().Be(ProjectDeliveryStatus.Cancelled);

        // A claimed delivery can no longer be cancelled.
        var claimedId = await NewService(_db.NewContext()).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        await ctx.OeProjectDeliveries.Where(d => d.Id == claimedId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, ProjectDeliveryStatus.Claimed));
        var act = () => NewService(_db.NewContext()).CancelDeliveryAsync(claimedId);
        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Delivery");
    }

    [Fact]
    public async Task Archiving_and_restoring_are_refused_without_manage_rights()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await NewReleasePipelineService(ctx).SetReleasePipelineDisabledAsync(seed.ReleasePipelineId, true);
        await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Visibility, ProjectVisibility.ReadOnly));
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = await SeedUserAsync("Someone else");

        var archive = () => NewReleasePipelineService(_db.NewContext()).SetReleasePipelineArchivedAsync(seed.ReleasePipelineId, true);
        await archive.Should().ThrowAsync<ProjectAccessDeniedException>();
        (await _db.NewContext().OeReleasePipelines.SingleAsync(r => r.Id == seed.ReleasePipelineId)).ArchivedAt.Should().BeNull();

        await _db.NewContext().OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ArchivedAt, DateTime.UtcNow));
        var restore = () => NewReleasePipelineService(_db.NewContext()).SetReleasePipelineArchivedAsync(seed.ReleasePipelineId, false);
        await restore.Should().ThrowAsync<ProjectAccessDeniedException>();
        (await _db.NewContext().OeReleasePipelines.SingleAsync(r => r.Id == seed.ReleasePipelineId)).ArchivedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task CancelDeliveryAsync_is_refused_without_manage_rights()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Visibility, ProjectVisibility.ReadOnly));
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = await SeedUserAsync("Someone else");

        var act = () => NewService(_db.NewContext()).CancelDeliveryAsync(deliveryId);

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
        (await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status
            .Should().Be(ProjectDeliveryStatus.Scheduled, "a refused cancel leaves the delivery as it was");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_moves_a_scheduled_delivery_to_a_picked_time()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        var newTime = DateTime.UtcNow.AddHours(8);

        await NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.AtTime, newTime);

        await using var read = _db.NewContext();
        var d = await read.OeProjectDeliveries.SingleAsync(x => x.Id == deliveryId);
        d.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        d.ScheduledFor.Should().BeCloseTo(newTime, TimeSpan.FromSeconds(1));
        d.DeploymentSchedule.Should().Be(BcDeploymentSchedule.Immediate);
        _queue.Reader.TryRead(out _).Should().BeFalse("a later time is left for the scheduler");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_asks_for_a_time_when_none_was_picked()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.AtTime, atUtc: null);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("ScheduledFor");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_is_refused_without_manage_rights()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var when = DateTime.UtcNow.AddHours(1);
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, when);
        await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Visibility, ProjectVisibility.ReadOnly));
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = await SeedUserAsync("Someone else");

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.AtTime, DateTime.UtcNow.AddHours(8));

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
        (await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).ScheduledFor
            .Should().BeCloseTo(when, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_refuses_a_picked_time_that_has_gone()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.AtTime, DateTime.UtcNow.AddHours(-2));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("ScheduledFor");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_now_queues_it_straight_away_and_records_the_closed_window()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
        // A one-minute window twelve hours away is shut now.
        var shut = TimeOnly.FromDateTime(DateTime.UtcNow.AddHours(12));
        await SetWindowAsync(ctx, seed.EnvironmentId, shut, shut.AddMinutes(1));
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(12));
        DrainQueue();

        await NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.Now);

        await using var read = _db.NewContext();
        var d = await read.OeProjectDeliveries.SingleAsync(x => x.Id == deliveryId);
        d.ScheduledFor.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
        d.ScheduledByDeliveryWindow.Should().BeFalse();
        d.ScheduledOutsideWindow.Should().BeTrue();
        _queue.Reader.TryRead(out var job).Should().BeTrue("now means the worker takes it at once");
        job!.DeliveryId.Should().Be(deliveryId);
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_to_the_delivery_window_takes_its_next_opening()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var start = TimeOnly.FromDateTime(DateTime.UtcNow.AddHours(6));
        await SetWindowAsync(ctx, seed.EnvironmentId, start, start.AddMinutes(30));
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));

        await NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.DeliveryWindow);

        await using var read = _db.NewContext();
        var d = await read.OeProjectDeliveries.SingleAsync(x => x.Id == deliveryId);
        TimeOnly.FromDateTime(d.ScheduledFor).Should().BeCloseTo(start, TimeSpan.FromMinutes(1));
        d.ScheduledFor.Should().BeAfter(DateTime.UtcNow);
        d.ScheduledByDeliveryWindow.Should().BeTrue();
        d.ScheduledOutsideWindow.Should().BeFalse();
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_refuses_the_delivery_window_when_the_environment_has_none()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.DeliveryWindow);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Timing");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_to_the_next_minor_update_hands_it_to_business_central_now()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await MirrorInstalledAsync(ctx, seed, "CRONUS Core");
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(4));
        DrainQueue();

        await NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.NextMinorUpdate);

        await using var read = _db.NewContext();
        var d = await read.OeProjectDeliveries.SingleAsync(x => x.Id == deliveryId);
        d.DeploymentSchedule.Should().Be(BcDeploymentSchedule.NextMinorUpdate);
        d.ScheduledOutsideWindow.Should().BeFalse("Business Central's update runs on Microsoft's schedule, not ours");
        _queue.Reader.TryRead(out _).Should().BeTrue("the apps go up now and wait in Business Central");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_refuses_a_later_update_for_an_app_the_environment_does_not_have()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(4));

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.NextMajorUpdate);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Timing"].Should().Contain("isn't installed");
        (await NewService(_db.NewContext()).GetRescheduleOptionsAsync(deliveryId))!.LaterUpdateUnavailable.Should().Contain("isn't installed");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_refuses_a_later_update_for_several_apps()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        await MirrorInstalledAsync(ctx, seed, "CRONUS Core", "CRONUS Sales");
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(4));

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.NextMinorUpdate);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Timing"].Should().Contain("2 apps");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_refuses_a_delivery_that_has_started()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, ProjectDeliveryStatus.Claimed));

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.Now);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Delivery");
        (await NewService(_db.NewContext()).GetRescheduleOptionsAsync(deliveryId)).Should().BeNull();
    }

    [Fact]
    public async Task GetRescheduleOptionsAsync_opens_on_the_delivery_window_for_a_window_booking()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
        var start = TimeOnly.FromDateTime(DateTime.UtcNow.AddHours(6));
        await SetWindowAsync(ctx, seed.EnvironmentId, start, start.AddMinutes(30));
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(6).AddMinutes(1));

        var options = await NewService(_db.NewContext()).GetRescheduleOptionsAsync(deliveryId);

        options.Should().NotBeNull();
        options!.CurrentTiming.Should().Be(RescheduleTiming.DeliveryWindow);
        options.NextWindowOpeningUtc.Should().NotBeNull();
        options.LaterUpdateUnavailable.Should().Contain("isn't installed");
    }

    // ── Boundaries, on a clock of the test's own (#1439) ─────────────────

    /// <summary>A clock that stays at <paramref name="utc"/>, to the whole second, so a boundary can be met exactly.</summary>
    private static ALDevToolbox.Tests.Auth.FakeTimeProvider ClockAt(DateTime utc) =>
        new(new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero));

    [Theory]
    [InlineData(-60, true)]
    [InlineData(-61, false)]
    public async Task A_picked_time_counts_as_now_for_the_minute_spent_in_the_dialog_and_no_longer(int secondsAgo, bool accepted)
    {
        var clock = ClockAt(DateTime.UtcNow);
        var now = clock.GetUtcNow().UtcDateTime;
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx, clock: clock).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, now.AddHours(1));

        var act = () => NewService(_db.NewContext(), clock: clock)
            .RescheduleDeliveryAsync(deliveryId, RescheduleTiming.AtTime, now.AddSeconds(secondsAgo));

        if (accepted)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("ScheduledFor")
                .WhoseValue.Should().Contain("hasn't happened yet");
        }
    }

    [Theory]
    // A second before the 22:00-23:00 window opens, the moment it opens, its last
    // second, and the moment it closes: the window is [start, end).
    [InlineData("21:59:59", 0, "22:00:00")]
    [InlineData("22:00:00", 0, "22:00:00")]
    [InlineData("22:59:59", 0, "22:59:59")]
    [InlineData("23:00:00", 1, "22:00:00")]
    public async Task The_reschedule_dialog_offers_the_windows_next_opening(string at, int daysLater, string opening)
    {
        // Tomorrow rather than a fixed date, so the slot never falls into the past.
        var day = DateTime.UtcNow.Date.AddDays(1);
        var clock = ClockAt(day + TimeSpan.Parse(at, System.Globalization.CultureInfo.InvariantCulture));
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await SetWindowAsync(ctx, seed.EnvironmentId, new TimeOnly(22, 0), new TimeOnly(23, 0));
        var deliveryId = await NewService(ctx, clock: clock)
            .ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, clock.GetUtcNow().UtcDateTime.AddDays(3));

        var options = await NewService(_db.NewContext(), clock: clock).GetRescheduleOptionsAsync(deliveryId);

        options!.NextWindowOpeningUtc.Should().Be(
            day.AddDays(daysLater) + TimeSpan.Parse(opening, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task RunDeliveryAsync_leaves_a_queued_delivery_alone_once_it_was_moved_to_later()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        // Due now, so it is queued; then moved to tomorrow before the worker gets to it.
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ScheduledFor, DateTime.UtcNow.AddDays(1)));

        var ran = await NewService(_db.NewContext()).RunDeliveryAsync(deliveryId);

        ran.Should().BeFalse("the stale queue entry must not install a deployment booked for tomorrow");
        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        _apps.UploadedOrder.Should().BeEmpty();
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_back_from_a_later_update_to_a_time_sends_it_immediate_again()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, schemaSyncMode: BcSyncMode.ForceSync);
        await MirrorInstalledAsync(ctx, seed, "CRONUS Core");
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(4));
        await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeploymentSchedule, BcDeploymentSchedule.NextMajorUpdate));

        (await NewService(_db.NewContext()).GetRescheduleOptionsAsync(deliveryId))!.CurrentTiming
            .Should().Be(RescheduleTiming.NextMajorUpdate);
        await NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.AtTime, DateTime.UtcNow.AddHours(6));

        await using var read = _db.NewContext();
        var d = await read.OeProjectDeliveries.SingleAsync(x => x.Id == deliveryId);
        d.DeploymentSchedule.Should().Be(BcDeploymentSchedule.Immediate);
        d.SchemaSyncMode.Should().Be(BcSyncMode.ForceSync, "a reschedule changes when, not how");
    }

    [Fact]
    public async Task RescheduleDeliveryAsync_to_an_open_delivery_window_queues_it_now()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var now = TimeOnly.FromDateTime(DateTime.UtcNow);
        await SetWindowAsync(ctx, seed.EnvironmentId, now.AddHours(-1), now.AddHours(1));
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(5));

        await NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.DeliveryWindow);

        _queue.Reader.TryRead(out var job).Should().BeTrue("the window is open, so it goes now");
        job!.DeliveryId.Should().Be(deliveryId);
    }

    /// <summary>Gives the build's apps ids and puts them in the environment's app list as last read.</summary>
    private static async Task MirrorInstalledAsync(AppDbContext ctx, Seed seed, params string[] appNames)
    {
        foreach (var name in appNames)
        {
            var appId = Guid.NewGuid();
            await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId && a.AppName == name)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.AppId, appId.ToString()));
            ctx.OeEnvironmentApps.Add(new OeEnvironmentApp
            {
                OrganizationId = TestDb.DefaultOrgId, EnvironmentId = seed.EnvironmentId, AppId = appId,
                Name = name, Publisher = "CRONUS A/S", Version = "0.9.0.0", FetchedAt = DateTime.UtcNow,
            });
        }
        await ctx.SaveChangesAsync();
    }

    // ── Moving a deployment Business Central is holding (#1097) ────────────────

    /// <summary>A one-app deployment handed to Business Central for its next minor update.</summary>
    private async Task<(Seed Seed, int DeliveryId)> HandedOffAsync()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        _apps.Installed.Add(InstalledApp("CRONUS Core"));
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);
        DrainQueue();
        return (seed, deliveryId);
    }

    [Fact]
    public async Task Moving_a_held_deployment_on_an_on_premises_environment_is_refused_before_anything_is_claimed()
    {
        // #1374 review: the capability is checked before the move claims anything, so the
        // refusal is a validation error in words, not an exception after a half move.
        var (seed, heldId) = await HandedOffAsync();
        await using (var flip = _db.NewContext())
        {
            await flip.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Kind, OeEnvironmentKind.OnPremises));
        }

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);

        var error = (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Delivery"];
        error.Should().Be(DeliveryService.WaitsForUpdateRefusal("Production"));
        _apps.Removed.Should().BeEmpty("nothing was cancelled");
        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.CountAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId))
            .Should().Be(1, "no replacement was written");
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == heldId)).Status.Should().Be(ProjectDeliveryStatus.HandedOff);
    }

    [Fact]
    public async Task Moving_a_held_deployment_to_now_cancels_business_centrals_copy_and_deploys_it_again()
    {
        var (seed, heldId) = await HandedOffAsync();
        await using (var check = _db.NewContext())
        {
            (await NewService(check).GetRescheduleOptionsAsync(heldId))!.HeldByBusinessCentral.Should().BeTrue();
        }

        var newId = await NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);

        newId.Should().NotBe(heldId, "Business Central's copy can't be moved, only replaced");
        await using var read = _db.NewContext();
        var held = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == heldId);
        var result = held.Results.Single();
        _apps.Removed.Should().ContainSingle().Which.Should().Be(
            (Guid.Parse(result.AppId!), result.AppVersion, BcDeploymentSchedule.NextMinorUpdate));
        held.Status.Should().Be(ProjectDeliveryStatus.Cancelled);
        held.DiagnosticsLog.Should().Contain($"deployment #{newId}");
        result.Status.Should().Be(ProjectDeliveryResultStatus.Skipped);

        var moved = await read.OeProjectDeliveries.SingleAsync(d => d.Id == newId);
        moved.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        moved.ProjectBuildId.Should().Be(seed.BuildId);
        moved.DeploymentSchedule.Should().Be(BcDeploymentSchedule.Immediate);
        moved.ScheduledFor.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        _queue.Reader.TryRead(out var job).Should().BeTrue();
        job!.DeliveryId.Should().Be(newId);
    }

    [Fact]
    public async Task Moving_a_held_deployment_to_a_picked_time_books_the_new_one_for_then()
    {
        var (_, heldId) = await HandedOffAsync();
        var at = DateTime.UtcNow.AddDays(2);

        var newId = await NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.AtTime, at);

        await using var read = _db.NewContext();
        var moved = await read.OeProjectDeliveries.SingleAsync(d => d.Id == newId);
        moved.ScheduledFor.Should().BeCloseTo(at, TimeSpan.FromSeconds(1));
        moved.DeploymentSchedule.Should().Be(BcDeploymentSchedule.Immediate);
        _queue.Reader.TryRead(out _).Should().BeFalse("it isn't due yet");
    }

    [Fact]
    public async Task A_move_parks_its_replacement_until_business_centrals_copy_is_cancelled()
    {
        var (_, heldId) = await HandedOffAsync();
        string? statusDuringCancel = null;
        _apps.DuringRemove = async () =>
        {
            await using var peek = _db.NewContext();
            statusDuringCancel = await peek.OeProjectDeliveries.Where(d => d.Id != heldId).Select(d => d.Status).SingleAsync();
        };

        var newId = await NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);

        statusDuringCancel.Should().Be(ProjectDeliveryStatus.Proposed,
            "a move stopped half way must leave the replacement for a person, not the scheduler");
        await using var read = _db.NewContext();
        var moved = await read.OeProjectDeliveries.SingleAsync(d => d.Id == newId);
        moved.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        moved.TriggeredByUserId.Should().Be(_db.OrgContext.CurrentUserId);
    }

    [Fact]
    public async Task A_move_whose_replacement_was_dismissed_meanwhile_says_nothing_will_install()
    {
        var (_, heldId) = await HandedOffAsync();
        _apps.DuringRemove = async () =>
        {
            await using var other = _db.NewContext();
            await other.OeProjectDeliveries.Where(d => d.Id != heldId)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, ProjectDeliveryStatus.Dismissed));
        };

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Delivery"].Should().Contain("nothing will install");
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task When_business_central_refuses_the_cancel_nothing_is_moved()
    {
        var (_, heldId) = await HandedOffAsync();
        _apps.RemoveRefusal = "No scheduled operation found.";

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Delivery"].Should().Contain("nothing was changed");
        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.CountAsync()).Should().Be(1, "the replacement is removed again");
        (await read.OeProjectDeliveries.SingleAsync()).Status.Should().Be(ProjectDeliveryStatus.HandedOff);
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_held_deployment_can_only_be_moved_once()
    {
        var (_, heldId) = await HandedOffAsync();
        await NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.AtTime, DateTime.UtcNow.AddDays(2));

        var again = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);

        await again.Should().ThrowAsync<PlanValidationException>();
        _apps.Removed.Should().ContainSingle();
        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.CountAsync()).Should().Be(2, "one held run and the one that replaced it");
    }

    /// <summary>
    /// The cancel's answer is lost (a timeout, the page closing). Whether the move finishes
    /// is settled by asking Business Central what it still holds, so a dropped copy is
    /// always replaced and a kept one never doubled.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancel_whose_answer_is_lost_is_settled_by_what_business_central_still_holds(bool reachedIt)
    {
        var (_, heldId) = await HandedOffAsync();
        await using (var ctx = _db.NewContext())
        {
            var result = await ctx.OeProjectDeliveryResults.SingleAsync(r => r.ProjectDeliveryId == heldId);
            _apps.Scheduled.Add(ScheduledOperation(Guid.Parse(result.AppId!), "CRONUS Core", result.AppVersion, BcDeploymentSchedule.NextMinorUpdate));
        }
        _apps.RemoveFault = new HttpRequestException("The connection was reset.");
        _apps.RemoveTakesEffect = reachedIt;

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);

        await using var read = _db.NewContext();
        if (reachedIt)
        {
            await act.Should().NotThrowAsync();
            (await read.OeProjectDeliveries.SingleAsync(d => d.Id == heldId)).Status.Should().Be(ProjectDeliveryStatus.Cancelled);
            (await read.OeProjectDeliveries.CountAsync(d => d.Status == ProjectDeliveryStatus.Scheduled)).Should().Be(1);
        }
        else
        {
            await act.Should().ThrowAsync<HttpRequestException>();
            (await read.OeProjectDeliveries.SingleAsync()).Status.Should().Be(ProjectDeliveryStatus.HandedOff);
        }
    }

    [Fact]
    public async Task A_held_deployment_whose_pipeline_now_targets_another_environment_is_not_moved()
    {
        var (seed, heldId) = await HandedOffAsync();
        await using (var ctx = _db.NewContext())
        {
            var sandbox = new OeProjectEnvironment
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = seed.ProjectId, Name = "Sandbox", Type = "Sandbox", FetchedAt = DateTime.UtcNow,
            };
            ctx.OeProjectEnvironments.Add(sandbox);
            await ctx.SaveChangesAsync();
            await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ProjectEnvironmentId, sandbox.Id));
        }

        (await NewService(_db.NewContext()).GetRescheduleOptionsAsync(heldId)).Should().BeNull();
        (await NewService(_db.NewContext()).WhyNotReschedulableAsync(heldId)).Should().Contain("no longer deploys to Production");
        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);
        await act.Should().ThrowAsync<PlanValidationException>();
        _apps.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_held_deployment_cannot_be_moved_to_the_update_it_already_waits_for()
    {
        var (_, heldId) = await HandedOffAsync();

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.NextMinorUpdate);

        await act.Should().ThrowAsync<PlanValidationException>();
        _apps.Removed.Should().BeEmpty();
    }

    /// <summary>
    /// The pipeline page and the deployment pipelines list offer Reschedule on a handed-off
    /// run only while Business Central still holds it, by the same rules the dialog applies,
    /// so a run that has installed never offers a Reschedule that is then refused.
    /// </summary>
    [Fact]
    public async Task The_lists_offer_Reschedule_on_a_held_deployment_only_until_it_installs()
    {
        var (seed, heldId) = await HandedOffAsync();
        (await HistoryRowAsync(seed, heldId)).StillHeld.Should().BeTrue();
        (await LastDeliveryAsync(seed)).StillHeld.Should().BeTrue();

        await using (var ctx = _db.NewContext())
        {
            var result = await ctx.OeProjectDeliveryResults.SingleAsync(r => r.ProjectDeliveryId == heldId);
            ctx.OeEnvironmentApps.Add(new OeEnvironmentApp
            {
                OrganizationId = TestDb.DefaultOrgId, EnvironmentId = seed.EnvironmentId, AppId = Guid.Parse(result.AppId!),
                Name = "CRONUS Core", Publisher = "CRONUS A/S", Version = result.AppVersion, FetchedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        (await HistoryRowAsync(seed, heldId)).StillHeld.Should().BeFalse("the environment shows that version installed");
        (await LastDeliveryAsync(seed)).StillHeld.Should().BeFalse();
    }

    private async Task<DeliveryHistoryRow> HistoryRowAsync(Seed seed, int deliveryId)
    {
        await using var ctx = _db.NewContext();
        return (await NewService(ctx).ListDeliveryHistoryAsync(seed.ReleasePipelineId)).Single(r => r.Id == deliveryId);
    }

    private async Task<ReleasePipelineLastDelivery> LastDeliveryAsync(Seed seed)
    {
        await using var ctx = _db.NewContext();
        var rows = await new ReleasePipelineService(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
            _db.NewToolEnablement(ctx), NullLogger<ReleasePipelineService>.Instance).ListReleasePipelineOverviewAsync();
        return rows.Single(r => r.Id == seed.ReleasePipelineId).LastDelivery!;
    }

    [Fact]
    public async Task A_held_deployment_the_environment_has_installed_is_no_longer_offered_or_moved()
    {
        var (seed, heldId) = await HandedOffAsync();
        await using (var ctx = _db.NewContext())
        {
            var result = await ctx.OeProjectDeliveryResults.SingleAsync(r => r.ProjectDeliveryId == heldId);
            ctx.OeEnvironmentApps.Add(new OeEnvironmentApp
            {
                OrganizationId = TestDb.DefaultOrgId, EnvironmentId = seed.EnvironmentId, AppId = Guid.Parse(result.AppId!),
                Name = "CRONUS Core", Publisher = "CRONUS A/S", Version = result.AppVersion, FetchedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        (await NewService(_db.NewContext()).GetRescheduleOptionsAsync(heldId)).Should().BeNull();
        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(heldId, RescheduleTiming.Now);
        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Delivery"].Should().Contain("isn't holding");
        _apps.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_held_deployment_replaced_by_a_later_run_is_no_longer_offered()
    {
        var (seed, heldId) = await HandedOffAsync();
        await using (var ctx = _db.NewContext())
        {
            var laterId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
            await using var run = _db.NewContext();
            await NewService(run).RunDeliveryAsync(laterId);
        }

        (await NewService(_db.NewContext()).GetRescheduleOptionsAsync(heldId)).Should().BeNull();
    }

    [Fact]
    public async Task ListWaitingDeploymentsAsync_lists_bookings_and_the_deployment_business_central_holds()
    {
        var (seed, heldId) = await HandedOffAsync();
        int laterId;
        await using (var ctx = _db.NewContext())
        {
            laterId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddDays(1));
        }

        var waiting = await NewService(_db.NewContext()).ListWaitingDeploymentsAsync(seed.ProjectId, seed.EnvironmentId);

        waiting.Select(w => (w.DeliveryId, w.HeldByBusinessCentral)).Should().Equal((laterId, false), (heldId, true));
        (await NewService(_db.NewContext()).ListWaitingDeploymentsAsync(seed.ProjectId, seed.EnvironmentId + 1000))
            .Should().BeEmpty("another environment's list holds none of them");
        await using var read = _db.NewContext();
        var result = await read.OeProjectDeliveryResults.SingleAsync(r => r.ProjectDeliveryId == heldId);
        waiting[1].AppId.Should().Be(Guid.Parse(result.AppId!));
        waiting[1].AppVersion.Should().Be(result.AppVersion);
    }

    // ── Deferred installs: Business Central takes over ─────────────────────────

    [Fact]
    public async Task RunDeliveryAsync_hands_a_deferred_install_to_bc_instead_of_waiting_for_it()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        // The app is already there, so BC accepts a deferred schedule for it.
        _apps.Installed.Add(InstalledApp("CRONUS Core"));

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries
            .Include(d => d.Results)
            .SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.HandedOff);
        ProjectDeliveryStatus.IsTerminal(delivery.Status).Should().BeTrue(
            "nothing further happens on our side once BC has scheduled it");
        delivery.FinishedAt.Should().NotBeNull();
        delivery.FailureMessage.Should().BeNull();
        var result = delivery.Results.Single();
        result.Status.Should().Be(ProjectDeliveryResultStatus.Scheduled);
        result.OperationId.Should().NotBeNull("cancelling it in BC later needs the operation");
        _apps.UploadedOrder.Should().Equal("CRONUS Core");
        _apps.LastSchedule.Should().Be(BcDeploymentSchedule.NextMinorUpdate);
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_refuses_several_apps_on_a_deferred_schedule()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" },
            deploymentSchedule: BcDeploymentSchedule.NextMajorUpdate);

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        var error = (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["DeploymentSchedule"];
        error.Should().Contain("order",
            "BC picks the install order inside its own window, so our dependency order stops meaning anything");
        _apps.UploadedOrder.Should().BeEmpty();
    }

    [Fact]
    public async Task RunDeliveryAsync_refuses_a_deferred_first_install_of_an_app_bc_has_never_seen()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        // Nothing installed: this is the app's first visit to the environment.

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Contain("choose to install it right away");
        delivery.FailureMessage.Should().Contain("CRONUS Core").And.Contain("isn't installed");
        _apps.UploadedOrder.Should().BeEmpty("the rule is checked before anything is uploaded");
    }

    // ── Legacy values from the retired upload API ─────────────────────────────

    [Fact]
    public async Task ReleaseBuildNowAsync_refuses_a_pipeline_still_holding_the_old_version_wording()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: "Current Version");

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("DeploymentSchedule");
        _apps.UploadedOrder.Should().BeEmpty("the data migration is required, not optional");
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_refuses_a_pipeline_still_holding_the_spaced_force_sync()
    {
        await using var ctx = _db.NewContext();
        // The App Management API spells it "ForceSync"; the old one had a space.
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, schemaSyncMode: "Force Sync");

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("SchemaSyncMode");
        _apps.UploadedOrder.Should().BeEmpty();
    }

    // ── What actually goes over the wire ──────────────────────────────────────

    [Fact]
    public async Task RunDeliveryAsync_uploads_with_dependency_resolution_on_and_no_language()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await ctx.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.ApplicationFamily, "BusinessCentral"));

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        _apps.LastInstallDependencies.Should().BeTrue(
            "the API defaults it to false, and BC can resolve dependencies it can already see");
        _apps.LastLanguageId.Should().BeEmpty(
            "we have no language concept, and guessing one would set the install locale wrong");
        _apps.LastFamily.Should().Be("BusinessCentral", "the family is whatever the API called it");
        _apps.LastSyncMode.Should().Be(BcSyncMode.Add);
    }

    [Fact]
    public async Task RunDeliveryAsync_records_the_failure_codes_rather_than_the_localized_message()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        _apps.StatusByApp["CRONUS Core"] = "failed";

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries
            .Include(d => d.Results)
            .SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        // The codes are the part that means the same thing in every tenant's language.
        delivery.Results.Single().Message.Should()
            .Contain("ExtensionChangeFailed").And.Contain("TenantSyncFailure");
    }

    [Fact]
    public async Task RunDeliveryAsync_stores_one_line_on_the_delivery_and_the_detail_on_the_app()
    {
        // The shape a real failed install produced (#930): the wrapper, then JSON whose
        // message is in the environment's language, quotes escaped.
        const string danish = "Udvidelsen \"CRONUS Core\" kunne ikke installeres, fordi feltet 12 \"Zone Priority\" er fjernet.";
        const string raw = "A request to the Data Plane Admin Service failed. Http status code: BadRequest Error: "
            + "{ \"code\": \"ExtensionChangeFailed\", \"message\": \"Udvidelsen \\\"CRONUS Core\\\" kunne ikke installeres, fordi feltet 12 \\\"Zone Priority\\\" er fjernet.\" }";
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        _apps.StatusByApp["CRONUS Core"] = "failed";
        _apps.FailedErrorMessage = raw;

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        var app = delivery.Results.Single();

        delivery.FailureMessage.Should().Be($"Business Central refused a schema change while installing CRONUS Core {app.AppVersion}.",
            "the delivery carries one line; the detail is the app's");
        app.Message.Should().Be(
            "Business Central refused a schema change (a renamed or removed table or field). "
            + "Deploy again with Force sync to push it through, or keep the old names. "
            + "Error code: ExtensionChangeFailed. Business Central's message: " + danish);
        app.Message.Should().NotContain("Data Plane Admin Service").And.NotContain("{");
        // The log keeps the response whole, for support and for the page to read back.
        delivery.DiagnosticsLog.Should().Contain(
            $"FAILED CRONUS Core {app.AppVersion}: Business Central reported the install as failed (ExtensionChangeFailed). {raw}");
    }

    [Fact]
    public async Task ScheduleDeliveryAsync_can_install_several_apps_right_away_on_a_deferred_pipeline()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" },
            deploymentSchedule: BcDeploymentSchedule.NextMajorUpdate);

        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow,
            installRightAway: true);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.DeploymentSchedule.Should().Be(BcDeploymentSchedule.Immediate);
        delivery.ScheduledByDeliveryWindow.Should().BeFalse();
        (await read.OeReleasePipelines.SingleAsync(r => r.Id == seed.ReleasePipelineId))
            .DeploymentSchedule.Should().Be(BcDeploymentSchedule.NextMajorUpdate, "the choice is for this deployment only");
    }

    [Fact]
    public async Task RunDeliveryAsync_installs_a_first_app_chosen_to_install_right_away_on_a_deferred_pipeline()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        // Nothing installed: a deferred schedule would be refused for this app.

        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow,
            installRightAway: true);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId))
            .Status.Should().NotBe(ProjectDeliveryStatus.Failed);
        _apps.UploadedOrder.Should().Equal("CRONUS Core");
        _apps.LastSchedule.Should().Be(BcDeploymentSchedule.Immediate);
    }

    // ── Deferred pre-checks: the app id, and a version already waiting (#936, #937) ──

    [Fact]
    public async Task RunDeliveryAsync_deferred_check_finds_a_renamed_app_by_its_id()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        var appId = Guid.NewGuid();
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AppId, appId.ToString()));
        // Installed under the name it had before a rename: the same app.
        _apps.Installed.Add(InstalledApp("CRONUS Core (old name)") with { AppId = appId });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId))
            .Status.Should().Be(ProjectDeliveryStatus.HandedOff);
        _apps.UploadedOrder.Should().Equal("CRONUS Core");
    }

    [Fact]
    public async Task RunDeliveryAsync_deferred_check_does_not_take_another_app_with_the_same_name_for_this_one()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AppId, Guid.NewGuid().ToString()));
        // Another publisher's app that happens to share the name.
        _apps.Installed.Add(InstalledApp("CRONUS Core"));
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Contain("isn't installed");
        _apps.UploadedOrder.Should().BeEmpty();
    }

    [Fact]
    public async Task RunDeliveryAsync_deferred_check_falls_back_to_the_name_when_the_artifact_has_no_id()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        // The seeded artifact carries no app id, as one written before #922 doesn't.
        _apps.Installed.Add(InstalledApp("cronus core"));
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId))
            .Status.Should().Be(ProjectDeliveryStatus.HandedOff);
    }

    [Fact]
    public async Task RunDeliveryAsync_refuses_a_version_already_waiting_for_the_same_schedule_and_skips_the_rest()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales", "CRONUS Reports" });
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var artifacts = await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId).OrderBy(a => a.Id).ToListAsync();
        for (var i = 0; i < artifacts.Count; i++)
        {
            artifacts[i].AppId = ids[i].ToString();
            _apps.Installed.Add(InstalledApp(artifacts[i].AppName) with { AppId = ids[i] });
        }
        await ctx.SaveChangesAsync();
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        // A several-app delivery on a deferred schedule can't be created any more, but one
        // from before that rule can still run.
        await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeploymentSchedule, BcDeploymentSchedule.NextMinorUpdate));
        // Sales 1.0.1.0 was released for the next minor update once already.
        _apps.Scheduled.Add(ScheduledOperation(ids[1], "CRONUS Sales", "1.0.1.0", BcDeploymentSchedule.NextMinorUpdate));

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        const string sentence = "CRONUS Sales 1.0.1.0 is already waiting for the next minor update on Production; cancel it there first.";
        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Be(sentence);
        delivery.DiagnosticsLog.Should().Contain(sentence);
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results[0].Status.Should().Be(ProjectDeliveryResultStatus.Scheduled);
        results[1].Status.Should().Be(ProjectDeliveryResultStatus.Failed);
        results[1].Message.Should().Be(sentence);
        results[2].Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
        _apps.UploadedOrder.Should().Equal(new[] { "CRONUS Core" }, "the refused version never reaches Business Central");
    }

    // ── Older than what is installed ──────────────────────────────────────────

    [Fact]
    public async Task ReleaseBuildNowAsync_refuses_a_build_older_than_the_environment_has()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var appId = Guid.NewGuid();
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AppId, appId.ToString()));
        // The environment's app list as last read: Core is already at a newer version.
        ctx.OeEnvironmentApps.Add(new OeEnvironmentApp
        {
            OrganizationId = TestDb.DefaultOrgId, EnvironmentId = seed.EnvironmentId, AppId = appId,
            Name = "CRONUS Core", Publisher = "CRONUS A/S", Version = "1.0.10.0", FetchedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Build"].Should()
            .StartWith($"CRONUS Core 1.0.0.0 in build #{seed.BuildId} is older than 1.0.10.0, which is already installed in Production.");
    }

    [Fact]
    public async Task ReleaseBuildNowAsync_compares_versions_by_number_not_as_text()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var appId = Guid.NewGuid();
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.AppId, appId.ToString())
                .SetProperty(a => a.AppVersion, "1.0.10.0"));
        // "1.0.9.0" sorts after "1.0.10.0" as text, but it is the older version.
        ctx.OeEnvironmentApps.Add(new OeEnvironmentApp
        {
            OrganizationId = TestDb.DefaultOrgId, EnvironmentId = seed.EnvironmentId, AppId = appId,
            Name = "CRONUS Core", Publisher = "CRONUS A/S", Version = "1.0.9.0", FetchedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        deliveryId.Should().BePositive();
    }

    [Fact]
    public async Task RunDeliveryAsync_refuses_an_app_older_than_the_live_environment_has_and_skips_the_rest()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        var salesId = Guid.NewGuid();
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId && a.AppName == "CRONUS Sales")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AppId, salesId.ToString()));
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        // Installed since the deployment was made: Business Central would refuse Sales 1.0.1.0.
        // It is the second app, so a check made app by app would already have sent Core.
        _apps.Installed.Add(InstalledApp("CRONUS Sales") with { AppId = salesId, Version = "1.0.5.0" });

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().StartWith("CRONUS Sales 1.0.1.0 is older than 1.0.5.0, which is already installed in Production.");
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results[0].Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
        results[1].Status.Should().Be(ProjectDeliveryResultStatus.Failed);
        _apps.UploadedOrder.Should().BeEmpty("nothing is sent once any app would be refused");
    }

    // ── Shared extensions installed ahead of the build's apps (#1871) ──────────

    /// <summary>
    /// Seeds a shared extension solution with one built app, and records that the seeded
    /// customer build compiled against it.
    /// </summary>
    private static async Task<Guid> SeedSharedDependencyAsync(AppDbContext ctx, Seed seed, string version = "2.0.0.0")
    {
        var now = DateTime.UtcNow;
        var shared = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS Shared " + Guid.NewGuid().ToString("N"),
            Kind = ProjectKind.SharedExtension, CreatedAt = now, UpdatedAt = now,
        };
        ctx.OeProjects.Add(shared);
        await ctx.SaveChangesAsync();
        var sharedPipeline = await SeedPipelineAsync(ctx, shared.Id);
        var sharedBuild = await SeedBuildAsync(ctx, shared.Id, sharedPipeline, ProjectBuildStatus.Ready, new[] { "CRONUS Profiles" });
        var appId = Guid.NewGuid();
        var artifact = await ctx.OeProjectBuildArtifacts.SingleAsync(a => a.ProjectBuildId == sharedBuild);
        artifact.AppId = appId.ToString();
        artifact.AppVersion = version;
        ctx.OeProjectBuildDependencies.Add(new OeProjectBuildDependency
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = seed.BuildId,
            AppId = appId.ToString(), AppName = "CRONUS Profiles", AppVersion = version,
            SourceArtifactId = artifact.Id, SourceProjectId = shared.Id, SourceBuildId = sharedBuild, CreatedAt = now,
        });
        await ctx.SaveChangesAsync();
        return appId;
    }

    [Fact]
    public async Task A_shared_extension_the_environment_lacks_is_installed_first()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        await SeedSharedDependencyAsync(ctx, seed);

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results.Select(r => r.AppName).Should().Equal("CRONUS Profiles", "CRONUS Sales");
        results[0].IsSharedExtension.Should().BeTrue();
        results[0].SharedArtifactId.Should().NotBeNull();
        results[1].IsSharedExtension.Should().BeFalse();
        _apps.UploadedOrder.Should().Equal("CRONUS Profiles", "CRONUS Sales");
    }

    [Fact]
    public async Task A_shared_extension_already_installed_at_that_version_or_newer_is_left_out()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        var appId = await SeedSharedDependencyAsync(ctx, seed, "2.0.0.0");
        ctx.OeEnvironmentApps.Add(new OeEnvironmentApp
        {
            OrganizationId = TestDb.DefaultOrgId, EnvironmentId = seed.EnvironmentId, AppId = appId,
            Name = "CRONUS Profiles", Publisher = "CRONUS A/S", Version = "2.1.0.0", FetchedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var read = _db.NewContext();
        var results = await read.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == deliveryId).ToListAsync();
        results.Select(r => r.AppName).Should().Equal("CRONUS Sales");
    }

    [Fact]
    public async Task A_pipeline_with_the_setting_off_leaves_shared_extensions_alone()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        await SeedSharedDependencyAsync(ctx, seed);
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.InstallSharedExtensions, false));

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var read = _db.NewContext();
        var results = await read.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == deliveryId).ToListAsync();
        results.Select(r => r.AppName).Should().Equal("CRONUS Sales");
    }

    [Fact]
    public async Task A_shared_extension_cannot_be_installed_under_a_deferred_install_timing()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" }, deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        await SeedSharedDependencyAsync(ctx, seed);

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values.Single()
            .Should().Contain("CRONUS Profiles");
    }

    [Fact]
    public async Task A_deployment_that_installs_a_shared_extension_first_cannot_be_moved_to_a_later_update()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        await MirrorInstalledAsync(ctx, seed, "CRONUS Sales");
        await SeedSharedDependencyAsync(ctx, seed);
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(4));

        var act = () => NewService(_db.NewContext()).RescheduleDeliveryAsync(deliveryId, RescheduleTiming.NextMinorUpdate);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Timing"].Should().Contain("CRONUS Profiles");
    }

    [Fact]
    public async Task Approving_a_proposal_adds_a_shared_extension_the_environment_lost_since_it_was_prepared()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        var appId = await SeedSharedDependencyAsync(ctx, seed);
        ctx.OeEnvironmentApps.Add(new OeEnvironmentApp
        {
            OrganizationId = TestDb.DefaultOrgId, EnvironmentId = seed.EnvironmentId, AppId = appId,
            Name = "CRONUS Profiles", Publisher = "CRONUS A/S", Version = "2.0.0.0", FetchedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        var proposedId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
        (await ctx.OeProjectDeliveryResults.CountAsync(r => r.ProjectDeliveryId == proposedId)).Should().Be(1);
        await ctx.OeEnvironmentApps.Where(a => a.EnvironmentId == seed.EnvironmentId).ExecuteDeleteAsync();

        await using (var approve = _db.NewContext()) await NewService(approve).ApproveProposalAsync(proposedId);

        await using var read = _db.NewContext();
        var rows = await read.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == proposedId).OrderBy(r => r.Ordering).ToListAsync();
        rows.Select(r => r.AppName).Should().Equal("CRONUS Profiles", "CRONUS Sales");
        rows[0].IsSharedExtension.Should().BeTrue();
    }

    [Fact]
    public async Task A_shared_extension_whose_build_was_removed_is_skipped_when_the_environment_already_has_it()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        var appId = await SeedSharedDependencyAsync(ctx, seed);
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        var sharedArtifactId = await ctx.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == deliveryId && r.IsSharedExtension)
            .Select(r => r.SharedArtifactId!.Value).SingleAsync();
        await ctx.OeProjectBuildArtifacts.Where(a => a.Id == sharedArtifactId).ExecuteDeleteAsync();
        // Installed some other way between queueing and running.
        _apps.Installed.Add(InstalledApp("CRONUS Profiles") with { AppId = appId, Version = "2.0.0.0" });

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        delivery.Results.OrderBy(r => r.Ordering).First().Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
        _apps.UploadedOrder.Should().Equal("CRONUS Sales");
    }

    [Fact]
    public async Task A_shared_extension_made_private_since_the_build_is_refused_when_the_environment_still_needs_it()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        await SeedSharedDependencyAsync(ctx, seed);
        await ctx.OeProjects.Where(p => p.Kind == ProjectKind.SharedExtension)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Visibility, ProjectVisibility.Private));

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Build"].Should().Contain("CRONUS Profiles");
    }

    [Fact]
    public async Task An_app_taken_from_another_customer_is_not_installed_with_this_one()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        await SeedSharedDependencyAsync(ctx, seed);
        await ctx.OeProjects.Where(p => p.Kind == ProjectKind.SharedExtension)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Kind, ProjectKind.Customer));

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        (await ctx.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == deliveryId).Select(r => r.AppName).ToListAsync())
            .Should().Equal("CRONUS Sales");
    }

    [Fact]
    public async Task A_shared_extension_whose_build_was_removed_fails_the_deployment_with_its_name()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Sales" });
        await SeedSharedDependencyAsync(ctx, seed);
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        // The shared solution's build is deleted between queueing and running.
        var sharedArtifactId = await ctx.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == deliveryId && r.IsSharedExtension)
            .Select(r => r.SharedArtifactId!.Value).SingleAsync();
        await ctx.OeProjectBuildArtifacts.Where(a => a.Id == sharedArtifactId).ExecuteDeleteAsync();

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Contain("CRONUS Profiles");
        _apps.UploadedOrder.Should().BeEmpty();
    }

    // ── Apps carried over unchanged from an earlier build (#1094) ──────────────

    [Fact]
    public async Task An_unchanged_app_with_a_newer_version_installed_is_skipped_rather_than_refused()
    {
        // Another pipeline of the solution put a newer Core into the environment. This
        // build did not change Core, so there is nothing to refuse: it is left alone.
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        var coreId = Guid.NewGuid();
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId && a.AppName == "CRONUS Core")
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.AppId, coreId.ToString())
                .SetProperty(a => a.CarriedFromBuildId, seed.BuildId - 1));
        ctx.OeEnvironmentApps.Add(new OeEnvironmentApp
        {
            OrganizationId = TestDb.DefaultOrgId, EnvironmentId = seed.EnvironmentId, AppId = coreId,
            Name = "CRONUS Core", Publisher = "CRONUS A/S", Version = "1.0.10.0", FetchedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        _apps.Installed.Add(InstalledApp("CRONUS Core") with { AppId = coreId, Version = "1.0.10.0" });

        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results[0].Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
        results[0].Message.Should().Be("Unchanged; Production already has the newer 1.0.10.0.");
        _apps.UploadedOrder.Should().Equal(new[] { "CRONUS Sales" });
    }

    [Fact]
    public async Task An_unchanged_app_already_waiting_for_the_update_is_skipped_and_the_rest_go_ahead()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var artifacts = await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId).OrderBy(a => a.Id).ToListAsync();
        for (var i = 0; i < artifacts.Count; i++)
        {
            artifacts[i].AppId = ids[i].ToString();
            _apps.Installed.Add(InstalledApp(artifacts[i].AppName) with { AppId = ids[i], Version = "0.9.0.0" });
        }
        artifacts[0].CarriedFromBuildId = seed.BuildId - 1;
        await ctx.SaveChangesAsync();
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await ctx.OeProjectDeliveries.Where(d => d.Id == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeploymentSchedule, BcDeploymentSchedule.NextMinorUpdate));
        // The earlier build's deployment already queued Core at this version.
        _apps.Scheduled.Add(ScheduledOperation(ids[0], "CRONUS Core", artifacts[0].AppVersion, BcDeploymentSchedule.NextMinorUpdate));

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.HandedOff);
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results[0].Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
        results[0].Message.Should().Be("Unchanged; this version is already waiting for the update.");
        _apps.UploadedOrder.Should().Equal(new[] { "CRONUS Sales" });
    }

    [Fact]
    public async Task RunDeliveryAsync_does_not_take_another_publishers_newer_app_with_the_same_name_as_this_one()
    {
        // An artifact retained before app ids were stamped can only be matched by name,
        // and a name can belong to another publisher's app: that is no reason to refuse.
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        _apps.Installed.Add(InstalledApp("CRONUS Core") with { Version = "9.0.0.0" });

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).Status.Should().Be(ProjectDeliveryStatus.Deployed);
        _apps.UploadedOrder.Should().Equal("CRONUS Core");
    }

    // ── The branch rule ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("main", "main", true)]
    [InlineData(null, null, true)]
    [InlineData("main", "test/new-posting", false)]
    [InlineData(null, "test/new-posting", false)]
    [InlineData("main", null, false)]
    public async Task A_pipeline_with_a_branch_rule_only_deploys_builds_from_that_branch(
        string? allowed, string? built, bool accepted)
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RestrictBranch, true).SetProperty(r => r.AllowedBranch, allowed));
        await ctx.OeProjectBuilds.Where(b => b.Id == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.Branch, built));

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        if (accepted)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Build"].Should()
                .Contain($"Build #{seed.BuildId} was built from").And.Contain("this deployment pipeline only deploys builds from");
        }
    }

    [Theory]
    // The deployment pipeline allows the default branch; the build pipeline names it.
    [InlineData(null, "main", null, false, true)]
    [InlineData(null, "develop", null, false, false)]
    // A second repository that never reported could have another default branch.
    [InlineData(null, "main", null, true, false)]
    // The other way round: the build recorded which branch "default" was.
    [InlineData("main", null, "main", false, true)]
    [InlineData("main", null, "master", false, false)]
    // A build that recorded nothing is not read as today's default.
    [InlineData("main", null, null, false, false)]
    public async Task The_branch_rule_reads_the_default_branch_as_the_branch_it_is(
        string? allowed, string? built, string? builtDefault, bool silentRepository, bool accepted)
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RestrictBranch, true).SetProperty(r => r.AllowedBranch, allowed));
        await ctx.OeProjectBuilds.Where(b => b.Id == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.Branch, built).SetProperty(b => b.DefaultBranch, builtDefault));
        // GitHub reported main as the repository's default branch (#1129).
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = seed.ProjectId,
            Provider = RepositoryProvider.GitHub, Url = "https://github.com/cronus-dk/cronus-customer.git",
            DisplayName = "cronus-customer",
        };
        ctx.OeProjectRepositories.Add(repository);
        await ctx.SaveChangesAsync();
        ctx.OeRepositoryBranchHeads.Add(new OeRepositoryBranchHead
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectRepositoryId = repository.Id,
            Branch = "main", HeadSha = new string('a', 40), PushedAt = DateTime.UtcNow,
            IsDefaultBranch = true, UpdatedAt = DateTime.UtcNow,
        });
        if (silentRepository)
        {
            ctx.OeProjectRepositories.Add(new OeProjectRepository
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = seed.ProjectId,
                Provider = RepositoryProvider.GitHub, Url = "https://github.com/cronus-dk/cronus-extras.git",
                DisplayName = "cronus-extras",
            });
        }
        await ctx.SaveChangesAsync();

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        if (accepted)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Build"].Should()
                .Contain($"Build #{seed.BuildId} was built from").And.Contain("this deployment pipeline only deploys builds from");
        }
    }

    [Fact]
    public async Task Without_the_branch_rule_a_build_from_any_branch_deploys()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await ctx.OeProjectBuilds.Where(b => b.Id == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.Branch, "test/new-posting"));

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task The_branch_rule_does_not_apply_to_a_pipeline_that_installs_github_releases()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RestrictBranch, true).SetProperty(r => r.AllowedBranch, "main"));
        var stagedId = await SeedStagedBuildAsync(ctx, seed.ProjectId, "v1.0.0.0", new[] { "CRONUS Core" });

        var act = () => NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, stagedId);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RunDeliveryAsync_does_not_refuse_a_version_waiting_for_a_different_schedule()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        var appId = Guid.NewGuid();
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AppId, appId.ToString()));
        _apps.Installed.Add(InstalledApp("CRONUS Core") with { AppId = appId });
        _apps.Scheduled.Add(ScheduledOperation(appId, "CRONUS Core", "1.0.0.0", BcDeploymentSchedule.NextMajorUpdate));
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId))
            .Status.Should().Be(ProjectDeliveryStatus.HandedOff);
        _apps.UploadedOrder.Should().Equal("CRONUS Core");
    }

    // ── Release again, and the apps already on the version (#931) ─────────────

    /// <summary>A release of <paramref name="appNames"/> that failed on <paramref name="failOn"/>.</summary>
    private async Task<(Seed Seed, int DeliveryId)> FailedReleaseAsync(string[] appNames, string failOn)
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames);
        _apps.StatusByApp[failOn] = "failed";
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);
        DrainQueue();
        _apps.StatusByApp.Remove(failOn);
        _apps.UploadedOrder.Clear();
        return (seed, deliveryId);
    }

    [Fact]
    public async Task ReleaseAgainAsync_with_force_sync_once_snapshots_it_on_the_new_delivery_only()
    {
        var (seed, failedId) = await FailedReleaseAsync(new[] { "CRONUS Core" }, failOn: "CRONUS Core");

        var againId = await NewService(_db.NewContext()).ReleaseAgainAsync(failedId, forceSyncOnce: true);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(againId);

        await using var read = _db.NewContext();
        var again = await read.OeProjectDeliveries.SingleAsync(d => d.Id == againId);
        again.Id.Should().NotBe(failedId);
        again.ProjectBuildId.Should().Be(seed.BuildId);
        again.ReleasePipelineId.Should().Be(seed.ReleasePipelineId);
        again.SchemaSyncMode.Should().Be(BcSyncMode.ForceSync);
        again.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        _apps.LastSyncMode.Should().Be(BcSyncMode.ForceSync, "the upload is sent with the one-time mode");
        again.DiagnosticsLog.Should().Contain("Schema sync: Force sync, this deployment only.");
        (await read.OeReleasePipelines.SingleAsync(r => r.Id == seed.ReleasePipelineId))
            .SchemaSyncMode.Should().Be(BcSyncMode.Add, "the pipeline's own setting is untouched");

        // And the release after it is back on the pipeline's mode.
        var nextId = await NewService(_db.NewContext()).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        (await read.OeProjectDeliveries.AsNoTracking().SingleAsync(d => d.Id == nextId))
            .SchemaSyncMode.Should().Be(BcSyncMode.Add);
    }

    [Fact]
    public async Task ReleaseAgainAsync_without_force_sync_keeps_the_pipelines_mode()
    {
        var (_, failedId) = await FailedReleaseAsync(new[] { "CRONUS Core" }, failOn: "CRONUS Core");

        var againId = await NewService(_db.NewContext()).ReleaseAgainAsync(failedId, forceSyncOnce: false);

        await using var read = _db.NewContext();
        var again = await read.OeProjectDeliveries.SingleAsync(d => d.Id == againId);
        again.SchemaSyncMode.Should().Be(BcSyncMode.Add);
        again.Status.Should().Be(ProjectDeliveryStatus.Scheduled, "it is queued to run now");
    }

    [Fact]
    public async Task ReleaseAgainAsync_refuses_a_release_that_did_not_fail()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var scheduledId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));

        var act = () => NewService(_db.NewContext()).ReleaseAgainAsync(scheduledId, forceSyncOnce: true);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Delivery"].Should().Contain("Only a failed deployment");
    }

    [Fact]
    public async Task RunDeliveryAsync_skips_an_app_already_on_the_version_and_installs_the_next()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Base", "CRONUS Core" });
        var baseId = Guid.NewGuid();
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId && a.AppName == "CRONUS Base")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AppId, baseId.ToString()));
        // Base went in on the release that failed on Core; Core is still on the old one.
        _apps.Installed.Add(InstalledApp("CRONUS Base") with { AppId = baseId, Version = "1.0.0.0" });
        _apps.Installed.Add(InstalledApp("CRONUS Core") with { Version = "0.9.0.0" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results[0].Status.Should().Be(ProjectDeliveryResultStatus.Skipped);
        results[0].Message.Should().Be("Already on 1.0.0.0.");
        results[1].Status.Should().Be(ProjectDeliveryResultStatus.Completed);
        _apps.UploadedOrder.Should().Equal(new[] { "CRONUS Core" }, "Business Central would refuse a version it already has");
    }

    [Fact]
    public async Task RunDeliveryAsync_with_every_app_already_on_the_version_uploads_nothing_and_is_deployed()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" },
            deploymentSchedule: BcDeploymentSchedule.NextMinorUpdate);
        _apps.Installed.Add(InstalledApp("CRONUS Core") with { Version = "1.0.0.0" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed, "nothing was handed to Business Central to install later");
        delivery.DiagnosticsLog.Should().Contain("nothing to install");
        _apps.UploadedOrder.Should().BeEmpty();
    }

    // ── What the run records for the release page (#929) ──────────────────────

    [Fact]
    public async Task RunDeliveryAsync_records_previous_versions_per_app_timings_and_when_installing_began()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        // The environment has an older Core already; Sales is new to it.
        _apps.Installed.Add(InstalledApp("CRONUS Core") with { Version = "0.9.0.0" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == deliveryId);
        var results = delivery.Results.OrderBy(r => r.Ordering).ToList();
        results[0].PreviousVersion.Should().Be("0.9.0.0", "the run read what was installed before its first upload");
        results[1].PreviousVersion.Should().BeNull("an app the environment never had has nothing to move from");
        foreach (var r in results)
        {
            r.StartedAt.Should().NotBeNull();
            r.FinishedAt.Should().NotBeNull();
            r.FinishedAt.Should().BeOnOrAfter(r.StartedAt!.Value);
        }
        delivery.InstallStartedAt.Should().NotBeNull("the first upload was accepted and installing began");
        delivery.InstallStartedAt.Should().BeOnOrAfter(delivery.StartedAt!.Value).And.BeOnOrBefore(delivery.FinishedAt!.Value);
    }

    [Fact]
    public async Task RunDeliveryAsync_matches_the_previous_version_on_the_app_id_before_the_name()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var appId = Guid.NewGuid();
        await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AppId, appId.ToString()));
        // The same app under the name it had before a rename, and an unrelated app that
        // happens to carry today's name: the id decides.
        _apps.Installed.Add(InstalledApp("CRONUS Core (old name)") with { AppId = appId, Version = "0.8.0.0" });
        _apps.Installed.Add(InstalledApp("CRONUS Core") with { Version = "0.1.0.0" });
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveryResults.SingleAsync(r => r.ProjectDeliveryId == deliveryId))
            .PreviousVersion.Should().Be("0.8.0.0");
    }

    [Fact]
    public async Task CancelDeliveryAsync_records_who_cancelled_and_the_history_names_them()
    {
        const int userId = 73_001;
        await using (var users = _db.NewContext())
        {
            users.Users.Add(new ALDevToolbox.Domain.Entities.User
            {
                Id = userId, OrganizationId = TestDb.DefaultOrgId, Email = "k.jensen@example.com",
                PasswordHash = "x", DisplayName = "K. Jensen",
                Role = ALDevToolbox.Domain.Entities.UserRole.Editor, Status = ALDevToolbox.Domain.Entities.UserStatus.Active,
            });
            await users.SaveChangesAsync();
        }
        _db.OrgContext.CurrentUserId = userId;
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));

        await NewService(_db.NewContext()).CancelDeliveryAsync(deliveryId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == deliveryId)).CancelledByUserId.Should().Be(userId);
        var row = (await NewService(_db.NewContext()).ListDeliveryHistoryAsync(seed.ReleasePipelineId)).Single();
        row.CancelledByName.Should().Be("K. Jensen");
    }

    [Fact]
    public async Task ListDeliveryHistoryAsync_numbers_releases_per_pipeline_and_takes_the_newest_first()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var ids = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(await NewService(_db.NewContext()).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1 + i)));
        }

        var newestTwo = await NewService(_db.NewContext()).ListDeliveryHistoryAsync(seed.ReleasePipelineId, 2);
        var all = await NewService(_db.NewContext()).ListDeliveryHistoryAsync(seed.ReleasePipelineId);

        newestTwo.Select(r => r.Id).Should().Equal(ids[2], ids[1]);
        newestTwo.Select(r => r.Number).Should().Equal(3, 2);
        all.Select(r => r.Number).Should().Equal(3, 2, 1);
        all.Should().OnlyContain(r => r.DeploymentSchedule == BcDeploymentSchedule.Immediate && r.SchemaSyncMode == BcSyncMode.Add);
    }

    [Fact]
    public async Task GetSkipReasonsAsync_names_the_skipped_apps_that_depend_on_the_failed_one()
    {
        await using var ctx = _db.NewContext();
        var names = new[] { "CRONUS Core", "CRONUS Sales", "CRONUS Reports", "CRONUS Tools", "CRONUS Extras" };
        var seed = await SeedAsync(ctx, appNames: names);
        var ids = names.Select(_ => Guid.NewGuid()).ToArray();
        // Reports needs Sales, Tools needs Reports (so Sales through it), Extras needs
        // only Core - it was skipped by the run's rule, not because it needed Sales.
        var deps = new (string Id, string Name, string Version)[][]
        {
            [],
            [(ids[0].ToString(), names[0], "1.0.0.0")],
            [(ids[1].ToString(), names[1], "1.0.1.0")],
            [(ids[2].ToString(), names[2], "1.0.2.0")],
            [(ids[0].ToString(), names[0], "1.0.0.0")],
        };
        var artifacts = await ctx.OeProjectBuildArtifacts.Where(a => a.ProjectBuildId == seed.BuildId).OrderBy(a => a.Id).ToListAsync();
        for (var i = 0; i < artifacts.Count; i++)
        {
            artifacts[i].AppId = ids[i].ToString();
            artifacts[i].Content = SyntheticApp.Build(ids[i].ToString(), names[i], "CRONUS", artifacts[i].AppVersion, deps[i]);
        }
        await ctx.SaveChangesAsync();
        _apps.StatusByApp["CRONUS Sales"] = "failed";
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        var reasons = await NewService(_db.NewContext()).GetSkipReasonsAsync(deliveryId);

        reasons.Should().NotBeNull();
        reasons!.FailedAppName.Should().Be("CRONUS Sales");
        reasons.FailedAppVersion.Should().Be("1.0.1.0");
        reasons.DependentOrderings.Should().BeEquivalentTo(new[] { 2, 3 });

        await using var read = _db.NewContext();
        var skipped = await read.OeProjectDeliveryResults
            .Where(r => r.ProjectDeliveryId == deliveryId && r.Status == ProjectDeliveryResultStatus.Skipped).ToListAsync();
        skipped.Should().HaveCount(3).And.OnlyContain(r => r.StartedAt == null && r.FinishedAt == null,
            "an app that was never attempted has no timings to show");
    }

    [Fact]
    public async Task GetSkipReasonsAsync_says_nothing_about_dependencies_when_the_manifests_cannot_be_read()
    {
        await using var ctx = _db.NewContext();
        // The seed's artifacts are three bytes each: no manifest to read.
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        _apps.StatusByApp["CRONUS Core"] = "failed";
        var deliveryId = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(deliveryId);

        var reasons = await NewService(_db.NewContext()).GetSkipReasonsAsync(deliveryId);

        reasons!.FailedAppName.Should().Be("CRONUS Core");
        reasons.DependentOrderings.Should().BeNull("the page then says only that the app was skipped after the failure");
    }

    // An older version than any seeded build carries: an app already on the build's
    // version is skipped by the run (#931), which the tests using this don't mean.
    private static BcInstalledApp InstalledApp(string name) => new(
        AppId: Guid.NewGuid(), Name: name, Publisher: "CRONUS A/S", Version: "0.9.0.0",
        State: "Installed", AppType: "tenant", CanBeUninstalled: true,
        LastOperationId: null, LastUpdateAttemptResult: string.Empty);

    private static BcScheduledPteOperation ScheduledOperation(Guid appId, string name, string version, string schedule) => new(
        Id: Guid.NewGuid(), AppId: appId, Type: "install", Status: BcAppOperationStatus.Scheduled, RawStatus: "scheduled",
        TargetAppVersion: version, ScheduleKind: schedule, Name: name, Publisher: "CRONUS A/S",
        SyncMode: BcSyncMode.Add, LanguageId: string.Empty, CreatedOn: DateTimeOffset.UtcNow);

    // ── Prepared releases (#934) ──────────────────────────────────────────────

    [Fact]
    public async Task ProposeReleasesForBuildAsync_prepares_a_proposed_release_that_sends_nothing()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core", "CRONUS Sales" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);

        var prepared = await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);

        prepared.Should().HaveCount(1);
        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Proposed);
        delivery.ProjectBuildId.Should().Be(seed.BuildId);
        delivery.TriggeredByUserId.Should().BeNull("nobody has approved it yet");
        delivery.Results.Select(r => r.AppName).Should().BeEquivalentTo("CRONUS Core", "CRONUS Sales");
        delivery.DiagnosticsLog.Should().Contain($"Prepared from build #{seed.BuildId}");
        _queue.Reader.TryRead(out _).Should().BeFalse("a prepared release is never queued");
        _apps.UploadedOrder.Should().BeEmpty();
    }

    [Fact]
    public async Task ApproveProposalAsync_takes_the_step_up_rule_deploying_takes()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        var proposedId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
        // The organisation asks for a recent second factor before deploying (#1127).
        await ctx.Organizations.Where(o => o.Id == TestDb.DefaultOrgId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.StepUpTools,
                ALDevToolbox.Domain.Tools.ToolCatalog.Format(new[] { ALDevToolbox.Domain.Tools.ToolKey.Releases })));
        var signedInLongAgo = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim(ALDevToolbox.Services.HttpOrganizationContext.UserIdClaim, "1"),
            new System.Security.Claims.Claim(ALDevToolbox.Services.HttpOrganizationContext.OrganizationIdClaim, TestDb.DefaultOrgId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            // A cookie session carries these; a token does not.
            new System.Security.Claims.Claim(ALDevToolbox.Endpoints.EndpointHelpers.DisabledToolsClaim, string.Empty),
            new System.Security.Claims.Claim(ALDevToolbox.Endpoints.EndpointHelpers.StepUpToolsClaim, string.Empty),
        }, "test"));
        var tools = new ALDevToolbox.Services.Tools.ToolEnablement(TestDb.EverythingEnabled(),
            new TestDb.FixedHttpContextAccessor(new Microsoft.AspNetCore.Http.DefaultHttpContext { User = signedInLongAgo }),
            ctx, _db.OrgContext, TimeProvider.System);

        var act = () => NewService(ctx, tools).ApproveProposalAsync(proposedId);

        await act.Should().ThrowAsync<ALDevToolbox.Services.Tools.StepUpRequiredException>();
        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == proposedId)).Status.Should().Be(ProjectDeliveryStatus.Proposed);
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task ProposeReleasesForBuildAsync_leaves_a_pipeline_that_did_not_ask_for_it()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });

        var prepared = await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);

        prepared.Should().BeEmpty();
        (await _db.NewContext().OeProjectDeliveries.AnyAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId)).Should().BeFalse();
    }

    [Fact]
    public async Task ProposeReleasesForBuildAsync_ignores_pull_request_builds()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await ctx.OeProjectBuilds.Where(b => b.Id == seed.BuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.Trigger, ProjectBuildTrigger.PullRequest));

        (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ProposeReleasesForBuildAsync_ignores_preview_builds()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await MakePreviewAsync(ctx, seed.BuildId, ProjectBuildTarget.NextMajor);

        (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Should().BeEmpty();
        (await _db.NewContext().OeProjectDeliveries.AnyAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId)).Should().BeFalse();
    }

    [Fact]
    public async Task ProposeReleasesForBuildAsync_schedules_by_the_delivery_window_rule()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        // A one-minute window an hour and a half from now: never open while the test runs.
        var start = TimeOnly.FromDateTime(DateTime.UtcNow.AddMinutes(90));
        await SetWindowAsync(ctx, seed.EnvironmentId, start, start.AddMinutes(1));

        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId);
        delivery.ScheduledFor.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(90), TimeSpan.FromMinutes(2));
        delivery.ScheduledByDeliveryWindow.Should().BeTrue();
        delivery.ScheduledOutsideWindow.Should().BeFalse();
    }

    [Fact]
    public async Task ProposeReleasesForBuildAsync_replaces_an_unapproved_proposal_from_an_older_build()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        var svc = NewService(ctx);
        await svc.ProposeReleasesForBuildAsync(seed.BuildId);
        var newer = await SeedBuildAsync(ctx, seed.ProjectId, seed.BuildPipelineId, ProjectBuildStatus.Ready, new[] { "CRONUS Core" });

        await NewService(_db.NewContext()).ProposeReleasesForBuildAsync(newer);

        await using var read = _db.NewContext();
        var rows = await read.OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).OrderBy(d => d.Id).ToListAsync();
        rows.Should().HaveCount(2, "a newer build replaces the proposal rather than stacking a queue");
        rows[0].Status.Should().Be(ProjectDeliveryStatus.Dismissed, "a replaced proposal is never a cancelled release");
        rows[0].ReplacedByProjectBuildId.Should().Be(newer);
        rows[0].DismissReason.Should().Be($"Replaced by build #{newer}");
        rows[0].CancelledByUserId.Should().BeNull("nobody replaced it; a newer build did");
        rows[0].FinishedAt.Should().NotBeNull();
        rows[0].DiagnosticsLog.Should().Contain($"Replaced by build #{newer} before anyone approved it.");
        rows[1].Status.Should().Be(ProjectDeliveryStatus.Proposed);
        rows[1].ProjectBuildId.Should().Be(newer);

        // Preparing the same build again changes nothing.
        (await NewService(_db.NewContext()).ProposeReleasesForBuildAsync(newer)).Should().BeEmpty();
        // And the history row says what became of the replaced one.
        var history = await NewService(_db.NewContext()).ListDeliveryHistoryAsync(seed.ReleasePipelineId);
        var replaced = history.Single(h => h.Id == rows[0].Id);
        replaced.IsDismissed.Should().BeTrue();
        replaced.ReplacedByBuildId.Should().Be(newer);
        history.Single(h => h.Id == rows[1].Id).IsProposed.Should().BeTrue();
    }

    [Fact]
    public async Task EnqueueDueDeliveriesAsync_never_enqueues_a_proposed_release()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);

        // Long after its time: still nothing, because nobody has approved it.
        var enqueued = await NewService(_db.NewContext()).EnqueueDueDeliveriesAsync(DateTime.UtcNow.AddDays(3));

        enqueued.Should().Be(0);
        _queue.Reader.TryRead(out _).Should().BeFalse();
        // And a worker handed its id anyway would not claim it.
        var id = await _db.NewContext().OeProjectDeliveries.Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).Select(d => d.Id).SingleAsync();
        await NewService(_db.NewContext()).RunDeliveryAsync(id);
        (await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == id)).Status.Should().Be(ProjectDeliveryStatus.Proposed);
        _apps.UploadedOrder.Should().BeEmpty();
    }

    [Fact]
    public async Task ApproveProposalAsync_rereads_a_Preparing_environment_and_approves_once_it_is_active()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        var proposedId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
        await ctx.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, "Preparing"));

        await using (var approve = _db.NewContext()) await NewService(approve).ApproveProposalAsync(proposedId);

        await using var read = _db.NewContext();
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == proposedId)).Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        (await read.OeProjectEnvironments.SingleAsync(e => e.Id == seed.EnvironmentId)).Status.Should().Be("Active");
        _admin.Requested.Should().Equal(["Production"]);
    }

    [Fact]
    public async Task ApproveProposalAsync_does_not_ask_Business_Central_about_a_proposal_that_is_no_longer_waiting()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        var proposedId = (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId)).Single();
        await ctx.OeProjectDeliveries.Where(d => d.Id == proposedId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, ProjectDeliveryStatus.Dismissed));
        await ctx.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, "Preparing"));

        await using var approve = _db.NewContext();
        var act = () => NewService(approve).ApproveProposalAsync(proposedId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Delivery");
        _admin.Requested.Should().BeEmpty("the customer's credential is not spent on a deployment nobody can approve");
        _tokens.Acquired.Should().Be(0);
    }

    [Fact]
    public async Task ApproveProposalAsync_schedules_it_as_an_ordinary_release_run_by_the_approver()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);
        var id = await ctx.OeProjectDeliveries.Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).Select(d => d.Id).SingleAsync();
        var approver = await SeedUserAsync("K. Jensen");
        _db.OrgContext.CurrentUserId = approver;
        _apps.StatusByApp["CRONUS Core"] = "succeeded";

        await NewService(_db.NewContext()).ApproveProposalAsync(id);

        await using (var read = _db.NewContext())
        {
            var delivery = await read.OeProjectDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
            delivery.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
            delivery.TriggeredByUserId.Should().Be(approver);
            delivery.ScheduledFor.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1), "an immediate pipeline installs right away once approved");
            delivery.DiagnosticsLog.Should().Contain("Approved by K. Jensen.");
        }
        _queue.Reader.TryRead(out var job).Should().BeTrue("a release due now is queued on approval, like a hand-made one");
        job!.DeliveryId.Should().Be(id);

        // ...and runs exactly like one, keeping its history above the run's own lines.
        await NewService(_db.NewContext()).RunDeliveryAsync(id);
        await using var after = _db.NewContext();
        var ran = await after.OeProjectDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
        ran.Status.Should().Be(ProjectDeliveryStatus.Deployed);
        ran.DiagnosticsLog.Should().Contain("Prepared from build #").And.Contain("Approved by K. Jensen.");
        var history = await NewService(after).ListDeliveryHistoryAsync(seed.ReleasePipelineId);
        history.Single().IsDismissed.Should().BeFalse("an approved release is a release");
        history.Single().DismissReason.Should().BeNull();
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("dismiss")]
    [InlineData("replace")]
    [InlineData("disable the pipeline")]
    public async Task Settling_a_prepared_deployment_marks_everyones_approval_request_read(string how)
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);
        var id = await ctx.OeProjectDeliveries.Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).Select(d => d.Id).SingleAsync();
        var owner = await SeedUserAsync("Owner");
        var creator = await SeedUserAsync("Creator");
        var mine = await AddNotificationAsync(owner, NotificationSubject.Delivery(id));
        var theirs = await AddNotificationAsync(creator, NotificationSubject.Delivery(id));
        var other = await AddNotificationAsync(owner, NotificationSubject.Delivery(id + 1000));
        var tellsOnly = await AddNotificationAsync(owner, subject: null);
        _db.OrgContext.CurrentUserId = owner;
        _apps.StatusByApp["CRONUS Core"] = "succeeded";

        switch (how)
        {
            case "approve":
                await NewService(_db.NewContext()).ApproveProposalAsync(id);
                break;
            case "dismiss":
                await NewService(_db.NewContext()).DismissProposalAsync(id, null);
                break;
            case "disable the pipeline":
                await using (var del = _db.NewContext())
                {
                    await new ReleasePipelineService(del, _db.OrgContext, new ProjectAccess(del, _db.OrgContext),
                        _db.NewToolEnablement(del), NullLogger<ReleasePipelineService>.Instance).SetReleasePipelineDisabledAsync(seed.ReleasePipelineId, true);
                }
                break;
            default:
                var newer = await SeedBuildAsync(ctx, seed.ProjectId, seed.BuildPipelineId, ProjectBuildStatus.Ready, new[] { "CRONUS Core" });
                await NewService(_db.NewContext()).ProposeReleasesForBuildAsync(newer);
                break;
        }

        await using var read = _db.NewContext();
        var readAt = await read.UserNotifications.AsNoTracking().ToDictionaryAsync(n => n.Id, n => n.ReadAt);
        readAt[mine].Should().NotBeNull();
        readAt[theirs].Should().NotBeNull("the other person asked to approve it has nothing left to do either");
        readAt[other].Should().BeNull("a different deployment is still waiting");
        readAt[tellsOnly].Should().BeNull();
    }

    [Fact]
    public async Task ApproveProposalAsync_refuses_one_that_was_replaced()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);
        var first = await ctx.OeProjectDeliveries.Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).Select(d => d.Id).SingleAsync();
        var newer = await SeedBuildAsync(ctx, seed.ProjectId, seed.BuildPipelineId, ProjectBuildStatus.Ready, new[] { "CRONUS Core" });
        await NewService(_db.NewContext()).ProposeReleasesForBuildAsync(newer);

        var act = () => NewService(_db.NewContext()).ApproveProposalAsync(first);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Delivery"].Should().Contain("no longer waiting for approval");
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    // ── Who is online before a deployment ───────────────────────────────────

    private static BcSession Session(int id, string user, string clientType = "WebClient") =>
        new(id, user, clientType, DateTimeOffset.UtcNow, "", "", "", "", "", null, "", null);

    [Fact]
    public async Task CheckOpenSessionsAsync_counts_end_users_and_delegated_users_in_the_target_environment()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        _admin.Sessions =
        [
            Session(1, "ola@cronus.com"),
            Session(2, "OLA@cronus.com", "WebServiceClient"),
            Session(3, "anna@cronus.com"),
            Session(4, "USER_E5EE0099AFAB445E8B604FE18E05FC1A"),
            Session(5, "ola@cronus.com", "Background"),
        ];

        var check = await NewService(ctx).CheckOpenSessionsAsync(seed.ReleasePipelineId);

        check.Should().Be(new OpenSessionsCheck("Production", EndUsers: 2, DelegatedUsers: 1));
        _admin.Requested.Should().Equal("Production");
    }

    [Fact]
    public async Task CheckOpenSessionsForDeliveryAsync_asks_the_environment_the_deployment_installs_to()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var deliveryId = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(1));
        // The pipeline is pointed at another environment after the deployment was made.
        var sandbox = new OeProjectEnvironment
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = seed.ProjectId, Name = "Sandbox", Type = "Sandbox",
            FetchedAt = DateTime.UtcNow,
        };
        ctx.OeProjectEnvironments.Add(sandbox);
        await ctx.SaveChangesAsync();
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.ProjectEnvironmentId, sandbox.Id));
        _admin.Sessions = [Session(1, "ola@cronus.com")];

        var check = await NewService(_db.NewContext()).CheckOpenSessionsForDeliveryAsync(deliveryId);

        check.Should().Be(new OpenSessionsCheck("Production", EndUsers: 1, DelegatedUsers: 0));
        _admin.Requested.Should().Equal("Production");
    }

    [Fact]
    public async Task CheckOpenSessionsAsync_reports_a_Business_Central_failure_instead_of_throwing()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        _admin.SessionsThrow = new BcApiException(null, "Couldn't reach the Business Central Admin Center API while reading who is signed in.");

        var check = await NewService(ctx).CheckOpenSessionsAsync(seed.ReleasePipelineId);

        check.Failure.Should().Be("Business Central didn't answer.", "the wire wording stays in the log");
        check.NeedsConfirmation.Should().BeTrue("we could not tell, so the person is asked");
    }

    [Fact]
    public async Task CheckOpenSessionsAsync_gives_up_on_a_slow_answer_and_says_so()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        _admin.SessionsDelay = TimeSpan.FromSeconds(30);
        var service = NewService(ctx);
        service.OpenSessionsTimeout = TimeSpan.FromMilliseconds(100);

        var check = await service.CheckOpenSessionsAsync(seed.ReleasePipelineId);

        check.Failure.Should().Be("Business Central took too long to answer.");
    }

    [Fact]
    public async Task CheckOpenSessionsAsync_reports_a_missing_connection_instead_of_throwing()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        _tokens.Throw = new BcApiException(null, "The Business Central client secret has expired.");

        var check = await NewService(ctx).CheckOpenSessionsAsync(seed.ReleasePipelineId);

        check.Failure.Should().Be("The Business Central client secret has expired.");
    }

    [Fact]
    public async Task CheckOpenSessionsAsync_is_refused_without_manage_rights()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Visibility, ProjectVisibility.ReadOnly));
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = await SeedUserAsync("Someone else");

        var act = () => NewService(_db.NewContext()).CheckOpenSessionsAsync(seed.ReleasePipelineId);

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
        _admin.Requested.Should().BeEmpty("nobody who may not deploy learns who is signed in");
    }

    [Fact]
    public async Task CheckOpenSessionsAsync_refuses_a_deleted_pipeline()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, DateTime.UtcNow));

        var act = () => NewService(ctx).CheckOpenSessionsAsync(seed.ReleasePipelineId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("ReleasePipeline");
    }

    [Fact]
    public async Task ApproveProposalAsync_is_refused_without_manage_rights()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);
        var id = await ctx.OeProjectDeliveries.Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).Select(d => d.Id).SingleAsync();
        await ctx.OeProjects.Where(p => p.Id == seed.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Visibility, ProjectVisibility.ReadOnly));
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = await SeedUserAsync("Someone else");

        var approve = () => NewService(_db.NewContext()).ApproveProposalAsync(id);
        var dismiss = () => NewService(_db.NewContext()).DismissProposalAsync(id, null);

        await approve.Should().ThrowAsync<ProjectAccessDeniedException>();
        await dismiss.Should().ThrowAsync<ProjectAccessDeniedException>();
        (await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == id)).Status.Should().Be(ProjectDeliveryStatus.Proposed);
    }

    [Fact]
    public async Task DismissProposalAsync_records_who_and_why()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);
        var id = await ctx.OeProjectDeliveries.Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).Select(d => d.Id).SingleAsync();
        var who = await SeedUserAsync("K. Jensen");
        _db.OrgContext.CurrentUserId = who;

        await NewService(_db.NewContext()).DismissProposalAsync(id, "  CRONUS asked us to wait\nuntil after month-end  ");

        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.AsNoTracking().Include(d => d.Results).SingleAsync(d => d.Id == id);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Dismissed);
        delivery.DismissReason.Should().Be("CRONUS asked us to wait until after month-end");
        delivery.ReplacedByProjectBuildId.Should().BeNull();
        ProjectDeliveryStatus.IsTerminal(delivery.Status).Should().BeTrue();
        delivery.Results.Should().OnlyContain(r => r.Status == ProjectDeliveryResultStatus.Skipped && r.Message == "Not sent: the deployment was dismissed.");
        delivery.CancelledByUserId.Should().Be(who);
        delivery.FinishedAt.Should().NotBeNull();
        delivery.DiagnosticsLog.Should().Contain("Dismissed by K. Jensen: CRONUS asked us to wait until after month-end");
        var history = await NewService(read).ListDeliveryHistoryAsync(seed.ReleasePipelineId);
        history.Single().IsDismissed.Should().BeTrue();
        history.Single().CancelledByName.Should().Be("K. Jensen");
        history.Single().DismissReason.Should().Be("CRONUS asked us to wait until after month-end");

        // Dismissed once is dismissed: a second go is refused rather than written twice.
        var again = () => NewService(_db.NewContext()).DismissProposalAsync(id, null);
        await again.Should().ThrowAsync<PlanValidationException>();
    }

    [Fact]
    public async Task DismissProposalAsync_refuses_an_overlong_reason()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);
        var id = await ctx.OeProjectDeliveries.Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).Select(d => d.Id).SingleAsync();

        var act = () => NewService(_db.NewContext()).DismissProposalAsync(id, new string('x', DeliveryService.DismissReasonMaxLength + 1));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Reason");
    }

    [Fact]
    public async Task A_scheduled_release_cannot_be_approved_or_dismissed()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var id = await NewService(ctx).ScheduleDeliveryAsync(seed.ReleasePipelineId, seed.BuildId, DateTime.UtcNow.AddHours(3));

        var approve = () => NewService(_db.NewContext()).ApproveProposalAsync(id);
        var dismiss = () => NewService(_db.NewContext()).DismissProposalAsync(id, null);

        await approve.Should().ThrowAsync<PlanValidationException>();
        await dismiss.Should().ThrowAsync<PlanValidationException>();
    }

    // ── Deploying to a sandbox without approval (#1096) ──────────────────────────────

    /// <summary>Makes the seeded environment a sandbox and turns deploying without approval on, as a new current user.</summary>
    private async Task<int> DeployWithoutApprovalAsSandboxAsync(AppDbContext ctx, Seed seed, string environmentType = "Sandbox")
    {
        var userId = await SeedUserAsync("Mads Example");
        _db.OrgContext.CurrentUserId = userId;
        await ctx.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Type, environmentType));
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.PrepareReleaseOnNewBuild, true)
                .SetProperty(r => r.DeployWithoutApproval, true)
                .SetProperty(r => r.DeployWithoutApprovalByUserId, userId));
        _admin.OnGet = name => new BcEnvironment(name, "Sandbox") { Status = "Active" };
        return userId;
    }

    [Fact]
    public async Task ListDeploymentsWithoutApprovalAsync_lists_only_pipelines_that_ask_for_it()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        (await NewService(ctx).ListDeploymentsWithoutApprovalAsync(seed.BuildId)).Should().BeEmpty();

        var userId = await DeployWithoutApprovalAsSandboxAsync(ctx, seed);

        (await NewService(_db.NewContext()).ListDeploymentsWithoutApprovalAsync(seed.BuildId))
            .Should().Equal(new DeploymentWithoutApproval(seed.ReleasePipelineId, userId));
    }

    [Fact]
    public async Task A_disabled_pipeline_neither_deploys_without_approval_nor_is_listed_for_it()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
        await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.DisabledAt, DateTime.UtcNow));

        (await NewService(_db.NewContext()).ListDeploymentsWithoutApprovalAsync(seed.BuildId)).Should().BeEmpty();
        var act = () => NewService(_db.NewContext()).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId);
        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["ReleasePipeline"]
            .Should().Be(DeliveryService.DisabledRefusal);
    }

    /// <summary>
    /// Disabling the build pipeline while a build compiles stops that build deploying
    /// on its own: it is refused with a reason, which the worker writes on the
    /// deployment it prepares for approval instead (#1335).
    /// </summary>
    [Fact]
    public async Task A_build_whose_build_pipeline_was_disabled_is_not_deployed_without_approval()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
        await ctx.OePipelines.Where(p => p.Id == seed.BuildPipelineId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.DisabledAt, DateTime.UtcNow));

        var act = () => NewService(_db.NewContext()).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Build"]
            .Should().Be(DeliveryService.BuildPipelineStoppedRefusal);
        (await _db.NewContext().OeProjectDeliveries.AnyAsync(d => d.ProjectBuildId == seed.BuildId))
            .Should().BeFalse("nothing is deployed");
    }

    /// <summary>
    /// A disabled or deleted build pipeline means stop, so its build is not offered for
    /// approval either, though the same deployment pipeline would prepare it otherwise (#1335).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_build_whose_build_pipeline_was_stopped_is_not_prepared_for_approval(bool deleted)
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        if (deleted)
            await ctx.OePipelines.Where(p => p.Id == seed.BuildPipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.DeletedAt, DateTime.UtcNow));
        else
            await ctx.OePipelines.Where(p => p.Id == seed.BuildPipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.DisabledAt, DateTime.UtcNow));

        (await NewService(_db.NewContext()).ProposeReleasesForBuildAsync(seed.BuildId)).Should().BeEmpty();
        (await _db.NewContext().OeProjectDeliveries.AnyAsync(d => d.ProjectBuildId == seed.BuildId))
            .Should().BeFalse("nothing waits for approval");

        // The control: with the build pipeline on, the same build is prepared.
        await ctx.OePipelines.Where(p => p.Id == seed.BuildPipelineId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.DeletedAt, (DateTime?)null).SetProperty(p => p.DisabledAt, (DateTime?)null));
        (await NewService(_db.NewContext()).ProposeReleasesForBuildAsync(seed.BuildId)).Should().ContainSingle();
    }

    [Fact]
    public async Task ListDeploymentsWithoutApprovalAsync_ignores_preview_builds()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
        await MakePreviewAsync(ctx, seed.BuildId, ProjectBuildTarget.NextMajor);

        (await NewService(ctx).ListDeploymentsWithoutApprovalAsync(seed.BuildId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ListDeploymentsWithoutApprovalAsync_names_nobody_for_a_disabled_account()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var userId = await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
        await ctx.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, ALDevToolbox.Domain.Entities.UserStatus.Disabled));

        (await NewService(_db.NewContext()).ListDeploymentsWithoutApprovalAsync(seed.BuildId))
            .Should().Equal(new DeploymentWithoutApproval(seed.ReleasePipelineId, null));
    }

    [Fact]
    public async Task DeployWithoutApprovalAsync_replaces_an_older_build_still_waiting_for_its_window()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" }, deploymentSchedule: BcDeploymentSchedule.OurDeliveryWindow);
        await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
        // A one-minute window an hour and a half from now: never open while the test runs.
        var start = TimeOnly.FromDateTime(DateTime.UtcNow.AddMinutes(90));
        await SetWindowAsync(ctx, seed.EnvironmentId, start, start.AddMinutes(1));
        var first = await NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId);
        _queue.Reader.TryRead(out _).Should().BeFalse("it waits for the window");
        var newer = await SeedBuildAsync(ctx, seed.ProjectId, seed.BuildPipelineId, ProjectBuildStatus.Ready, new[] { "CRONUS Core" });

        var second = await NewService(_db.NewContext()).DeployWithoutApprovalAsync(seed.ReleasePipelineId, newer);

        await using var read = _db.NewContext();
        var old = await read.OeProjectDeliveries.Include(d => d.Results).SingleAsync(d => d.Id == first);
        old.Status.Should().Be(ProjectDeliveryStatus.Dismissed);
        old.ReplacedByProjectBuildId.Should().Be(newer);
        old.Results.Should().OnlyContain(r => r.Message!.Contains("replaced"));
        (await read.OeProjectDeliveries.SingleAsync(d => d.Id == second)).Status.Should().Be(ProjectDeliveryStatus.Scheduled);

        // An older build finishing after the newer one changes nothing.
        (await NewService(_db.NewContext()).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId)).Should().BeNull();
    }

    [Fact]
    public async Task DeployWithoutApprovalAsync_schedules_and_queues_it_as_the_person_who_turned_it_on()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        var userId = await DeployWithoutApprovalAsSandboxAsync(ctx, seed);

        var id = await NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId);

        id.Should().NotBeNull();
        await using var read = _db.NewContext();
        var delivery = await read.OeProjectDeliveries.SingleAsync(d => d.Id == id);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        delivery.DeployedWithoutApproval.Should().BeTrue();
        delivery.TriggeredByUserId.Should().Be(userId);
        delivery.DiagnosticsLog.Should().Contain($"Started by build #{seed.BuildId}").And.Contain("Runs as Mads Example");
        _queue.Reader.TryRead(out var job).Should().BeTrue("an immediate pipeline deploys right away");
        job!.DeliveryId.Should().Be(id!.Value);
        job.Identity.UserId.Should().Be(userId);

        // The same build again changes nothing.
        DrainQueue();
        (await NewService(_db.NewContext()).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId)).Should().BeNull();
        (await _db.NewContext().OeProjectDeliveries.CountAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId)).Should().Be(1);
    }

    [Fact]
    public async Task DeployWithoutApprovalAsync_leaves_a_build_already_deployed_alone_even_when_it_would_now_refuse()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
        (await NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId)).Should().NotBeNull();
        await using (var change = _db.NewContext())
        {
            var envId = await change.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId).Select(r => r.ProjectEnvironmentId).SingleAsync();
            await change.OeProjectEnvironments.Where(e => e.Id == envId).ExecuteUpdateAsync(u => u.SetProperty(e => e.Type, "Production"));
        }

        // Processing the build again (a resumed import) must not come back as a refusal,
        // which would leave a second deployment waiting for approval beside the first.
        (await NewService(_db.NewContext()).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId)).Should().BeNull();
    }

    [Fact]
    public async Task DeployWithoutApprovalAsync_refuses_an_environment_that_is_no_longer_a_sandbox()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await DeployWithoutApprovalAsSandboxAsync(ctx, seed, environmentType: "Production");

        var act = () => NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("DeployWithoutApproval");
        (await _db.NewContext().OeProjectDeliveries.AnyAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId)).Should().BeFalse();
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task DeployWithoutApprovalAsync_refuses_to_run_as_anyone_but_the_person_who_turned_it_on()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
        _db.OrgContext.CurrentUserId = await SeedUserAsync("Someone Else");

        var act = () => NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task DeployWithoutApprovalAsync_replaces_a_proposal_still_waiting_on_an_older_build()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);
        await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId);
        await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
        var newer = await SeedBuildAsync(ctx, seed.ProjectId, seed.BuildPipelineId, ProjectBuildStatus.Ready, new[] { "CRONUS Core" });

        await NewService(_db.NewContext()).DeployWithoutApprovalAsync(seed.ReleasePipelineId, newer);

        var rows = await _db.NewContext().OeProjectDeliveries.AsNoTracking()
            .Where(d => d.ReleasePipelineId == seed.ReleasePipelineId).OrderBy(d => d.Id).ToListAsync();
        rows.Should().HaveCount(2);
        rows[0].Status.Should().Be(ProjectDeliveryStatus.Dismissed);
        rows[0].ReplacedByProjectBuildId.Should().Be(newer);
        rows[1].Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        rows[1].DeployedWithoutApproval.Should().BeTrue();
    }

    [Fact]
    public async Task ProposeReleasesForBuildAsync_skips_a_pipeline_that_deployed_and_explains_one_that_could_not()
    {
        await using var ctx = _db.NewContext();
        var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
        await PrepareOnNewBuildAsync(ctx, seed.ReleasePipelineId);

        (await NewService(ctx).ProposeReleasesForBuildAsync(seed.BuildId, deployedWithoutApproval: new HashSet<int> { seed.ReleasePipelineId }))
            .Should().BeEmpty("it already deployed");

        var prepared = await NewService(_db.NewContext()).ProposeReleasesForBuildAsync(seed.BuildId,
            notDeployedReasons: new Dictionary<int, string> { [seed.ReleasePipelineId] = "Production is no longer a sandbox." });

        prepared.Should().HaveCount(1);
        var delivery = await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == prepared[0]);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Proposed);
        delivery.DeployedWithoutApproval.Should().BeFalse();
        delivery.DiagnosticsLog.Should().Contain("Not deployed automatically: Production is no longer a sandbox.");
    }

    [Fact]
    public async Task RunDeliveryAsync_deploys_an_unapproved_deployment_to_a_sandbox()
    {
        int id;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
            id = (await NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId))!.Value;
        }
        DrainQueue();

        await using (var run = _db.NewContext()) (await NewService(run).RunDeliveryAsync(id)).Should().BeTrue();

        _apps.UploadedOrder.Should().Equal(new[] { "CRONUS Core" });
        (await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == id)).Status.Should().Be(ProjectDeliveryStatus.Deployed);
    }

    [Fact]
    public async Task RunDeliveryAsync_refuses_an_unapproved_deployment_once_the_environment_is_production()
    {
        int id;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
            id = (await NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId))!.Value;
        }
        DrainQueue();
        // The environment was turned into a production one between scheduling and running.
        _admin.OnGet = name => new BcEnvironment(name, "Production") { Status = "Active" };

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(id);

        var delivery = await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == id);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
        delivery.FailureMessage.Should().Contain("no longer a sandbox");
        _apps.UploadedOrder.Should().BeEmpty("an unapproved deployment never reaches a production environment");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RunDeliveryAsync_refuses_an_agent_deployment_to_an_environment_that_became_production_unless_the_organisation_allows_it(
        bool allowed, bool refused)
    {
        int id;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
            id = (await NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId))!.Value;
            // Started by an AI assistant rather than by a new build: only the setting stands
            // between it and a production environment.
            await ctx.OeProjectDeliveries.Where(d => d.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(d => d.DeployedWithoutApproval, false)
                .SetProperty(d => d.StartedByAgent, true));
            var settings = await ctx.OrganizationSettings.FirstOrDefaultAsync(s => s.OrganizationId == TestDb.DefaultOrgId);
            if (settings is null)
            {
                settings = new ALDevToolbox.Domain.Entities.OrganizationSettings { OrganizationId = TestDb.DefaultOrgId };
                ctx.OrganizationSettings.Add(settings);
            }
            settings.AgentsMayDeployToProduction = allowed;
            await ctx.SaveChangesAsync();
        }
        DrainQueue();
        _admin.OnGet = name => new BcEnvironment(name, "Production") { Status = "Active" };

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(id);

        var delivery = await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == id);
        if (refused)
        {
            delivery.Status.Should().Be(ProjectDeliveryStatus.Failed);
            delivery.FailureMessage.Should().Contain("does not let AI assistants deploy to production");
            _apps.UploadedOrder.Should().BeEmpty();
        }
        else
        {
            delivery.Status.Should().Be(ProjectDeliveryStatus.Deployed);
            _apps.UploadedOrder.Should().Equal(new[] { "CRONUS Core" });
        }
    }

    [Fact]
    public async Task RunDeliveryAsync_falls_back_to_the_stored_type_when_the_environment_cannot_be_read()
    {
        int id;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            await DeployWithoutApprovalAsSandboxAsync(ctx, seed);
            id = (await NewService(ctx).DeployWithoutApprovalAsync(seed.ReleasePipelineId, seed.BuildId))!.Value;
            await ctx.OeProjectEnvironments.Where(e => e.Id == seed.EnvironmentId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Type, "Production"));
        }
        DrainQueue();
        _admin.OnGet = _ => throw new BcApiException(null, "Couldn't reach the Business Central Admin Center API.");

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(id);

        (await _db.NewContext().OeProjectDeliveries.SingleAsync(d => d.Id == id)).Status.Should().Be(ProjectDeliveryStatus.Failed);
        _apps.UploadedOrder.Should().BeEmpty();
    }

    [Fact]
    public async Task RunDeliveryAsync_leaves_an_approved_deployment_to_production_alone()
    {
        int id;
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, appNames: new[] { "CRONUS Core" });
            id = await NewService(ctx).ReleaseBuildNowAsync(seed.ReleasePipelineId, seed.BuildId);
        }
        DrainQueue();

        await using (var run = _db.NewContext()) await NewService(run).RunDeliveryAsync(id);

        _apps.UploadedOrder.Should().NotBeEmpty("the sandbox rule is only for deployments nobody approved");
    }

    private static async Task MakePreviewAsync(AppDbContext ctx, int buildId, string target) =>
        await ctx.OeProjectBuilds.Where(b => b.Id == buildId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.BcTarget, target));

    private static async Task PrepareOnNewBuildAsync(AppDbContext ctx, int releasePipelineId) =>
        await ctx.OeReleasePipelines.Where(r => r.Id == releasePipelineId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PrepareReleaseOnNewBuild, true));

    private async Task<int> SeedUserAsync(string displayName)
    {
        await using var ctx = _db.NewContext();
        var user = new ALDevToolbox.Domain.Entities.User
        {
            OrganizationId = TestDb.DefaultOrgId,
            Email = $"u{Guid.NewGuid():N}@example.com",
            PasswordHash = "x",
            DisplayName = displayName,
            Role = ALDevToolbox.Domain.Entities.UserRole.User,
            Status = ALDevToolbox.Domain.Entities.UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        return user.Id;
    }

    private async Task<int> AddNotificationAsync(int userId, string? subject)
    {
        await using var ctx = _db.NewContext();
        var row = new ALDevToolbox.Domain.Entities.UserNotification
        {
            UserId = userId, OrganizationId = TestDb.DefaultOrgId,
            Category = ALDevToolbox.Domain.Entities.NotificationCategory.Deployments,
            Title = "Waiting for approval", Path = "/pipelines/deployments/1", Subject = subject,
            CreatedAt = DateTime.UtcNow,
        };
        ctx.UserNotifications.Add(row);
        await ctx.SaveChangesAsync();
        return row.Id;
    }

    private void DrainQueue()
    {
        while (_queue.Reader.TryRead(out var job)) _queue.Complete(job.DeliveryId);
    }

    private static async Task SetWindowAsync(AppDbContext ctx, int environmentId, TimeOnly start, TimeOnly end,
        DeliveryDays days = DeliveryDays.Every)
    {
        await ctx.OeProjectEnvironments.Where(e => e.Id == environmentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.UpdateWindowStart, start)
                .SetProperty(e => e.UpdateWindowEnd, end)
                .SetProperty(e => e.UpdateWindowDays, days));
    }

    private ReleasePipelineService NewReleasePipelineService(AppDbContext ctx) =>
        new(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext), _db.NewToolEnablement(ctx), NullLogger<ReleasePipelineService>.Instance);

    private ALDevToolbox.Services.ObjectExplorer.Projects.ProjectService NewProjectService(AppDbContext ctx) =>
        _db.NewProjectService(ctx);

    private PipelineService NewPipelineService(AppDbContext ctx) =>
        new(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
            _db.NewOfflineGitHubAccessService(ctx),
            NullLogger<PipelineService>.Instance);

    private DeliveryService NewService(AppDbContext ctx, ALDevToolbox.Services.Tools.ToolEnablement? tools = null, TimeProvider? clock = null)
    {
        var svc = new DeliveryService(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
            new DeliveryTargetFactory(_tokens, _apps, _admin), _queue,
            new ALDevToolbox.Services.ObjectExplorer.Bc.BcPanelCache(TimeProvider.System),
            tools ?? _db.NewToolEnablement(ctx),
            clock ?? TimeProvider.System,
            NullLogger<DeliveryService>.Instance)
        {
            PollDelay = TimeSpan.Zero,
            PollTimeoutPerApp = TimeSpan.FromSeconds(5),
        };
        return svc;
    }

    // ── Seeding ───────────────────────────────────────────────────────────────

    private sealed record Seed(int ProjectId, int BuildPipelineId, int EnvironmentId, int ReleasePipelineId, int BuildId);

    private static async Task<Seed> SeedAsync(AppDbContext ctx, string[] appNames,
        string buildStatus = ProjectBuildStatus.Ready,
        string? deploymentSchedule = null,
        string? schemaSyncMode = null)
    {
        var now = DateTime.UtcNow;
        var project = new OeProject { OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS " + Guid.NewGuid().ToString("N"), CreatedAt = now, UpdatedAt = now };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();

        var pipelineId = await SeedPipelineAsync(ctx, project.Id);
        var env = new OeProjectEnvironment
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = "Production", Type = "Production",
            FetchedAt = now,
        };
        ctx.OeProjectEnvironments.Add(env);
        await ctx.SaveChangesAsync();

        var releasePipeline = new OeReleasePipeline
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = "CRONUS App → Production",
            BuildPipelineId = pipelineId, ProjectEnvironmentId = env.Id,
            DeploymentSchedule = deploymentSchedule ?? BcDeploymentSchedule.Immediate,
            SchemaSyncMode = schemaSyncMode ?? BcSyncMode.Add,
            CreatedAt = now, UpdatedAt = now,
        };
        ctx.OeReleasePipelines.Add(releasePipeline);
        await ctx.SaveChangesAsync();

        var buildId = await SeedBuildAsync(ctx, project.Id, pipelineId, buildStatus, appNames);
        return new Seed(project.Id, pipelineId, env.Id, releasePipeline.Id, buildId);
    }

    /// <summary>Points a seeded release pipeline at a repository's GitHub releases instead of a build pipeline.</summary>
    private static async Task MakeReleaseSourcedAsync(AppDbContext ctx, int releasePipelineId)
    {
        var rp = await ctx.OeReleasePipelines.SingleAsync(r => r.Id == releasePipelineId);
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = rp.ProjectId,
            Provider = RepositoryProvider.GitHub, Url = "https://github.com/cronus-dk/cronus-customer.git",
            DisplayName = "cronus-customer",
        };
        ctx.OeProjectRepositories.Add(repository);
        await ctx.SaveChangesAsync();

        rp.ArtifactSource = ReleaseArtifactSource.GithubRelease;
        rp.BuildPipelineId = null;
        rp.GithubReleaseRepositoryId = repository.Id;
        await ctx.SaveChangesAsync();
    }

    /// <summary>A build staged from a GitHub release: ready, no pipeline, the tag recorded.</summary>
    /// <remarks>Staged from the solution's cronus-customer repository unless <paramref name="repositoryId"/> names another.</remarks>
    private static async Task<int> SeedStagedBuildAsync(AppDbContext ctx, int projectId, string tag, string[] appNames, int? repositoryId = null)
    {
        var now = DateTime.UtcNow;
        repositoryId ??= await ctx.OeProjectRepositories
            .Where(r => r.ProjectId == projectId && r.DisplayName == "cronus-customer")
            .Select(r => (int?)r.Id)
            .FirstOrDefaultAsync();
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = null,
            Status = ProjectBuildStatus.Ready, GithubReleaseTag = tag,
            GithubReleaseUrl = $"https://github.com/cronus-dk/cronus-customer/releases/tag/{tag}",
            StagedFromRepositoryId = repositoryId,
            StartedAt = now, FinishedAt = now,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();

        foreach (var name in appNames)
        {
            ctx.OeProjectBuildArtifacts.Add(new OeProjectBuildArtifact
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = build.Id,
                FileName = $"{name}_1.0.0.0.app", AppName = name, AppVersion = "1.0.0.0",
                SizeBytes = 3, Content = new byte[] { 1, 2, 3 }, CreatedAt = now,
            });
        }
        await ctx.SaveChangesAsync();
        return build.Id;
    }

    private static async Task<int> SeedPipelineAsync(AppDbContext ctx, int projectId)
    {
        var p = new OePipeline { OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, Name = "Build " + Guid.NewGuid().ToString("N"), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        ctx.OePipelines.Add(p);
        await ctx.SaveChangesAsync();
        return p.Id;
    }

    private static async Task<int> SeedBuildAsync(AppDbContext ctx, int projectId, int pipelineId, string status, string[] appNames)
    {
        var now = DateTime.UtcNow;
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipelineId,
            Status = status, StartedAt = now,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();

        // Artifacts inserted in dependency order (the build's TopologicalOrder), preserved by id.
        for (var i = 0; i < appNames.Length; i++)
        {
            ctx.OeProjectBuildArtifacts.Add(new OeProjectBuildArtifact
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = build.Id,
                FileName = $"{appNames[i]}_1.0.{i}.0.app", AppName = appNames[i], AppVersion = $"1.0.{i}.0",
                SizeBytes = 10 + i, Content = new byte[] { 1, 2, 3, (byte)i }, CreatedAt = now,
            });
        }
        await ctx.SaveChangesAsync();
        return build.Id;
    }

    // ── Fakes ─────────────────────────────────────────────────────────────────

    private sealed class FakeTokenSource : IDeliveryTokenSource
    {
        public string Token = "fake-token";
        public Guid TenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public Exception? Throw;
        /// <summary>How many times a token was asked for.</summary>
        public int Acquired;
        public Task<BcDeliveryContext> AcquireDeliveryContextAsync(int projectId, CancellationToken ct = default)
        {
            Acquired++;
            return Throw is not null ? throw Throw : Task.FromResult(new BcDeliveryContext(Token, TenantId));
        }
        /// <summary>How many times a new token was demanded past the cache.</summary>
        public int Forced;
        public Task<BcDeliveryContext> AcquireDeliveryContextAsync(int projectId, bool forceRefresh, CancellationToken ct = default)
        {
            if (forceRefresh) Forced++;
            return AcquireDeliveryContextAsync(projectId, ct);
        }
    }

    /// <summary>
    /// The claim-time environment re-read. Defaults to an Active environment so the
    /// existing publish tests are unaffected; a test that cares sets <see cref="OnGet"/>.
    /// </summary>
    private sealed class FakeAdminClient : IBcAdminClient
    {
        public Func<string, BcEnvironment?> OnGet = name => new BcEnvironment(name, "Production") { Status = "Active" };
        public List<string> Requested { get; } = new();

        public Task<IReadOnlyList<BcEnvironment>> ListEnvironmentsAsync(string accessToken, CancellationToken ct = default)
            => Task.FromResult((IReadOnlyList<BcEnvironment>)Array.Empty<BcEnvironment>());

        public Task<BcEnvironment?> GetEnvironmentAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
        {
            Requested.Add(environmentName);
            return Task.FromResult(OnGet(environmentName));
        }

        // The delivery flow never reads or writes Microsoft's update window - that is
        // context on the project page, not an input to a publish.
        public Task<BcUpdateSettings?> GetUpdateSettingsAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<BcEnvironmentOperation>> ListEnvironmentOperationsAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<BcTenantStorage> GetTenantStorageAsync(string accessToken, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<BcEnvironmentUpdate>> ListEnvironmentUpdatesAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<BcTimeZone>> ListTimezonesAsync(string accessToken, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetAppUpdateCadenceAsync(string accessToken, string? applicationFamily, string environmentName, string cadence, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool?> GetM365AccessAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetM365AccessAsync(string accessToken, string? applicationFamily, string environmentName, bool enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SelectTargetVersionAsync(string accessToken, string? applicationFamily, string environmentName, string targetVersion, string? targetVersionType, DateTimeOffset? selectedDateTime = null, bool? ignoreUpdateWindow = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetUpdateSettingsAsync(string accessToken, string? applicationFamily, string environmentName, TimeOnly start, TimeOnly end, string windowsTimeZoneId, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task RecoverEnvironmentAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default) => throw new NotSupportedException();
        /// <summary>Who is signed in, for the check before a deployment, unless <see cref="SessionsThrow"/> is set.</summary>
        public IReadOnlyList<BcSession> Sessions = [];
        public Exception? SessionsThrow;
        public TimeSpan SessionsDelay = TimeSpan.Zero;
        public async Task<IReadOnlyList<BcSession>> ListSessionsAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
        {
            Requested.Add(environmentName);
            if (SessionsDelay > TimeSpan.Zero) await Task.Delay(SessionsDelay, ct);
            return SessionsThrow is not null ? throw SessionsThrow : Sessions;
        }
        public Task CancelSessionAsync(string accessToken, string? applicationFamily, string environmentName, int sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BcEnvironmentCopy> CopyEnvironmentAsync(string accessToken, string? applicationFamily, string sourceEnvironmentName, string newEnvironmentName, string newEnvironmentType, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BcProductionMatchMetrics> GetProductionMatchMetricsAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<BcProductionMatchStart> MatchProductionConfigurationAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// The App Management surface. Uploads are recorded in order and answered with an
    /// operation whose ids the run is expected to keep; the poll then reports whatever
    /// <see cref="StatusByApp"/> says for that app. Statuses come back in the upload
    /// endpoint's lowercase spelling, which is not the casing the operations endpoint
    /// uses - that difference is exactly what the run must not depend on.
    /// </summary>
    private sealed class FakeAppManagementClient : IBcAppManagementClient
    {
        /// <summary>App name to the status its install operation reports. Missing = "succeeded".</summary>
        public Dictionary<string, string> StatusByApp { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A failed operation's errorMessage exactly as Business Central sent it, with no
        /// codes read out beforehand - the codes then only exist inside the text (#930).
        /// Null = the default Danish sentence with the codes alongside.
        /// </summary>
        public string? FailedErrorMessage { get; set; }

        /// <summary>App names in upload order, so a test can assert dependency order was kept.</summary>
        public List<string> UploadedOrder { get; } = new();

        /// <summary>What the environment already has installed. Empty = every app is new to it.</summary>
        public List<BcInstalledApp> Installed { get; } = new();

        /// <summary>Versions already waiting for a schedule. Empty = nothing is queued.</summary>
        public List<BcScheduledPteOperation> Scheduled { get; } = new();

        /// <summary>What the last upload was sent with, for the tests that pin the call.</summary>
        public string? LastSchedule;
        public string? LastSyncMode;
        public string? LastLanguageId;
        public string? LastFamily;
        public bool LastInstallDependencies;

        private readonly Dictionary<Guid, string> _appNameByAppId = new();

        /// <summary>Tokens Business Central answers with 401, as it does once one has expired.</summary>
        public HashSet<string> ExpiredTokens { get; } = new();

        /// <summary>Runs after each upload is accepted, so a test can let time pass.</summary>
        public Action? AfterUpload { get; set; }

        private void Authorize(string accessToken)
        {
            if (ExpiredTokens.Contains(accessToken))
            {
                throw new BcApiException(System.Net.HttpStatusCode.Unauthorized, "The access token has expired.");
            }
        }

        public Task<IReadOnlyList<BcInstalledApp>> ListInstalledAppsAsync(
            string accessToken, string applicationFamily, string environmentName, CancellationToken ct = default)
        {
            LastFamily = applicationFamily;
            return Task.FromResult((IReadOnlyList<BcInstalledApp>)Installed);
        }

        public Task<BcAppOperation> InstallPteAsync(
            string accessToken, string applicationFamily, string environmentName, byte[] appBytes, string fileName,
            string deploymentSchedule, string syncMode, string languageId, bool installOrUpdateNeededDependencies,
            CancellationToken ct = default)
        {
            Authorize(accessToken);
            // The seed names artifacts "<App Name>_<version>.app".
            var appName = fileName[..fileName.LastIndexOf('_')];
            UploadedOrder.Add(appName);
            LastSchedule = deploymentSchedule;
            LastSyncMode = syncMode;
            LastLanguageId = languageId;
            LastInstallDependencies = installOrUpdateNeededDependencies;

            var appId = Guid.NewGuid();
            _appNameByAppId[appId] = appName;
            var status = BcDeploymentSchedule.IsDeferred(deploymentSchedule) ? "scheduled" : "running";
            AfterUpload?.Invoke();
            return Task.FromResult(Operation(appId, status));
        }

        public Task<BcAppOperation?> GetAppOperationAsync(
            string accessToken, string applicationFamily, string environmentName, Guid appId, Guid operationId,
            CancellationToken ct = default)
        {
            Authorize(accessToken);
            var name = _appNameByAppId.GetValueOrDefault(appId, string.Empty);
            var status = StatusByApp.GetValueOrDefault(name, "succeeded");
            var operation = Operation(appId, status, operationId);
            if (status == "failed" && FailedErrorMessage is { } raw)
            {
                operation = operation with { ErrorMessage = raw, ErrorCode = string.Empty, InnerErrorCode = string.Empty };
            }
            return Task.FromResult<BcAppOperation?>(operation);
        }

        public Task<IReadOnlyList<BcScheduledPteOperation>> ListScheduledPteOperationsAsync(
            string accessToken, string applicationFamily, string environmentName, CancellationToken ct = default)
            => Task.FromResult((IReadOnlyList<BcScheduledPteOperation>)Scheduled);
        public Task<IReadOnlyList<BcAvailableAppUpdate>> ListAvailableUpdatesAsync(string accessToken, string applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();

        /// <summary>Scheduled installs cancelled, as (app id, version, schedule).</summary>
        public List<(Guid AppId, string Version, string Schedule)> Removed { get; } = new();

        /// <summary>When set, cancelling a scheduled install is refused with this message.</summary>
        public string? RemoveRefusal { get; set; }

        /// <summary>When set, the cancel is lost on the way back (after Business Central acted on it when <see cref="RemoveTakesEffect"/>).</summary>
        public Exception? RemoveFault { get; set; }
        public bool RemoveTakesEffect { get; set; }

        /// <summary>Runs while Business Central is being asked to cancel, to look at or change what the move wrote first.</summary>
        public Func<Task>? DuringRemove { get; set; }

        public async Task<BcAppOperation> RemoveScheduledPteVersionAsync(
            string accessToken, string applicationFamily, string environmentName, Guid appId, string targetVersion,
            string scheduleKind, CancellationToken ct = default)
        {
            if (DuringRemove is { } during) await during();
            if (RemoveRefusal is { } refusal) throw new BcApiException(null, refusal);
            if (RemoveFault is { } fault)
            {
                if (RemoveTakesEffect) Scheduled.RemoveAll(s => s.AppId == appId && s.TargetAppVersion == targetVersion);
                throw fault;
            }
            Removed.Add((appId, targetVersion, scheduleKind));
            return Operation(appId, "canceled");
        }

        private static BcAppOperation Operation(Guid appId, string status, Guid? operationId = null) => new(
            Id: operationId ?? Guid.NewGuid(),
            AppId: appId,
            Type: "install",
            Status: BcAppManagementClient.ParseStatus(status),
            RawStatus: status,
            SourceAppVersion: string.Empty,
            TargetAppVersion: string.Empty,
            ScheduleKind: null,
            // A real failure comes back in the environment's language; nothing may read it.
            ErrorMessage: status == "failed" ? "Installationen af udvidelsen mislykkedes." : string.Empty,
            ErrorCode: status == "failed" ? "ExtensionChangeFailed" : string.Empty,
            InnerErrorCode: status == "failed" ? "TenantSyncFailure" : string.Empty,
            CanBeCanceled: false,
            CreatorPrincipalType: "app",
            CreatedOn: DateTimeOffset.UtcNow,
            StartedOn: null,
            CompletedOn: null);
        public Task<BcAppOperation> UpdateAppAsync(string accessToken, string applicationFamily, string environmentName, Guid appId, string targetVersion, bool useEnvironmentUpdateWindow, bool installOrUpdateNeededDependencies, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
