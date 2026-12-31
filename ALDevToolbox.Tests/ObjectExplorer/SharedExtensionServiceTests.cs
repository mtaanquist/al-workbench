using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// #1872: which shared extension apps are offered as dependencies, and who uses which,
/// read from the builds' recorded links.
/// </summary>
public sealed class SharedExtensionServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task The_newest_successful_build_of_each_shared_extension_is_offered_with_its_publisher()
    {
        await using var ctx = _db.NewContext();
        var shared = await AddProjectAsync(ctx, "CRONUS Profiles", ProjectKind.SharedExtension);
        var appId = Guid.NewGuid().ToString();
        await AddBuildAsync(ctx, shared, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-2), (appId, "CRONUS Profiles", "1.0.0.0"));
        await AddBuildAsync(ctx, shared, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-1), (appId, "CRONUS Profiles", "1.2.0.0"));
        // A newer build that failed is not what a customer's build would take.
        await AddBuildAsync(ctx, shared, ProjectBuildStatus.Failed, DateTime.UtcNow, (appId, "CRONUS Profiles", "1.3.0.0"));
        // A customer's build is never offered.
        var customer = await AddProjectAsync(ctx, "CRONUS Customer", ProjectKind.Customer);
        await AddBuildAsync(ctx, customer, ProjectBuildStatus.Ready, DateTime.UtcNow, (Guid.NewGuid().ToString(), "CRONUS Sales", "1.0.0.0"));

        var apps = await NewService(ctx).ListAvailableAsync();

        var app = apps.Should().ContainSingle().Subject;
        app.AppId.Should().Be(appId);
        app.AppName.Should().Be("CRONUS Profiles");
        app.Publisher.Should().Be("CRONUS A/S");
        app.Version.Should().Be("1.2.0.0");
        app.SolutionName.Should().Be("CRONUS Profiles");
    }

    [Fact]
    public async Task A_shared_extension_lists_the_solutions_whose_newest_build_used_it_and_they_list_it_back()
    {
        await using var ctx = _db.NewContext();
        var shared = await AddProjectAsync(ctx, "CRONUS Profiles", ProjectKind.SharedExtension);
        var appId = Guid.NewGuid().ToString();
        var (sharedBuild, sharedArtifact) = await AddBuildAsync(ctx, shared, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-1), (appId, "CRONUS Profiles", "1.2.0.0"));
        var user = await AddProjectAsync(ctx, "CRONUS Customer", ProjectKind.Customer);
        var (userBuild, _) = await AddBuildAsync(ctx, user, ProjectBuildStatus.Ready, DateTime.UtcNow, (Guid.NewGuid().ToString(), "CRONUS Sales", "1.0.0.0"));
        await LinkAsync(ctx, userBuild, shared, sharedBuild, sharedArtifact, appId, "1.2.0.0");
        // A solution that used it only in an older build no longer does.
        var former = await AddProjectAsync(ctx, "CRONUS Former", ProjectKind.Customer);
        var (oldBuild, _) = await AddBuildAsync(ctx, former, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-3), (Guid.NewGuid().ToString(), "CRONUS Old", "1.0.0.0"));
        await LinkAsync(ctx, oldBuild, shared, sharedBuild, sharedArtifact, appId, "1.2.0.0");
        await AddBuildAsync(ctx, former, ProjectBuildStatus.Ready, DateTime.UtcNow, (Guid.NewGuid().ToString(), "CRONUS Old", "1.1.0.0"));

        var usedBy = await NewService(ctx).ListUsedByAsync(shared);
        var uses = await NewService(ctx).ListUsesAsync(user);

        usedBy.Select(u => (u.SolutionName, u.AppVersion)).Should().Equal(("CRONUS Customer", "1.2.0.0"));
        uses.Select(u => (u.SolutionId, u.AppName, u.AppVersion)).Should().Equal((shared, "CRONUS Profiles", "1.2.0.0"));
        (await NewService(ctx).ListUsesAsync(former)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_app_taken_from_another_customer_is_not_listed_as_a_shared_extension()
    {
        await using var ctx = _db.NewContext();
        var other = await AddProjectAsync(ctx, "CRONUS Other Customer", ProjectKind.Customer);
        var appId = Guid.NewGuid().ToString();
        var (otherBuild, otherArtifact) = await AddBuildAsync(ctx, other, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-1), (appId, "CRONUS Profiles", "1.0.0.0"));
        var user = await AddProjectAsync(ctx, "CRONUS Customer", ProjectKind.Customer);
        var (userBuild, _) = await AddBuildAsync(ctx, user, ProjectBuildStatus.Ready, DateTime.UtcNow, (Guid.NewGuid().ToString(), "CRONUS Sales", "1.0.0.0"));
        await LinkAsync(ctx, userBuild, other, otherBuild, otherArtifact, appId, "1.0.0.0");

        (await NewService(ctx).ListUsesAsync(user)).Should().BeEmpty();
    }

    [Fact]
    public async Task Download_symbols_hands_out_the_packages_the_newest_build_used_and_nothing_else()
    {
        await using var ctx = _db.NewContext();
        var shared = await AddProjectAsync(ctx, "CRONUS Profiles", ProjectKind.SharedExtension);
        var appId = Guid.NewGuid().ToString();
        var (sharedBuild, sharedArtifact) = await AddBuildAsync(ctx, shared, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-1), (appId, "CRONUS Profiles", "1.2.0.0"));
        var user = await AddProjectAsync(ctx, "CRONUS Customer", ProjectKind.Customer);
        var (userBuild, userArtifact) = await AddBuildAsync(ctx, user, ProjectBuildStatus.Ready, DateTime.UtcNow, (Guid.NewGuid().ToString(), "CRONUS Sales", "1.0.0.0"));
        await LinkAsync(ctx, userBuild, shared, sharedBuild, sharedArtifact, appId, "1.2.0.0");
        var service = NewService(ctx);

        var packages = await service.ListSymbolPackagesAsync(user);
        var file = await service.GetSymbolPackageAsync(user, sharedArtifact);

        packages.Should().ContainSingle().Which.SourceArtifactId.Should().Be(sharedArtifact);
        file.Should().NotBeNull();
        file!.Value.FileName.Should().Be("CRONUS Profiles_1.2.0.0.app");
        (await service.GetSymbolPackageAsync(user, userArtifact)).Should().BeNull("only the shared extensions' packages are handed out here");
    }

    [Fact]
    public async Task Used_by_leaves_out_a_Private_solution_the_caller_has_no_grant_on()
    {
        var editor = await Auth.GatewayTestKit.SeedUserAsync(_db, TestDb.DefaultOrgId, UserRole.Editor, "consultant@cronus.example");
        await using var ctx = _db.NewContext();
        var shared = await AddProjectAsync(ctx, "CRONUS Profiles", ProjectKind.SharedExtension);
        var appId = Guid.NewGuid().ToString();
        var (sharedBuild, sharedArtifact) = await AddBuildAsync(ctx, shared, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-1), (appId, "CRONUS Profiles", "1.2.0.0"));
        var open = await AddProjectAsync(ctx, "CRONUS Open", ProjectKind.Customer);
        var (openBuild, _) = await AddBuildAsync(ctx, open, ProjectBuildStatus.Ready, DateTime.UtcNow, (Guid.NewGuid().ToString(), "CRONUS Sales", "1.0.0.0"));
        await LinkAsync(ctx, openBuild, shared, sharedBuild, sharedArtifact, appId, "1.2.0.0");
        var secret = await AddProjectAsync(ctx, "CRONUS Secret", ProjectKind.Customer, ProjectVisibility.Private);
        var (secretBuild, _) = await AddBuildAsync(ctx, secret, ProjectBuildStatus.Ready, DateTime.UtcNow, (Guid.NewGuid().ToString(), "CRONUS Hidden", "1.0.0.0"));
        await LinkAsync(ctx, secretBuild, shared, sharedBuild, sharedArtifact, appId, "1.2.0.0");
        _db.OrgContext.CurrentUserId = editor.Id;

        await using var asEditor = _db.NewContext();
        var usedBy = await NewService(asEditor).ListUsedByAsync(shared);

        usedBy.Select(u => u.SolutionName).Should().Equal(["CRONUS Open"], "a Private solution the caller is not on is not named");
    }

    private SharedExtensionService NewService(AppDbContext ctx) => new(ctx, new ProjectAccess(ctx, _db.OrgContext));

    internal static async Task<int> AddProjectAsync(AppDbContext ctx, string name, ProjectKind kind,
        ProjectVisibility visibility = ProjectVisibility.Public)
    {
        var now = DateTime.UtcNow;
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId, Name = name, Kind = kind, Visibility = visibility, CreatedAt = now, UpdatedAt = now,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        return project.Id;
    }

    internal static async Task<(int BuildId, int ArtifactId)> AddBuildAsync(AppDbContext ctx, int projectId, string status, DateTime startedAt,
        (string Id, string Name, string Version) app)
    {
        var pipeline = new OePipeline { OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, Name = "Build " + Guid.NewGuid().ToString("N"), CreatedAt = startedAt, UpdatedAt = startedAt };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        var build = new OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, PipelineId = pipeline.Id, Status = status, StartedAt = startedAt,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        var bytes = SyntheticApp.Build(app.Id, app.Name, "CRONUS A/S", app.Version);
        var artifact = new OeProjectBuildArtifact
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = build.Id, FileName = $"{app.Name}_{app.Version}.app",
            AppId = app.Id, AppName = app.Name, AppVersion = app.Version, SizeBytes = bytes.Length, Content = bytes, CreatedAt = startedAt,
        };
        ctx.OeProjectBuildArtifacts.Add(artifact);
        await ctx.SaveChangesAsync();
        return (build.Id, artifact.Id);
    }

    internal static async Task LinkAsync(AppDbContext ctx, int buildId, int sourceProjectId, int sourceBuildId, int sourceArtifactId, string appId, string version)
    {
        ctx.OeProjectBuildDependencies.Add(new OeProjectBuildDependency
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = buildId, AppId = appId, AppName = "CRONUS Profiles", AppVersion = version,
            SourceArtifactId = sourceArtifactId, SourceProjectId = sourceProjectId, SourceBuildId = sourceBuildId, CreatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }
}
