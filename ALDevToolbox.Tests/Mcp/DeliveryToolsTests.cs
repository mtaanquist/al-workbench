using System.Text.Json;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Domain.ValueObjects.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Delivery;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.ObjectExplorer.Bc;
using ALDevToolbox.Services.Mcp.Tools;
using ALDevToolbox.Tests.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace ALDevToolbox.Tests.Mcp;

/// <summary>
/// The MCP delivery surface — the agent-facing parallel of the Releases web tool.
/// Pins release-pipeline listing, the publish_build → delivery-id contract (delegating
/// to DeliveryService), the unknown-pipeline guard, and the access-denied → McpException
/// translation. The publish here only enqueues (no worker runs), so the BC seams are
/// never exercised. See .design/saas-delivery.md ("MCP parity").
/// </summary>
public sealed class DeliveryToolsTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly DeliveryQueue _queue = new();

    public DeliveryToolsTests()
    {
        _db.OrgContext.IsSiteAdmin = true; // manage rights via the project owner
    }

    public void Dispose() => _db.Dispose();

    private DeliveryTools NewTools(AppDbContext ctx, HttpMessageHandler? api = null) =>
        new(new DeliveryService(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
                new DeliveryTargetFactory(new ThrowingTokenSource(), new ThrowingAppManagementClient(), new ThrowingAdminClient(),
                    new GatewayTargetServices(ctx,
                        new ALDevToolbox.Services.Gateways.GatewayCommandService(ctx, _db.OrgContext, new ALDevToolbox.Services.Gateways.GatewayCommandSignal(),
                            TimeProvider.System, NullLogger<ALDevToolbox.Services.Gateways.GatewayCommandService>.Instance),
                        TimeProvider.System, NullLogger<GatewayDeliveryTarget>.Instance)), _queue,
                new ALDevToolbox.Services.ObjectExplorer.Bc.BcPanelCache(TimeProvider.System),
                _db.NewToolEnablement(ctx),
                TimeProvider.System,
                NullLogger<DeliveryService>.Instance),
            new ReleasePipelineService(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext),
                _db.NewToolEnablement(ctx), NullLogger<ReleasePipelineService>.Instance),
            _db.NewGitHubReleaseService(ctx, _db.NewGitHubAppClient(ctx, api ?? new UnreachableGitHub()),
                _db.NewGitHubAccessService(ctx, _db.NewGitHubAppClient(ctx, api ?? new UnreachableGitHub()))),
            new ArtifactService(ctx, new ProjectAccess(ctx, _db.OrgContext)));

    /// <summary>Stands in for a GitHub nothing in these tests is meant to reach.</summary>
    private sealed class UnreachableGitHub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("GitHub is not reachable from this test.");
    }

    [Fact]
    public async Task List_release_pipelines_returns_the_orgs_pipelines()
    {
        await using (var ctx = _db.NewContext())
        {
            await SeedAsync(ctx, new[] { "CRONUS Core" }, envType: "Production");
        }

        await using var read = _db.NewContext();
        var rows = (await NewTools(read).ListReleasePipelinesAsync()).Rows;

        rows.Should().ContainSingle(r => r.Name == "CRONUS App → Production" && r.EnvironmentName == "Production");
    }

    [Fact]
    public async Task List_deployment_pipelines_narrows_by_search_and_limit()
    {
        await using (var ctx = _db.NewContext())
        {
            var seed = await SeedAsync(ctx, new[] { "CRONUS Core" }, envType: "Production");
            // Named unlike its type, so the search has to read the type to find it.
            await ctx.OeProjectEnvironments.Where(e => e.ProjectId == seed.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.Name, "Live"));
            await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Name, "CRONUS App to Live"));
        }

        await using var read = _db.NewContext();
        var tools = NewTools(read);

        (await tools.ListReleasePipelinesAsync(search: "production")).Rows.Should().ContainSingle();
        (await tools.ListReleasePipelinesAsync(search: "live")).Rows.Should().ContainSingle();
        (await tools.ListReleasePipelinesAsync(search: "nowhere")).Rows.Should().BeEmpty();
        var cut = await tools.ListReleasePipelinesAsync(limit: 0);
        cut.Rows.Should().HaveCount(1, "a limit below one still returns one row");
    }

    [Fact]
    public async Task List_release_pipelines_leaves_out_archived_ones()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" }, envType: "Production");
            await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.DisabledAt, DateTime.UtcNow).SetProperty(r => r.ArchivedAt, DateTime.UtcNow));
        }

        await using var read = _db.NewContext();
        (await NewTools(read).ListReleasePipelinesAsync()).Rows.Should().NotContain(r => r.Id == seed.ReleasePipelineId);
    }

    [Fact]
    public async Task Publish_build_queues_a_delivery_and_returns_its_id()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core", "CRONUS Sales" });
        }

        await using var read = _db.NewContext();
        var result = await NewTools(read).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId);

        result.DeploymentId.Should().BeGreaterThan(0);

        await using var verify = _db.NewContext();
        var delivery = await verify.OeProjectDeliveries.AsNoTracking()
            .SingleAsync(d => d.Id == result.DeploymentId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        delivery.ReleasePipelineId.Should().Be(seed.ReleasePipelineId);
        delivery.StartedByAgent.Should().BeTrue("the run checks the environment type again for agent deployments");
        delivery.DiagnosticsLog.Should().Contain("Started by an AI assistant")
            .And.NotContain("confirmation step", "a person gets no confirmation step on a sandbox either");
    }

    [Fact]
    public async Task Publish_build_releases_now_even_when_the_pipeline_installs_in_the_delivery_window()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
            var envId = await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                .Select(r => r.ProjectEnvironmentId).SingleAsync();
            // A window that opens an hour from now: the web dialog would default to it.
            var opens = TimeOnly.FromDateTime(DateTime.UtcNow.AddHours(1));
            await ctx.OeProjectEnvironments.Where(e => e.Id == envId)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(e => e.UpdateWindowStart, opens)
                    .SetProperty(e => e.UpdateWindowEnd, opens.AddHours(2)));
            await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.DeploymentSchedule, BcDeploymentSchedule.OurDeliveryWindow));
        }

        await using var read = _db.NewContext();
        var result = await NewTools(read).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var verify = _db.NewContext();
        var delivery = await verify.OeProjectDeliveries.AsNoTracking()
            .SingleAsync(d => d.Id == result.DeploymentId);
        delivery.ScheduledFor.Should().BeBefore(DateTime.UtcNow.AddMinutes(1), "the tool releases now, not at the window");
        delivery.DeploymentSchedule.Should().Be(BcDeploymentSchedule.Immediate);
        delivery.ScheduledByDeliveryWindow.Should().BeTrue();
        delivery.ScheduledOutsideWindow.Should().BeTrue();
    }

    [Fact]
    public async Task Publish_build_refuses_a_production_environment_while_the_organisation_does_not_allow_it()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" }, envType: "Production");
        }

        await using var read = _db.NewContext();
        var act = () => NewTools(read).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<McpException>()).Which.Message
            .Should().Contain(DeliveryService.ProductionRefusedForAgents("Production"));
        await using var verify = _db.NewContext();
        (await verify.OeProjectDeliveries.AsNoTracking().AnyAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId))
            .Should().BeFalse("nothing is queued when the agent is refused");
    }

    [Fact]
    public async Task Publish_build_deploys_to_production_immediately_once_the_organisation_allows_it()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" }, envType: "Production");
            await AllowAgentsToDeployToProductionAsync(ctx);
        }

        await using var read = _db.NewContext();
        var result = await NewTools(read).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var verify = _db.NewContext();
        var delivery = await verify.OeProjectDeliveries.AsNoTracking()
            .SingleAsync(d => d.Id == result.DeploymentId);
        delivery.Status.Should().Be(ProjectDeliveryStatus.Scheduled);
        delivery.ScheduledFor.Should().BeBefore(DateTime.UtcNow.AddMinutes(1), "an allowed agent deployment runs now, unconfirmed");
        delivery.DiagnosticsLog.Should().Contain("Started by an AI assistant").And.Contain("without the confirmation step");
    }

    [Fact]
    public async Task Publish_build_refuses_an_on_premises_production_tier_even_when_the_organisation_allows_production()
    {
        // The organisation's "agents may deploy to production" covers Business Central
        // online only; on-premises production starts as a person's decision (#1367).
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" }, envType: "Production");
            await LinkOnPremisesAsync(ctx, seed);
            await AllowAgentsToDeployToProductionAsync(ctx);
        }

        await using var read = _db.NewContext();
        var act = () => NewTools(read).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<McpException>()).Which.Message
            .Should().Contain(DeliveryService.OnPremisesProductionRefusedForAgents("Production"));
        await using var verify = _db.NewContext();
        (await verify.OeProjectDeliveries.AsNoTracking().AnyAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId))
            .Should().BeFalse("nothing is queued when the agent is refused");
    }

    [Fact]
    public async Task Publish_build_deploys_to_an_on_premises_test_tier_and_list_deployments_shows_it()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" }, envType: "Sandbox");
            await LinkOnPremisesAsync(ctx, seed);
        }

        await using var read = _db.NewContext();
        var result = await NewTools(read).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId);

        await using var list = _db.NewContext();
        var rows = await NewTools(list).ListDeliveriesAsync(seed.ReleasePipelineId);
        rows.Rows.Should().ContainSingle(r => r.Id == result.DeploymentId && r.Status == ProjectDeliveryStatus.Scheduled);
    }

    /// <summary>Turns the seeded environment into a linked on-premises tier on an approved, online gateway.</summary>
    private static async Task LinkOnPremisesAsync(AppDbContext ctx, Seed seed)
    {
        var now = DateTime.UtcNow;
        var gateway = new ALDevToolbox.Domain.Entities.Gateway
        {
            OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS hosting", MachineName = "CRONUS-GW01",
            KeyFingerprint = Guid.NewGuid().ToString("N"),
            State = ALDevToolbox.Domain.Entities.GatewayState.Approved, RegisteredAt = now, KeyRegisteredAt = now, LastSeenAt = now,
        };
        var instance = new ALDevToolbox.Domain.Entities.GatewayInstance
        {
            OrganizationId = TestDb.DefaultOrgId, Gateway = gateway, Machine = "CRONUS-BC01", Name = "BC250", State = "Running",
            FirstReportedAt = now, ReportedAt = now, ReadAt = now,
        };
        ctx.GatewayInstances.Add(instance);
        await ctx.SaveChangesAsync();
        var envId = await ctx.OeReleasePipelines.Where(r => r.Id == seed.ReleasePipelineId).Select(r => r.ProjectEnvironmentId).SingleAsync();
        await ctx.OeProjectEnvironments.Where(e => e.Id == envId).ExecuteUpdateAsync(u => u
            .SetProperty(e => e.Kind, OeEnvironmentKind.OnPremises)
            .SetProperty(e => e.TenantId, "default")
            .SetProperty(e => e.GatewayInstanceId, instance.Id));
    }

    private static async Task AllowAgentsToDeployToProductionAsync(AppDbContext ctx)
    {
        var row = await ctx.OrganizationSettings.FirstOrDefaultAsync(s => s.OrganizationId == TestDb.DefaultOrgId);
        if (row is null)
        {
            row = new ALDevToolbox.Domain.Entities.OrganizationSettings { OrganizationId = TestDb.DefaultOrgId };
            ctx.OrganizationSettings.Add(row);
        }
        row.AgentsMayDeployToProduction = true;
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task Publish_build_surfaces_validation_as_mcp_exception()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            // A failed build can't be released — DeliveryService throws PlanValidationException.
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" }, buildStatus: ProjectBuildStatus.Failed);
        }

        await using var read = _db.NewContext();
        var act = () => NewTools(read).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("Couldn't deploy");
    }

    [Fact]
    public async Task Publish_build_surfaces_access_denied_as_mcp_exception()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
        }

        // A non-owner, non-admin user can't release this ownerless project's builds -
        // once the project is narrowed. A Public solution is managed by everyone in the
        // organisation, so there is nobody it would refuse.
        await using (var narrow = _db.NewContext())
        {
            var project = await narrow.OeProjects.SingleAsync(p => p.Id == seed.ProjectId);
            project.Visibility = ProjectVisibility.ReadOnly;
            await narrow.SaveChangesAsync();
        }

        // A real colleague with nothing granting them this solution: not an admin, not
        // its owner, on no team.
        const int colleagueId = 9620;
        await using (var seedUser = _db.NewContext())
        {
            seedUser.Users.Add(new ALDevToolbox.Domain.Entities.User
            {
                Id = colleagueId, OrganizationId = TestDb.DefaultOrgId, Email = "pat@cronus.example", PasswordHash = "x",
                DisplayName = "Pat", Role = ALDevToolbox.Domain.Entities.UserRole.Editor,
                Status = ALDevToolbox.Domain.Entities.UserStatus.Active, CreatedAt = DateTime.UtcNow,
            });
            await seedUser.SaveChangesAsync();
        }
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = colleagueId;

        await using var read = _db.NewContext();
        var act = () => NewTools(read).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Be(
            "You don't have permission to deploy this solution's builds — you must be someone who manages the solution.");
        await using var verify = _db.NewContext();
        (await verify.OeProjectDeliveries.AsNoTracking().AnyAsync(d => d.ReleasePipelineId == seed.ReleasePipelineId))
            .Should().BeFalse("nothing is queued when the caller is refused");
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task List_deliveries_throws_for_an_unknown_pipeline()
    {
        await using var read = _db.NewContext();
        var act = () => NewTools(read).ListDeliveriesAsync(999999);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("not found");
    }

    [Fact]
    public async Task List_deliveries_returns_a_published_deliverys_history()
    {
        Seed seed;
        int deliveryId;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
            deliveryId = (await NewTools(ctx).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId)).DeploymentId;
        }

        await using var read = _db.NewContext();
        var rows = (await NewTools(read).ListDeliveriesAsync(seed.ReleasePipelineId)).Rows;

        rows.Should().ContainSingle(d => d.Id == deliveryId && d.Status == ProjectDeliveryStatus.Scheduled);
        rows[0].Apps.Should().ContainSingle(a => a.AppName == "CRONUS Core");
    }

    [Fact]
    public async Task List_deliveries_cuts_long_messages_and_reads_one_deployment_whole()
    {
        Seed seed;
        int first, second;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
            first = (await NewTools(ctx).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId)).DeploymentId;
        }
        await using (var ctx = _db.NewContext())
        {
            second = (await NewTools(ctx).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId)).DeploymentId;
        }
        // Business Central's schema-sync errors run to thousands of characters (#1525).
        var longMessage = "The field 'CRONUS Amount' cannot be removed. " + new string('x', 2_000);
        await using (var ctx = _db.NewContext())
        {
            var delivery = await ctx.OeProjectDeliveries.SingleAsync(d => d.Id == first);
            delivery.FailureMessage = longMessage;
            foreach (var result in await ctx.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == first).ToListAsync())
                result.Message = longMessage;
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var tools = NewTools(read);
        var listed = (await tools.ListDeliveriesAsync(seed.ReleasePipelineId)).Rows.Single(d => d.Id == first);
        listed.FailureMessage!.Length.Should().BeLessThan(500);
        listed.FailureMessage.Should().Contain("list_deployments with deploymentId has the whole message");
        listed.Apps.Should().OnlyContain(a => a.Message!.Length < 500);

        var one = (await tools.ListDeliveriesAsync(seed.ReleasePipelineId, deploymentId: first)).Rows;
        one.Should().ContainSingle();
        one[0].FailureMessage.Should().Be(longMessage);
        one[0].Apps.Should().OnlyContain(a => a.Message == longMessage);
        one[0].Number.Should().Be(1, "it keeps its place in the pipeline's history");
        (await tools.ListDeliveriesAsync(seed.ReleasePipelineId, deploymentId: second)).Rows.Single().Number.Should().Be(2);

        var act = () => tools.ListDeliveriesAsync(seed.ReleasePipelineId, deploymentId: 999_999);
        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("999999");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_deployment_with_many_long_app_messages_still_fits_one_answer(bool escapedText)
    {
        // #1601, GBC-3: a 20-app deployment whose installs all failed with long
        // Business Central errors. The deployment's own message stays whole.
        Seed seed;
        int id;
        var apps = Enumerable.Range(1, 20).Select(i => $"CRONUS App {i:00}").ToArray();
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, apps);
            id = (await NewTools(ctx).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId)).DeploymentId;
        }
        var deploymentMessage = "The deployment failed. " + new string('d', 3_000);
        await using (var ctx = _db.NewContext())
        {
            var delivery = await ctx.OeProjectDeliveries.SingleAsync(d => d.Id == id);
            delivery.FailureMessage = deploymentMessage;
            foreach (var result in await ctx.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == id).ToListAsync())
                result.Message = "The extension could not be installed. " + (escapedText
                    // Quotes and Danish letters grow when serialised, which a plain
                    // character count of the cut does not see (#1644 review).
                    ? string.Concat(Enumerable.Repeat("Feltet 'Beløb' i \"Kundeposter\" kan ikke ændres på grund af åbne poster. ", 50))
                    : new string('x', 3_000));
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var answer = await NewTools(read).ListDeliveriesAsync(seed.ReleasePipelineId, deploymentId: id);

        var row = answer.Rows.Should().ContainSingle().Subject;
        row.FailureMessage.Should().Be(deploymentMessage);
        row.Apps.Should().HaveCount(20).And.OnlyContain(a => a.Message!.Contains("whole message"));
        answer.Truncated.Should().BeTrue();
        answer.Note.Should().Contain("cut");
        System.Text.Json.JsonSerializer.Serialize(row, ModelContextProtocol.McpJsonUtilities.DefaultOptions)
            .Length.Should().BeLessThanOrEqualTo(McpAnswerBudget.Characters);
    }

    [Fact]
    public async Task One_deployment_that_fits_is_returned_whole_and_not_marked_cut()
    {
        Seed seed;
        int id;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core", "CRONUS Payroll" });
            id = (await NewTools(ctx).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId)).DeploymentId;
        }
        var message = "Feltet 'Beløb' kan ikke ændres. " + new string('x', 1_000);
        await using (var ctx = _db.NewContext())
        {
            foreach (var result in await ctx.OeProjectDeliveryResults.Where(r => r.ProjectDeliveryId == id).ToListAsync())
                result.Message = message;
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var answer = await NewTools(read).ListDeliveriesAsync(seed.ReleasePipelineId, deploymentId: id);

        answer.Rows.Single().Apps.Should().OnlyContain(a => a.Message == message);
        answer.Truncated.Should().BeFalse();
        answer.Note.Should().BeNull();
    }

    [Fact]
    public async Task List_deliveries_reads_further_back_from_the_oldest_deployment_returned()
    {
        Seed seed;
        var ids = new List<int>();
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
        }
        for (var i = 0; i < 3; i++)
        {
            await using var ctx = _db.NewContext();
            ids.Add((await NewTools(ctx).PublishBuildAsync(seed.ReleasePipelineId, seed.BuildId)).DeploymentId);
        }
        // The two older ones requested in the same instant are told apart by id.
        await using (var ctx = _db.NewContext())
        {
            var same = DateTime.UtcNow.AddHours(-1);
            foreach (var d in await ctx.OeProjectDeliveries.Where(d => d.Id == ids[0] || d.Id == ids[1]).ToListAsync())
                d.CreatedAt = same;
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var tools = NewTools(read);
        var newestPage = await tools.ListDeliveriesAsync(seed.ReleasePipelineId, limit: 1);
        newestPage.Truncated.Should().BeTrue("two older deployments were left out");
        newestPage.Note.Should().Contain("beforeDeploymentId");
        var newest = newestPage.Rows;
        newest.Select(d => (d.Id, d.Number)).Should().Equal((ids[2], 3));
        var older = (await tools.ListDeliveriesAsync(seed.ReleasePipelineId, limit: 1, beforeDeploymentId: newest[^1].Id)).Rows;
        older.Select(d => (d.Id, d.Number)).Should().Equal((ids[1], 2));
        var oldest = await tools.ListDeliveriesAsync(seed.ReleasePipelineId, limit: 5, beforeDeploymentId: older[^1].Id);
        oldest.Rows.Select(d => (d.Id, d.Number)).Should().Equal((ids[0], 1));
        oldest.Truncated.Should().BeFalse();
        oldest.Note.Should().BeNull();
        (await tools.ListDeliveriesAsync(seed.ReleasePipelineId, beforeDeploymentId: ids[0])).Rows.Should().BeEmpty();
        (await tools.ListDeliveriesAsync(seed.ReleasePipelineId, beforeDeploymentId: 999_999)).Rows
            .Should().BeEmpty("that deployment does not exist");
        var both = () => tools.ListDeliveriesAsync(seed.ReleasePipelineId, deploymentId: ids[1], beforeDeploymentId: ids[2]);
        await both.Should().ThrowAsync<McpException>();
    }

    [Fact]
    public async Task List_deliveries_of_a_five_app_solution_stays_within_the_answer_budget()
    {
        // Twenty deployments of a five-app solution, every one deployed and none with a
        // message, ran to about 40,000 characters: the per-app rows make a row long, not
        // the messages (#1572).
        var apps = new[] { "CRONUS Core", "CRONUS Sales", "CRONUS Purchase", "CRONUS Warehouse", "CRONUS Reports" };
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, apps);
            var start = DateTime.UtcNow.AddDays(-30);
            for (var i = 0; i < 60; i++)
            {
                var at = start.AddHours(i * 8);
                var delivery = new OeProjectDelivery
                {
                    OrganizationId = TestDb.DefaultOrgId, ProjectId = seed.ProjectId, ReleasePipelineId = seed.ReleasePipelineId,
                    ProjectBuildId = seed.BuildId, EnvironmentName = "Production", Status = ProjectDeliveryStatus.Deployed,
                    ScheduledFor = at, StartedAt = at, InstallStartedAt = at.AddMinutes(1), FinishedAt = at.AddMinutes(9),
                    CreatedAt = at, UpdatedAt = at,
                };
                for (var a = 0; a < apps.Length; a++)
                {
                    delivery.Results.Add(new OeProjectDeliveryResult
                    {
                        OrganizationId = TestDb.DefaultOrgId, Ordering = a, AppName = apps[a],
                        AppId = Guid.NewGuid().ToString(), AppVersion = $"26.2.{4800 + i}.0", PreviousVersion = $"26.2.{4799 + i}.0",
                        OperationId = Guid.NewGuid(), Status = ProjectDeliveryResultStatus.Completed,
                        StartedAt = at.AddMinutes(a), FinishedAt = at.AddMinutes(a + 1), CreatedAt = at, UpdatedAt = at,
                    });
                }
                ctx.OeProjectDeliveries.Add(delivery);
            }
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var tools = NewTools(read);
        foreach (var limit in new[] { McpListLimit.Default, McpListLimit.Max })
        {
            var page = await tools.ListDeliveriesAsync(seed.ReleasePipelineId, limit: limit);
            JsonSerializer.Serialize(page.Rows, McpJsonUtilities.DefaultOptions).Length
                .Should().BeLessThanOrEqualTo(McpAnswerBudget.Characters, "limit {0} must still fit one answer", limit);
            page.Rows.Should().NotBeEmpty().And.HaveCountLessThan(limit, "the budget, not the limit, cut this history");
            page.Rows.Should().OnlyContain(d => d.Apps.Count == apps.Length);
            page.Truncated.Should().BeTrue();
            page.Note.Should().Contain("too long").And.Contain("beforeDeploymentId");

            // The note's way on reads the next page, which picks up where this one stopped.
            var next = await tools.ListDeliveriesAsync(seed.ReleasePipelineId, limit: limit, beforeDeploymentId: page.Rows[^1].Id);
            next.Rows[0].Number.Should().Be(page.Rows[^1].Number - 1);
        }
    }

    // ── GitHub releases as an artifact source (#632) ──────────────────────

    [Fact]
    public async Task List_github_releases_is_refused_for_a_pipeline_that_releases_builds()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
        }

        await using var read = _db.NewContext();
        var act = () => NewTools(read).ListGitHubReleasesAsync(seed.ReleasePipelineId);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("build pipeline");
    }

    [Fact]
    public async Task Stage_github_release_hands_back_a_build_publish_build_can_take()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
            await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);
        }
        await ConnectOrganisationAsync();

        BuildRow staged;
        await using (var read = _db.NewContext())
        {
            staged = await NewTools(read, GitHubWithOneRelease()).StageGitHubReleaseAsync(seed.ReleasePipelineId, "v1.0.0.0");
        }

        staged.Status.Should().Be(ProjectBuildStatus.Ready);
        staged.GitHubReleaseTag.Should().Be("v1.0.0.0");
        staged.ArtifactCount.Should().Be(1);

        // The whole point of staging: the ordinary publish takes it from here.
        await using var publish = _db.NewContext();
        var result = await NewTools(publish, GitHubWithOneRelease()).PublishBuildAsync(seed.ReleasePipelineId, staged.Id);
        result.DeploymentId.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Stage_github_release_says_so_when_the_tag_is_gone()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
            await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);
        }
        await ConnectOrganisationAsync();

        await using var read = _db.NewContext();
        var act = () => NewTools(read, GitHubWithOneRelease()).StageGitHubReleaseAsync(seed.ReleasePipelineId, "v9.9.9.9");

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("no release tagged");
    }

    [Fact]
    public async Task Stage_github_release_is_refused_when_the_persons_github_account_cannot_see_the_repository()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
            await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);
        }
        await ConnectOrganisationAsync();
        var github = GitHubWithOneRelease(userCanSee: false);

        await using var read = _db.NewContext();
        var list = () => NewTools(read, github).ListGitHubReleasesAsync(seed.ReleasePipelineId);
        var stage = () => NewTools(read, github).StageGitHubReleaseAsync(seed.ReleasePipelineId, "v1.0.0.0");

        (await list.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("doesn't have access");
        (await stage.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("doesn't have access");
        github.Calls.Should().NotContain(c => c.Contains("/releases"));
    }

    [Fact]
    public async Task Both_release_tools_say_so_plainly_when_the_deployment_has_no_GitHub_app()
    {
        // Nothing is configured, so there is no App to act as. An agent gets the
        // sentence a person would see rather than an unhandled exception.
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
            await MakeReleaseSourcedAsync(ctx, seed.ReleasePipelineId);
            ctx.OrganizationSettings.Add(new ALDevToolbox.Domain.Entities.OrganizationSettings
            {
                OrganizationId = TestDb.DefaultOrgId,
                GitHubInstallationId = InstallationId,
                GitHubOrgLogin = OrgLogin,
                GitHubConnectedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        await ActAsLinkedUserAsync();
        var github = new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{GitHubRepo}", System.Net.HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(GitHubRepo));

        await using var read = _db.NewContext();
        var list = () => NewTools(read, github).ListGitHubReleasesAsync(seed.ReleasePipelineId);
        var stage = () => NewTools(read, github).StageGitHubReleaseAsync(seed.ReleasePipelineId, "v1.0.0.0");

        await list.Should().ThrowAsync<McpException>();
        await stage.Should().ThrowAsync<McpException>();
    }

    // ── Project visibility (slice 3) ─────────────────────────────────────

    /// <summary>
    /// A release pipeline inherits its project's visibility. Both the unfiltered
    /// list and the by-id resolve answer a non-member the same way an id in
    /// another org would — absent, then "not found" — never a distinct refusal.
    /// </summary>
    [Fact]
    public async Task A_private_projects_release_pipeline_is_invisible_to_a_non_member()
    {
        Seed seed;
        await using (var ctx = _db.NewContext())
        {
            seed = await SeedAsync(ctx, new[] { "CRONUS Core" });
        }

        const int ownerId = 9700;
        const int memberId = 9701;
        const int outsiderId = 9702;
        int teamId;
        await using (var ctx = _db.NewContext())
        {
            foreach (var (id, email) in new[] { (ownerId, "owner@example.com"), (memberId, "mel@example.com"), (outsiderId, "nils@example.com") })
            {
                ctx.Users.Add(new ALDevToolbox.Domain.Entities.User
                {
                    Id = id, OrganizationId = TestDb.DefaultOrgId, Email = email, PasswordHash = "x",
                    DisplayName = email, Role = ALDevToolbox.Domain.Entities.UserRole.User,
                    Status = ALDevToolbox.Domain.Entities.UserStatus.Active, CreatedAt = DateTime.UtcNow,
                });
            }
            var team = new ALDevToolbox.Domain.Entities.Team
            {
                OrganizationId = TestDb.DefaultOrgId, Name = "NDA team",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            ctx.Teams.Add(team);
            await ctx.SaveChangesAsync();
            teamId = team.Id;
            ctx.TeamMembers.Add(new ALDevToolbox.Domain.Entities.TeamMember
            {
                OrganizationId = TestDb.DefaultOrgId, TeamId = teamId, UserId = memberId, CreatedAt = DateTime.UtcNow,
            });
            var project = await ctx.OeProjects.FirstAsync(p => p.Id == seed.ProjectId);
            project.CreatedByUserId = ownerId;
            await ctx.SaveChangesAsync();
        }

        // Set it Private as a SiteAdmin (the fixture's default identity).
        await using (var ctx = _db.NewContext())
        {
            var access = new ProjectAccess(ctx, _db.OrgContext);
            var discovery = new ProjectDiscoveryService(ctx, _db.OrgContext, access, new ProjectDiscoveryQueue(),
                NullLogger<ProjectDiscoveryService>.Instance);
            await new ProjectService(ctx, _db.OrgContext, access, discovery, _db.NewOfflineGitHubAccessService(ctx), _db.NewRepositoryReadProbe(ctx), _db.NewQuotaGuard(ctx), NullLogger<ProjectService>.Instance)
                .SetAccessAsync(seed.ProjectId, ProjectVisibility.Private, new[] { teamId });
        }

        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = outsiderId;
        await using (var read = _db.NewContext())
        {
            var tools = NewTools(read);
            (await tools.ListReleasePipelinesAsync()).Rows.Should().NotContain(r => r.Id == seed.ReleasePipelineId);
            (await ((Func<Task>)(() => tools.ListDeliveriesAsync(seed.ReleasePipelineId)))
                .Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("not found");
            await ((Func<Task>)(() => tools.ListReleasePipelinesAsync(seed.ProjectId)))
                .Should().ThrowAsync<McpException>();
        }

        _db.OrgContext.CurrentUserId = memberId;
        await using (var read = _db.NewContext())
        {
            var tools = NewTools(read);
            (await tools.ListReleasePipelinesAsync()).Rows.Should().ContainSingle(r => r.Id == seed.ReleasePipelineId);
            (await tools.ListDeliveriesAsync(seed.ReleasePipelineId)).Rows.Should().BeEmpty();
        }
    }

    // ── Seeding (a project → build pipeline → environment → release pipeline → build) ──

    private const long InstallationId = 42;
    private const string OrgLogin = "cronus-dk";
    private const string GitHubRepo = OrgLogin + "/cronus-customer";

    /// <summary>A GitHub with one installable release on the solution's repository.</summary>
    private static FakeGitHubApi GitHubWithOneRelease(bool userCanSee = true) =>
        new FakeGitHubApi()
            .On(HttpMethod.Get, $"/repos/{GitHubRepo}",
                userCanSee ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.NotFound,
                userCanSee ? FakeGitHubApi.RepositoryJson(GitHubRepo) : null)
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                System.Net.HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson("ghs_installation"))
            .On(HttpMethod.Get, $"/repos/{GitHubRepo}/releases/tags/v1.0.0.0", System.Net.HttpStatusCode.OK,
                FakeGitHubApi.ReleaseJson(GitHubRepo, "v1.0.0.0", 900, assets: (5501, "CRONUS Core_1.0.0.0.app")))
            .On(HttpMethod.Get, $"/repos/{GitHubRepo}/releases/tags/", System.Net.HttpStatusCode.NotFound)
            .OnRedirect(HttpMethod.Get, $"/repos/{GitHubRepo}/releases/assets/5501",
                "https://objects.githubusercontent.com/app-bytes")
            .OnBytes(HttpMethod.Get, "/app-bytes", new byte[] { 1, 2, 3 });

    /// <summary>Points the seeded release pipeline at the solution's GitHub repository.</summary>
    private static async Task MakeReleaseSourcedAsync(AppDbContext ctx, int releasePipelineId)
    {
        var rp = await ctx.OeReleasePipelines.SingleAsync(r => r.Id == releasePipelineId);
        var repository = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = rp.ProjectId,
            Provider = RepositoryProvider.GitHub, Url = $"https://github.com/{GitHubRepo}.git",
            DisplayName = "cronus-customer",
        };
        ctx.OeProjectRepositories.Add(repository);
        await ctx.SaveChangesAsync();

        rp.ArtifactSource = ReleaseArtifactSource.GithubRelease;
        rp.BuildPipelineId = null;
        rp.GithubReleaseRepositoryId = repository.Id;
        await ctx.SaveChangesAsync();
    }

    private async Task ConnectOrganisationAsync()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(
            new ALDevToolbox.Services.Operations.GitHubAppInput(
                AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
                ClientSecret: "s3cr3t", ClearClientSecret: false,
                PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));

        await using var ctx = _db.NewContext();
        ctx.OrganizationSettings.Add(new ALDevToolbox.Domain.Entities.OrganizationSettings
        {
            OrganizationId = TestDb.DefaultOrgId,
            GitHubInstallationId = InstallationId,
            GitHubOrgLogin = OrgLogin,
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();

        await ActAsLinkedUserAsync();
    }

    /// <summary>
    /// Seeds a person with a GitHub account connected and makes them the actor: the
    /// release tools ask GitHub whether that person can see the repository.
    /// </summary>
    private async Task ActAsLinkedUserAsync()
    {
        await using (var ctx = _db.NewContext())
        {
            var user = new ALDevToolbox.Domain.Entities.User
            {
                OrganizationId = TestDb.DefaultOrgId, Email = "agent@cronus.example", DisplayName = "Agent",
                PasswordHash = "x", Role = ALDevToolbox.Domain.Entities.UserRole.User,
                Status = ALDevToolbox.Domain.Entities.UserStatus.Active, CreatedAt = DateTime.UtcNow,
            };
            ctx.Users.Add(user);
            await ctx.SaveChangesAsync();
            _db.OrgContext.CurrentUserId = user.Id;
        }
        await _db.LinkGitHubAccountAsync(_db.OrgContext.CurrentUserId!.Value);
    }

    private sealed record Seed(int ProjectId, int ReleasePipelineId, int BuildId);

    private static async Task<Seed> SeedAsync(AppDbContext ctx, string[] appNames, string buildStatus = ProjectBuildStatus.Ready,
        string envType = "Sandbox")
    {
        var now = DateTime.UtcNow;
        var project = new OeProject { OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS " + Guid.NewGuid().ToString("N"), CreatedAt = now, UpdatedAt = now };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();

        var pipeline = new OePipeline { OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = "Build", CreatedAt = now, UpdatedAt = now };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();

        var env = new OeProjectEnvironment
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = envType, Type = envType,
            FetchedAt = now,
        };
        ctx.OeProjectEnvironments.Add(env);
        await ctx.SaveChangesAsync();

        var releasePipeline = new OeReleasePipeline
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = "CRONUS App → " + envType,
            BuildPipelineId = pipeline.Id, ProjectEnvironmentId = env.Id,
            DeploymentSchedule = BcDeploymentSchedule.Immediate, SchemaSyncMode = BcSyncMode.Add,
            CreatedAt = now, UpdatedAt = now,
        };
        ctx.OeReleasePipelines.Add(releasePipeline);
        await ctx.SaveChangesAsync();

        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, PipelineId = pipeline.Id,
            Status = buildStatus, StartedAt = now, FinishedAt = now,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();

        for (var i = 0; i < appNames.Length; i++)
        {
            ctx.OeProjectBuildArtifacts.Add(new OeProjectBuildArtifact
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = build.Id,
                FileName = appNames[i] + ".app", AppName = appNames[i], AppVersion = "1.0.0.0",
                Content = new byte[] { 1, 2, 3 }, CreatedAt = now,
            });
        }
        await ctx.SaveChangesAsync();

        return new Seed(project.Id, releasePipeline.Id, build.Id);
    }

    // The publish here only enqueues; these seams are never reached in these tests.
    private sealed class ThrowingTokenSource : IDeliveryTokenSource
    {
        public Task<BcDeliveryContext> AcquireDeliveryContextAsync(int projectId, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised: publish_build tests only enqueue.");
    }

    private sealed class ThrowingAdminClient : IBcAdminClient
    {
        public Task<IReadOnlyList<BcEnvironment>> ListEnvironmentsAsync(string accessToken, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BcEnvironment?> GetEnvironmentAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BcUpdateSettings?> GetUpdateSettingsAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default) => throw new NotSupportedException();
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
        public Task SetUpdateSettingsAsync(string accessToken, string? applicationFamily, string environmentName, TimeOnly start, TimeOnly end, string windowsTimeZoneId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecoverEnvironmentAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BcSession>> ListSessionsAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CancelSessionAsync(string accessToken, string? applicationFamily, string environmentName, int sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BcEnvironmentCopy> CopyEnvironmentAsync(string accessToken, string? applicationFamily, string sourceEnvironmentName, string newEnvironmentName, string newEnvironmentType, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BcProductionMatchMetrics> GetProductionMatchMetricsAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<BcProductionMatchStart> MatchProductionConfigurationAsync(string accessToken, string? applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    /// <summary>These tools read history and enqueue; none of them talks to BC.</summary>
    private sealed class ThrowingAppManagementClient : IBcAppManagementClient
    {
        public Task<BcAppOperation> InstallPteAsync(string accessToken, string applicationFamily, string environmentName, byte[] appBytes, string fileName, string deploymentSchedule, string syncMode, string languageId, bool installOrUpdateNeededDependencies, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BcAppOperation?> GetAppOperationAsync(string accessToken, string applicationFamily, string environmentName, Guid appId, Guid operationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BcInstalledApp>> ListInstalledAppsAsync(string accessToken, string applicationFamily, string environmentName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BcScheduledPteOperation>> ListScheduledPteOperationsAsync(string accessToken, string applicationFamily, string environmentName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BcAvailableAppUpdate>> ListAvailableUpdatesAsync(string accessToken, string applicationFamily, string environmentName, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<BcAppOperation> RemoveScheduledPteVersionAsync(string accessToken, string applicationFamily, string environmentName, Guid appId, string targetVersion, string scheduleKind, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BcAppOperation> UpdateAppAsync(string accessToken, string applicationFamily, string environmentName, Guid appId, string targetVersion, bool useEnvironmentUpdateWindow, bool installOrUpdateNeededDependencies, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
