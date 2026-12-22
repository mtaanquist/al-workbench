using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.Testing;
using ALDevToolbox.Tests.Auth;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Testing;

/// <summary>
/// Setting up test pipelines (v14, <c>.design/test-pipelines.md</c>): the build pipeline
/// must be the solution's own and compile test apps, names are unique per solution among
/// live pipelines, archiving disables and frees the name, and only people who manage the
/// solution may change them.
/// </summary>
public sealed class TestPipelineServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    public TestPipelineServiceTests()
    {
        _db.OrgContext.IsSiteAdmin = true;
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Create_stores_the_pipeline_enabled_with_its_choices()
    {
        var (projectId, buildId) = await SeedAsync();

        var id = await Service().CreateAsync(new TestPipelineInput(
            projectId, "  CRONUS tests  ", buildId, TestPipelineVersion.NextMinor, TestPipelineTrigger.Nightly));

        await using var read = _db.NewContext();
        var tp = await read.OeTestPipelines.AsNoTracking().SingleAsync(t => t.Id == id);
        tp.Name.Should().Be("CRONUS tests");
        tp.OrganizationId.Should().Be(TestDb.DefaultOrgId);
        tp.BuildPipelineId.Should().Be(buildId);
        tp.BcVersion.Should().Be(TestPipelineVersion.NextMinor);
        tp.RunsWhen.Should().Be(TestPipelineTrigger.Nightly);
        tp.DisabledAt.Should().BeNull("a test pipeline changes nothing a customer sees, so it starts enabled");
    }

    [Fact]
    public async Task A_build_pipeline_that_does_not_compile_test_apps_is_refused()
    {
        var (projectId, _) = await SeedAsync();
        var plain = await SeedBuildPipelineAsync(projectId, compileTestApps: false, name: "CRONUS build");

        var act = () => Service().CreateAsync(new TestPipelineInput(
            projectId, "Tests", plain, TestPipelineVersion.Build, TestPipelineTrigger.AfterBuild));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["BuildPipelineId"]
            .Should().Contain("CRONUS build doesn't compile test apps");
    }

    [Fact]
    public async Task A_build_pipeline_from_another_solution_is_refused()
    {
        var (projectId, _) = await SeedAsync();
        var (_, otherBuild) = await SeedAsync();

        var act = () => Service().CreateAsync(new TestPipelineInput(
            projectId, "Tests", otherBuild, TestPipelineVersion.Build, TestPipelineTrigger.AfterBuild));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("BuildPipelineId");
    }

    [Fact]
    public async Task Every_problem_is_reported_at_once()
    {
        var (projectId, _) = await SeedAsync();

        var act = () => Service().CreateAsync(new TestPipelineInput(projectId, " ", 0, "sometime", "whenever"));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Keys
            .Should().BeEquivalentTo(["Name", "BuildPipelineId", "BcVersion", "RunsWhen"]);
    }

    [Fact]
    public async Task A_name_is_unique_per_solution_until_its_pipeline_is_archived()
    {
        var (projectId, buildId) = await SeedAsync();
        var first = await Create(projectId, buildId, "CRONUS tests");

        var clash = () => Create(projectId, buildId, "CRONUS tests");
        (await clash.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Name");

        await Service().SetArchivedAsync(first, archived: true);
        await Create(projectId, buildId, "CRONUS tests");

        var restore = () => Service().SetArchivedAsync(first, archived: false);
        (await restore.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Name");
    }

    [Fact]
    public async Task The_same_name_is_fine_in_another_solution()
    {
        var (a, buildA) = await SeedAsync();
        var (b, buildB) = await SeedAsync();

        await Create(a, buildA, "Tests");
        await Create(b, buildB, "Tests");

        await using var read = _db.NewContext();
        (await read.OeTestPipelines.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Update_changes_the_settings_but_not_the_solution()
    {
        var (projectId, buildId) = await SeedAsync();
        var other = await SeedBuildPipelineAsync(projectId);
        var id = await Create(projectId, buildId, "Tests");
        var (otherProject, _) = await SeedAsync();

        await Service().UpdateAsync(id, new TestPipelineInput(
            otherProject, "Nightly tests", other, TestPipelineVersion.NextMajor, TestPipelineTrigger.Manual));

        await using var read = _db.NewContext();
        var tp = await read.OeTestPipelines.AsNoTracking().SingleAsync(t => t.Id == id);
        tp.ProjectId.Should().Be(projectId);
        tp.Name.Should().Be("Nightly tests");
        tp.BuildPipelineId.Should().Be(other);
        tp.BcVersion.Should().Be(TestPipelineVersion.NextMajor);
        tp.RunsWhen.Should().Be(TestPipelineTrigger.Manual);
    }

    [Fact]
    public async Task Archiving_disables_restoring_keeps_it_disabled_and_an_archived_one_cannot_be_edited_or_enabled()
    {
        var (projectId, buildId) = await SeedAsync();
        var id = await Create(projectId, buildId, "Tests");

        await Service().SetArchivedAsync(id, archived: true);
        var stored = await Stored(id);
        stored.ArchivedAt.Should().NotBeNull();
        stored.DisabledAt.Should().NotBeNull();

        var enable = () => Service().SetDisabledAsync(id, disabled: false);
        await enable.Should().ThrowAsync<PlanValidationException>();
        var edit = () => Service().UpdateAsync(id, new TestPipelineInput(projectId, "X", buildId, TestPipelineVersion.Build, TestPipelineTrigger.Manual));
        await edit.Should().ThrowAsync<PlanValidationException>();

        await Service().SetArchivedAsync(id, archived: false);
        stored = await Stored(id);
        stored.ArchivedAt.Should().BeNull();
        stored.DisabledAt.Should().NotBeNull("nothing runs until someone enables it again");

        await Service().SetDisabledAsync(id, disabled: false);
        (await Stored(id)).DisabledAt.Should().BeNull();
    }

    [Fact]
    public async Task A_refused_restore_leaves_the_page_reading_what_is_stored()
    {
        var (projectId, buildId) = await SeedAsync();
        var first = await Create(projectId, buildId, "Tests");
        await Service().SetArchivedAsync(first, archived: true);
        await Create(projectId, buildId, "Tests");

        // One service, one context, as a page keeps between clicks.
        var page = Service();
        var restore = () => page.SetArchivedAsync(first, archived: false);
        (await restore.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Name"].Should().Contain("Rename or archive that one");

        var again = () => page.SetArchivedAsync(first, archived: false);
        await again.Should().ThrowAsync<PlanValidationException>("the second try must not read the refused change and do nothing");
        var enable = () => page.SetDisabledAsync(first, disabled: false);
        await enable.Should().ThrowAsync<PlanValidationException>();
        (await Stored(first)).ArchivedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Update_refuses_a_build_pipeline_without_test_apps()
    {
        var (projectId, buildId) = await SeedAsync();
        var plain = await SeedBuildPipelineAsync(projectId, compileTestApps: false);
        var id = await Create(projectId, buildId, "Tests");

        var act = () => Service().UpdateAsync(id, new TestPipelineInput(projectId, "Tests", plain, TestPipelineVersion.Build, TestPipelineTrigger.AfterBuild));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("BuildPipelineId");
        (await Stored(id)).BuildPipelineId.Should().Be(buildId);
    }

    [Fact]
    public async Task Changes_are_audited()
    {
        var (projectId, buildId) = await SeedAsync();
        await using (var audited = _db.NewContextWithAudit(TestDb.NewAuditInterceptor()))
        {
            var svc = new TestPipelineService(audited, _db.OrgContext, new ProjectAccess(audited, _db.OrgContext), TimeProvider.System,
                NullLogger<TestPipelineService>.Instance);
            var id = await svc.CreateAsync(new TestPipelineInput(projectId, "Tests", buildId, TestPipelineVersion.Build, TestPipelineTrigger.AfterBuild));
            await svc.SetDisabledAsync(id, disabled: true);
        }

        await using var read = _db.NewContext();
        (await read.AuditLog.AsNoTracking().Where(a => a.EntityType == AuditEntityType.TestPipeline).Select(a => a.Action).ToListAsync())
            .Should().BeEquivalentTo([AuditAction.Created, AuditAction.Updated]);
    }

    [Fact]
    public async Task List_leaves_out_archived_unless_asked_and_shows_the_build_pipeline()
    {
        var (projectId, buildId) = await SeedAsync();
        var live = await Create(projectId, buildId, "Live");
        var gone = await Create(projectId, buildId, "Gone");
        await Service().SetArchivedAsync(gone, archived: true);

        var rows = await Service().ListAsync(projectId);
        rows.Select(r => r.Id).Should().Equal(live);
        rows[0].BuildPipelineName.Should().StartWith("Build ");

        (await Service().ListAsync(projectId, includeArchived: true)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Someone_who_cannot_manage_the_solution_cannot_create_or_change_one()
    {
        var (projectId, buildId) = await SeedAsync(visibility: ProjectVisibility.ReadOnly);
        var id = await Create(projectId, buildId, "Tests");
        var user = await GatewayTestKit.SeedUserAsync(_db, TestDb.DefaultOrgId, UserRole.User, "user@cronus.example");
        _db.OrgContext.IsSiteAdmin = false;
        _db.OrgContext.CurrentUserId = user.Id;

        var create = () => Create(projectId, buildId, "Mine");
        await create.Should().ThrowAsync<ProjectAccessDeniedException>();
        var disable = () => Service().SetDisabledAsync(id, disabled: true);
        await disable.Should().ThrowAsync<ProjectAccessDeniedException>();
        (await Service().CanManageAsync(id)).Should().BeFalse();
    }

    [Fact]
    public async Task Another_organisation_never_sees_them()
    {
        var (projectId, buildId) = await SeedAsync();
        var id = await Create(projectId, buildId, "Tests");
        _db.OrgContext.CurrentOrganizationId = TestDb.OtherOrgId;

        (await Service().ListAsync()).Should().BeEmpty();
        (await Service().GetAsync(id)).Should().BeNull();
    }

    private Task<int> Create(int projectId, int buildId, string name) =>
        Service().CreateAsync(new TestPipelineInput(projectId, name, buildId, TestPipelineVersion.Build, TestPipelineTrigger.AfterBuild));

    private async Task<OeTestPipeline> Stored(int id)
    {
        await using var read = _db.NewContext();
        return await read.OeTestPipelines.AsNoTracking().SingleAsync(t => t.Id == id);
    }

    private TestPipelineService Service()
    {
        var ctx = _db.NewContext();
        return new TestPipelineService(ctx, _db.OrgContext, new ProjectAccess(ctx, _db.OrgContext), TimeProvider.System,
            NullLogger<TestPipelineService>.Instance);
    }

    private async Task<(int ProjectId, int BuildId)> SeedAsync(ProjectVisibility visibility = ProjectVisibility.Public)
    {
        await using var ctx = _db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS " + Guid.NewGuid().ToString("N"),
            Visibility = visibility,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        return (project.Id, await SeedBuildPipelineAsync(project.Id));
    }

    private async Task<int> SeedBuildPipelineAsync(int projectId, bool compileTestApps = true, string? name = null)
    {
        await using var ctx = _db.NewContext();
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Name = name ?? "Build " + Guid.NewGuid().ToString("N"),
            CompileTestApps = compileTestApps,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return pipeline.Id;
    }
}
