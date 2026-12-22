using ALDevToolbox.Components.Pages.Pipelines;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Testing;
using ALDevToolbox.Tests.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Components;

/// <summary>
/// The test pipeline pages (v14, <c>.design/test-pipelines.md</c>). Named user: a BC
/// consultant setting up automated tests for a customer for the first time. Pinned here:
/// the list's first-run state points at the next step, the form picks the only build
/// pipeline that compiles test apps and names the pipeline after it, a build pipeline
/// without test apps is explained rather than silently refused, and the pipeline's page
/// says why there are no runs yet.
/// </summary>
public sealed class TestPipelinePagesTests : IAsyncDisposable
{
    private const int OwnerUserId = 14001;

    private readonly TestDb _db = new();
    private readonly BunitContext _ctx = new();

    public TestPipelinePagesTests()
    {
        _ctx.Services.AddSingleton<IOrganizationContext>(_db.OrgContext);
        _ctx.Services.AddSingleton<ALDevToolbox.Services.Tools.IToolAvailability>(TestDb.EverythingEnabled());
        _ctx.Services.AddDisplayTimeZone(_db);
        _ctx.Services.AddDbContext<ALDevToolbox.Data.AppDbContext>(opts =>
            opts.UseNpgsql(_db.ConnectionString).AddInterceptors(_db.CommandTracker));
        _ctx.Services.AddScoped<ProjectAccess>();
        _ctx.Services.AddScoped<TestPipelineService>();
        _ctx.Services.AddScoped<ProjectService>();
        _ctx.Services.AddScoped<ProjectDiscoveryService>();
        _ctx.Services.AddScoped(sp => _db.NewQuotaGuard(sp.GetRequiredService<ALDevToolbox.Data.AppDbContext>()));
        _db.AddRepositoryReadProbe(_ctx.Services);
        _ctx.Services.AddScoped<ALDevToolbox.Services.Organizations.OrganizationConfigService>();
        _ctx.Services.AddSingleton(new ProjectDiscoveryQueue());
        _ctx.Services.AddSingleton(TimeProvider.System);
        _db.AddStorageServices(_ctx.Services);
        _db.AddGitHubServices(_ctx.Services, new FakeGitHubApi());
        _ctx.Services.AddSingleton(new IconCatalog(NullLogger<IconCatalog>.Instance));
        _ctx.Services.AddSingleton(NullLoggerFactory.Instance);
        _ctx.Services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>),
            typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));

        using var seed = _db.NewContext();
        seed.Users.Add(new User
        {
            Id = OwnerUserId, OrganizationId = TestDb.DefaultOrgId, Email = "owner@cronus.example", DisplayName = "Owner",
            PasswordHash = "x", Role = UserRole.User, Status = UserStatus.Active, CreatedAt = DateTime.UtcNow,
        });
        seed.SaveChanges();
        _db.OrgContext.CurrentUserId = OwnerUserId;
    }

    public async ValueTask DisposeAsync()
    {
        await _ctx.Renderer.DisposeAsync();
        _db.WaitForQueriesToSettle();
        await _ctx.DisposeAsync();
        _db.Dispose();
    }

    private NavigationManager Nav => _ctx.Services.GetRequiredService<NavigationManager>();

    [Fact]
    public void The_empty_list_explains_test_pipelines_and_offers_the_first_one()
    {
        var cut = _ctx.Render<TestPipelinesBrowser>();

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("No test pipelines yet");
            cut.Markup.Should().Contain("Compile test apps");
            cut.FindAll(".btn--primary").Should().ContainSingle();
        });
    }

    [Fact]
    public async Task The_form_picks_the_only_build_pipeline_with_test_apps_and_creating_opens_the_pipeline()
    {
        var (projectId, buildId) = await SeedAsync();

        Nav.NavigateTo($"/pipelines/tests/new?solution={projectId}");
        var cut = _ctx.Render<TestPipelineEdit>();
        cut.WaitForAssertion(() => cut.Find("#tpe-name").GetAttribute("value").Should().Be("Nightly tests"));

        cut.Find(".page-head .btn--primary").Click();

        int id = 0;
        cut.WaitForAssertion(() =>
        {
            var match = System.Text.RegularExpressions.Regex.Match(Nav.ToBaseRelativePath(Nav.Uri), @"^pipelines/tests/(\d+)$");
            match.Success.Should().BeTrue(Nav.Uri);
            id = int.Parse(match.Groups[1].Value);
        });
        await using var read = _db.NewContext();
        var saved = await read.OeTestPipelines.AsNoTracking().SingleAsync(t => t.Id == id);
        saved.BuildPipelineId.Should().Be(buildId);
        saved.Name.Should().Be("Nightly tests");
    }

    [Fact]
    public async Task A_build_pipeline_without_test_apps_is_explained_and_save_stays_off()
    {
        var (projectId, _) = await SeedAsync(compileTestApps: false);

        Nav.NavigateTo($"/pipelines/tests/new?solution={projectId}");
        var cut = _ctx.Render<TestPipelineEdit>();
        cut.WaitForAssertion(() => cut.Find("#tpe-build"));
        cut.Find("#tpe-build").Change(cut.FindAll("#tpe-build option")[1].GetAttribute("value"));

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("Nightly doesn't compile test apps");
            cut.Find(".page-head .btn--primary").HasAttribute("disabled").Should().BeTrue();
        });
    }

    [Fact]
    public async Task The_pipeline_page_shows_its_settings_and_why_there_are_no_runs_yet()
    {
        var (projectId, buildId) = await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.OeTestPipelines.Add(new OeTestPipeline
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, BuildPipelineId = buildId, Name = "CRONUS tests",
                BcVersion = TestPipelineVersion.NextMinor, RunsWhen = TestPipelineTrigger.Nightly,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        var id = await _db.NewContext().OeTestPipelines.Select(t => t.Id).SingleAsync();

        var cut = _ctx.Render<TestPipelineDetail>(p => p.Add(x => x.Id, id));

        cut.WaitForAssertion(() =>
        {
            cut.Find("h1").TextContent.Should().Be("CRONUS tests");
            cut.Markup.Should().Contain("The next minor version");
            cut.Markup.Should().Contain("Every night, on the latest successful build");
            cut.Markup.Should().Contain("No test runs yet");
        });

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Archive").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Archived"));
        (await _db.NewContext().OeTestPipelines.SingleAsync()).DisabledAt.Should().NotBeNull();
    }

    private async Task<(int ProjectId, int BuildId)> SeedAsync(bool compileTestApps = true)
    {
        await using var ctx = _db.NewContext();
        var now = DateTime.UtcNow;
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS A/S", CreatedAt = now, UpdatedAt = now,
            CreatedByUserId = OwnerUserId, Visibility = ProjectVisibility.Public,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = "Nightly",
            CompileTestApps = compileTestApps, CreatedAt = now, UpdatedAt = now,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return (project.Id, pipeline.Id);
    }
}
