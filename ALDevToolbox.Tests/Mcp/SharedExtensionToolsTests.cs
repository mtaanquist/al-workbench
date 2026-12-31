using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services.Mcp.Tools;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using ModelContextProtocol;
using static ALDevToolbox.Tests.ObjectExplorer.SharedExtensionServiceTests;

namespace ALDevToolbox.Tests.Mcp;

/// <summary>
/// #1894: the agent-facing shared extension tools. What they list is the service's
/// business (<see cref="ObjectExplorer.SharedExtensionServiceTests"/>); these pin what the
/// tools add on top: the download paths, and that a solution the caller may not see reads
/// the same as one that does not exist.
/// </summary>
public sealed class SharedExtensionToolsTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private SharedExtensionTools NewTools(AppDbContext ctx) =>
        new(new SharedExtensionService(ctx, new ProjectAccess(ctx, _db.OrgContext)));

    private async Task<Seeded> SeedAsync()
    {
        await using var ctx = _db.NewContext();
        var shared = await AddProjectAsync(ctx, "CRONUS Profiles", ProjectKind.SharedExtension);
        var appId = Guid.NewGuid().ToString();
        var (sharedBuild, sharedArtifact) = await AddBuildAsync(ctx, shared, ProjectBuildStatus.Ready, DateTime.UtcNow.AddDays(-1), (appId, "CRONUS Profiles", "1.2.0.0"));
        var customer = await AddProjectAsync(ctx, "CRONUS Customer", ProjectKind.Customer);
        var (customerBuild, _) = await AddBuildAsync(ctx, customer, ProjectBuildStatus.Ready, DateTime.UtcNow, (Guid.NewGuid().ToString(), "CRONUS Sales", "1.0.0.0"));
        await LinkAsync(ctx, customerBuild, shared, sharedBuild, sharedArtifact, appId, "1.2.0.0");
        var secret = await AddProjectAsync(ctx, "CRONUS Secret", ProjectKind.Customer, ProjectVisibility.Private);
        return new Seeded(shared, appId, sharedBuild, sharedArtifact, customer, secret);
    }

    private sealed record Seeded(int Shared, string AppId, int SharedBuild, int SharedArtifact, int Customer, int Secret);

    [Fact]
    public async Task List_shared_extensions_offers_the_newest_build_of_each()
    {
        var seeded = await SeedAsync();

        await using var ctx = _db.NewContext();
        var apps = await NewTools(ctx).ListSharedExtensionsAsync();

        var app = apps.Should().ContainSingle().Subject;
        (app.AppId, app.AppName, app.Version, app.SolutionName).Should().Be((seeded.AppId, "CRONUS Profiles", "1.2.0.0", "CRONUS Profiles"));
    }

    [Fact]
    public async Task List_shared_extension_users_names_each_solution_and_the_version_it_built_with()
    {
        var seeded = await SeedAsync();

        await using var ctx = _db.NewContext();
        var users = await NewTools(ctx).ListSharedExtensionUsersAsync(seeded.Shared);

        users.Select(u => (u.SolutionId, u.SolutionName, u.AppVersion)).Should().Equal((seeded.Customer, "CRONUS Customer", "1.2.0.0"));
    }

    [Fact]
    public async Task Get_solution_shared_symbols_hands_out_download_paths_and_one_zip_of_them_all()
    {
        var seeded = await SeedAsync();

        await using var ctx = _db.NewContext();
        var symbols = await NewTools(ctx).GetSolutionSharedSymbolsAsync(seeded.Customer);

        var package = symbols.Apps.Should().ContainSingle().Subject;
        package.Should().Be(new SharedSymbolPackage("CRONUS Profiles", "1.2.0.0", seeded.Shared, "CRONUS Profiles",
            $"/artifacts/build/{seeded.SharedBuild}/app/{seeded.SharedArtifact}"));
        symbols.DownloadAllPath.Should().Be($"/solutions/{seeded.Customer}/shared-symbols");
    }

    [Fact]
    public async Task Get_solution_shared_symbols_offers_no_zip_when_the_solution_uses_none()
    {
        var seeded = await SeedAsync();

        await using var ctx = _db.NewContext();
        var symbols = await NewTools(ctx).GetSolutionSharedSymbolsAsync(seeded.Shared);

        symbols.Apps.Should().BeEmpty();
        symbols.DownloadAllPath.Should().BeNull();
    }

    [Fact]
    public async Task A_deleted_solution_reads_as_not_found()
    {
        var seeded = await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            var row = await ctx.OeProjects.FindAsync(seeded.Customer);
            row!.DeletedAt = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var symbols = () => NewTools(read).GetSolutionSharedSymbolsAsync(seeded.Customer);

        (await symbols.Should().ThrowAsync<McpException>()).WithMessage($"Solution {seeded.Customer} was not found in this organisation.");
    }

    [Fact]
    public async Task A_Private_solution_the_caller_is_not_on_reads_the_same_as_one_that_does_not_exist()
    {
        var seeded = await SeedAsync();
        var editor = await Auth.GatewayTestKit.SeedUserAsync(_db, TestDb.DefaultOrgId, UserRole.Editor, "consultant@cronus.example");
        _db.OrgContext.CurrentUserId = editor.Id;

        await using var ctx = _db.NewContext();
        var tools = NewTools(ctx);

        var users = () => tools.ListSharedExtensionUsersAsync(seeded.Secret);
        var symbols = () => tools.GetSolutionSharedSymbolsAsync(seeded.Secret);
        var missing = () => tools.GetSolutionSharedSymbolsAsync(int.MaxValue);
        var missingUsers = () => tools.ListSharedExtensionUsersAsync(int.MaxValue);

        (await users.Should().ThrowAsync<McpException>()).WithMessage($"Solution {seeded.Secret} was not found in this organisation.");
        (await symbols.Should().ThrowAsync<McpException>()).WithMessage($"Solution {seeded.Secret} was not found in this organisation.");
        (await missing.Should().ThrowAsync<McpException>()).WithMessage($"Solution {int.MaxValue} was not found in this organisation.");
        (await missingUsers.Should().ThrowAsync<McpException>()).WithMessage($"Solution {int.MaxValue} was not found in this organisation.");
    }
}
