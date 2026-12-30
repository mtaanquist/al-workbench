using System.Diagnostics;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Account;
using ALDevToolbox.Services.Migration;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static ALDevToolbox.Tests.Migration.MigrationTestFiles;

namespace ALDevToolbox.Tests.Migration;

/// <summary>
/// A Migrate repositories preview run end to end against real git and local
/// repositories (#1699): each repository's default branch is cloned without any
/// .alpackages folder, the commit read is recorded, an empty repository or a
/// default branch that is gone is reported rather than failing the run, and the
/// clones are removed afterwards.
/// </summary>
public sealed class RepositoryMigrationPreviewerTests : IDisposable
{
    private const string BaseId = "11111111-1111-1111-1111-111111111111";

    private readonly TestDb _db = new();
    private readonly MigrationTempDir _temp = new();
    private readonly RepositoryMigrationQueue _queue = new(TimeProvider.System);

    public void Dispose()
    {
        _temp.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task Clones_each_default_branch_without_alpackages_and_reports_what_cannot_be_read()
    {
        if (!GitAvailable()) return;
        var userId = await SeedUserWithTokenAsync();

        var withMain = _temp.Sub("origin-base");
        WriteApp(withMain, BaseId, "CRONUS Base");
        WriteFile(Path.Combine(withMain, "src", "Codeunit.al"), "codeunit 50100 X { }");
        WriteFile(Path.Combine(withMain, ".alpackages", "Microsoft_Base Application.app"), "big binary");
        WriteFile(Path.Combine(withMain, "Test", ".alpackages", "Microsoft_Test.app"), "big binary");
        WriteFile(Path.Combine(withMain, "Test", "TestCodeunit.al"), "codeunit 50200 T { }");
        var commit = CommitAll(withMain, "main");

        // Made before Azure DevOps switched to main: its default branch is master.
        var withMaster = _temp.Sub("origin-old");
        WriteApp(withMaster, "22222222-2222-2222-2222-222222222222", "CRONUS Old");
        var masterCommit = CommitAll(withMaster, "master");

        // Azure DevOps still names main, but the branch is not there.
        var gone = _temp.Sub("origin-gone");
        WriteApp(gone, "33333333-3333-3333-3333-333333333333", "CRONUS Gone");
        CommitAll(gone, "develop");

        var job = Job(userId,
            Repo("r1", "cronus-base", withMain),
            Repo("r2", "cronus-old", withMaster, "master"),
            Repo("r3", "cronus-empty", _temp.Sub("origin-empty"), defaultBranch: null),
            Repo("r4", "cronus-gone", gone));
        _queue.TryStart(job, "cronus/Sales", "https://dev.azure.com/cronus/Sales", out _).Should().NotBeNull();
        var workRoot = _temp.Sub("work");
        var checkedOut = new List<string>();

        await using (var ctx = _db.NewContext())
        {
            var previewer = NewPreviewer(ctx);
            previewer.WorkRoot = workRoot;
            previewer.Cloned = dir => checkedOut.AddRange(Directory
                .EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
                .Where(f => !f.StartsWith(".git/", StringComparison.Ordinal)));
            using (AmbientOrganizationScope.Enter(job.Identity))
            {
                await previewer.RunAsync(job, CancellationToken.None);
            }
        }

        var preview = _queue.Get(job.Id, TestDb.DefaultOrgId, userId)!;
        preview.Status.Should().Be(MigrationPreviewStatus.Done);
        preview.Repositories.Should().BeEquivalentTo(new[]
        {
            new { Name = "cronus-base", Status = MigrationRepositoryStatus.Cloned, Commit = (string?)commit },
            new { Name = "cronus-old", Status = MigrationRepositoryStatus.Cloned, Commit = (string?)masterCommit },
            new { Name = "cronus-empty", Status = MigrationRepositoryStatus.Failed, Commit = (string?)null },
            new { Name = "cronus-gone", Status = MigrationRepositoryStatus.Failed, Commit = (string?)null },
        }, o => o.ExcludingMissingMembers());
        preview.Repositories[2].Message.Should().Contain("empty");
        preview.Repositories[3].Message.Should().Contain("default branch, main, is gone");

        checkedOut.Should().BeEquivalentTo("app.json", "src/Codeunit.al", "Test/TestCodeunit.al", "app.json");

        var analysis = preview.Analysis!;
        analysis.Extensions.Select(e => e.Folder).Should().BeEquivalentTo("cronus-base", "cronus-old");
        analysis.Findings.Where(f => f.Severity == MigrationFindingSeverity.Blocking).Select(f => f.RepositoryName)
            .Should().BeEquivalentTo("cronus-empty", "cronus-gone");
        analysis.CanMigrate.Should().BeFalse();

        Directory.EnumerateFileSystemEntries(workRoot).Should().BeEmpty("the clones are removed when the preview ends");
    }

    [Fact]
    public async Task Builds_the_templated_workspace_once_the_sources_can_move()
    {
        if (!GitAvailable()) return;
        var userId = await SeedUserWithTokenAsync();
        await MigrationTestServices.SeedTemplateAsync(_db);
        var origin = _temp.Sub("origin-base");
        WriteApp(origin, BaseId, "CRONUS Base");
        WriteFile(Path.Combine(origin, "README.md"), "# Old");
        CommitAll(origin, "main");

        var job = Job(userId, Repo("r1", "cronus-base", origin));
        _queue.TryStart(job, "cronus/Sales", "https://dev.azure.com/cronus/Sales", out _).Should().NotBeNull();
        var workRoot = _temp.Sub("work");
        await using (var ctx = _db.NewContext())
        {
            var previewer = NewPreviewer(ctx);
            previewer.WorkRoot = workRoot;
            using (AmbientOrganizationScope.Enter(job.Identity))
            {
                await previewer.RunAsync(job, CancellationToken.None);
            }
        }

        var preview = _queue.Get(job.Id, TestDb.DefaultOrgId, userId)!;
        preview.Status.Should().Be(MigrationPreviewStatus.Done);
        preview.CanMigrate.Should().BeTrue();
        preview.Workspace!.AppJson.Select(a => a.Folder).Should().Equal("cronus-base");
        preview.Workspace.RootFiles.Should().Contain("README.md");
        preview.Target!.Template.Should().NotBeNull("the run lays out the template as previewed, not as it is by then");
        preview.Target.Template!.Files.Keys.Should().Contain("README.md");
        Directory.EnumerateFileSystemEntries(workRoot).Should().BeEmpty("the built workspace is removed with the clones");
    }

    [Fact]
    public async Task A_repository_without_extensions_is_kept_out_of_the_templated_workspace_and_offered_on_its_own()
    {
        if (!GitAvailable()) return;
        var userId = await SeedUserWithTokenAsync();
        await MigrationTestServices.SeedTemplateAsync(_db);
        var app = _temp.Sub("origin-base");
        WriteApp(app, BaseId, "CRONUS Base");
        CommitAll(app, "main");
        var service = _temp.Sub("origin-sync");
        WriteFile(Path.Combine(service, "src", "Worker.cs"), "class Worker { }");
        WriteFile(Path.Combine(service, "azure-pipelines.yml"), "trigger: none");
        CommitAll(service, "main");

        var job = Job(userId, Repo("r1", "cronus-base", app), Repo("r2", "RidderSync", service));
        _queue.TryStart(job, "cronus/Sales", "https://dev.azure.com/cronus/Sales", out _).Should().NotBeNull();
        await using (var ctx = _db.NewContext())
        {
            var previewer = NewPreviewer(ctx);
            previewer.WorkRoot = _temp.Sub("work-sync");
            using (AmbientOrganizationScope.Enter(job.Identity))
            {
                await previewer.RunAsync(job, CancellationToken.None);
            }
        }

        var preview = _queue.Get(job.Id, TestDb.DefaultOrgId, userId)!;
        preview.CanMigrate.Should().BeTrue();
        preview.CompanionRepositories.Should().ContainSingle().Which.Should().BeEquivalentTo(new { RepositoryId = "r2", RepositoryName = "RidderSync", FileCount = 2 });
        preview.CompanionRepositories[0].LeftBehind.Select(l => l.Path).Should().Equal("azure-pipelines.yml");
        preview.Workspace!.LeftBehind.Should().NotContain(l => l.RepositoryName == "RidderSync", "it is not part of the templated repository");
    }

    [Fact]
    public async Task A_migration_stops_before_creating_anything_when_the_default_branch_moved_since_the_preview()
    {
        if (!GitAvailable()) return;
        var userId = await SeedUserWithTokenAsync();
        await MigrationTestServices.SeedTemplateAsync(_db);
        var origin = _temp.Sub("origin-moved");
        WriteApp(origin, BaseId, "CRONUS Base");
        CommitAll(origin, "main");

        var job = Job(userId, Repo("r1", "cronus-base", origin)) with
        {
            Create = new MigrationCreateRequest("cronus-as", true, false, null,
                new Dictionary<string, string> { ["r1"] = "0000000000000000000000000000000000000000" }),
        };
        _queue.TryStart(job, "cronus/Sales", "https://dev.azure.com/cronus/Sales", out _).Should().NotBeNull();
        await using (var ctx = _db.NewContext())
        {
            var previewer = NewPreviewer(ctx);
            previewer.WorkRoot = _temp.Sub("work-moved");
            using (AmbientOrganizationScope.Enter(job.Identity))
            {
                await previewer.RunAsync(job, CancellationToken.None);
            }
        }

        var run = _queue.Get(job.Id, TestDb.DefaultOrgId, userId)!;
        run.IsMigration.Should().BeTrue();
        run.Status.Should().Be(MigrationPreviewStatus.Failed);
        run.Error.Should().Contain("The default branch has changed in cronus-base").And.Contain("Nothing was created");
        run.Outcome.Should().BeNull();

        await using var check = _db.NewContext();
        var row = await check.RepositoryMigrations.AsNoTracking().SingleAsync();
        row.Succeeded.Should().BeFalse("a run that stopped is still listed under Earlier migrations");
        row.RepositoryFullName.Should().BeNull();
        row.Message.Should().Contain("default branch has changed");
    }

    [Fact]
    public async Task A_dependency_on_a_built_shared_extension_is_not_reported_as_missing()
    {
        if (!GitAvailable()) return;
        var userId = await SeedUserWithTokenAsync();
        await MigrationTestServices.SeedTemplateAsync(_db);
        var origin = _temp.Sub("origin-payroll");
        WriteApp(origin, "22222222-2222-2222-2222-222222222222", "CRONUS Payroll", dependencies:
        [
            (BaseId, "CRONUS Base", "CRONUS"),
            ("33333333-3333-3333-3333-333333333333", "CRONUS Unbuilt", "CRONUS"),
        ]);
        CommitAll(origin, "main");

        await using (var ctx = _db.NewContext())
        {
            // CRONUS Base was migrated earlier as a shared extension and has a build.
            var now = DateTime.UtcNow;
            var shared = new OeProject { OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS Base", Kind = ProjectKind.SharedExtension, CreatedAt = now, UpdatedAt = now };
            ctx.OeProjects.Add(shared);
            await ctx.SaveChangesAsync();
            var pipeline = new OePipeline { OrganizationId = TestDb.DefaultOrgId, ProjectId = shared.Id, Name = "main", CreatedAt = now, UpdatedAt = now };
            ctx.OePipelines.Add(pipeline);
            await ctx.SaveChangesAsync();
            var build = new OeProjectBuild { OrganizationId = TestDb.DefaultOrgId, ProjectId = shared.Id, PipelineId = pipeline.Id, Status = ProjectBuildStatus.Ready, StartedAt = now };
            ctx.OeProjectBuilds.Add(build);
            await ctx.SaveChangesAsync();
            var bytes = ALDevToolbox.Tests.ObjectExplorer.SyntheticApp.Build(BaseId, "CRONUS Base", "CRONUS", "1.0.0.0");
            ctx.OeProjectBuildArtifacts.Add(new OeProjectBuildArtifact
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = build.Id, FileName = "CRONUS Base_1.0.0.0.app",
                AppId = BaseId, AppName = "CRONUS Base", AppVersion = "1.0.0.0", SizeBytes = bytes.Length, Content = bytes, CreatedAt = now,
            });
            await ctx.SaveChangesAsync();
        }

        var job = Job(userId, Repo("r1", "cronus-payroll", origin));
        _queue.TryStart(job, "cronus/Sales", "https://dev.azure.com/cronus/Sales", out _).Should().NotBeNull();
        await using (var ctx = _db.NewContext())
        {
            var previewer = NewPreviewer(ctx);
            previewer.WorkRoot = _temp.Sub("work");
            using (AmbientOrganizationScope.Enter(job.Identity))
            {
                await previewer.RunAsync(job, CancellationToken.None);
            }
        }

        var preview = _queue.Get(job.Id, TestDb.DefaultOrgId, userId)!;
        preview.Error.Should().BeNull();
        var findings = preview.Analysis!.Findings;
        findings.Should().ContainSingle(f => f.Message.Contains("depends on")).Which.Message.Should().Contain("CRONUS Unbuilt");
    }

    [Fact]
    public async Task A_missing_token_fails_the_preview_with_where_to_add_one()
    {
        var userId = await SeedUserAsync();
        var job = Job(userId, Repo("r1", "cronus-base", _temp.Sub("unused")));
        _queue.TryStart(job, "cronus/Sales", "https://dev.azure.com/cronus/Sales", out _);

        await using (var ctx = _db.NewContext())
        {
            using (AmbientOrganizationScope.Enter(job.Identity))
            {
                await NewPreviewer(ctx).RunAsync(job, CancellationToken.None);
            }
        }

        var preview = _queue.Get(job.Id, TestDb.DefaultOrgId, userId)!;
        preview.Status.Should().Be(MigrationPreviewStatus.Failed);
        preview.Error.Should().Contain("Account → Repository access");
    }

    private RepositoryMigrationPreviewer NewPreviewer(AppDbContext ctx) => new(
        ctx,
        new ProcessRunner(),
        new UserRepositoryTokenService(ctx, _db.OrgContext, NullLogger<UserRepositoryTokenService>.Instance, _db.DataProtectionProvider),
        _queue,
        MigrationTestServices.NewBuilder(_db, ctx),
        _db.NewRepositoryMigrationPublisher(ctx),
        TimeProvider.System,
        NullLogger<RepositoryMigrationPreviewer>.Instance);

    private static MigrationPreviewJob Job(int userId, params AzureDevOpsRepository[] repositories) => new(
        Guid.NewGuid(),
        new AmbientOrganizationScope.OrganizationIdentity(TestDb.DefaultOrgId, userId, false, false),
        new AzureDevOpsProject("cronus", "Sales"),
        repositories,
        MigrationTestServices.Target());

    private static AzureDevOpsRepository Repo(string id, string name, string originDir, string? defaultBranch = "main") =>
        new(id, name, new Uri(originDir).AbsoluteUri, "https://dev.azure.com/cronus/Sales/_git/" + name, defaultBranch, 1, false);

    private static string CommitAll(string dir, string branch)
    {
        Git(dir, "init", "--quiet", "--initial-branch", branch);
        // A blobless clone of a local repository needs the server side to allow filters.
        Git(dir, "config", "uploadpack.allowFilter", "true");
        Git(dir, "add", "-A");
        Git(dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "--quiet", "-m", "initial");
        return Git(dir, "rev-parse", "HEAD").Trim();
    }

    private static string Git(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = workDir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }

    private static bool GitAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("git", "--version") { RedirectStandardOutput = true, RedirectStandardError = true });
            p!.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private async Task<int> SeedUserAsync()
    {
        await using var ctx = _db.NewContext();
        var user = new User
        {
            OrganizationId = TestDb.DefaultOrgId,
            Email = $"u{Guid.NewGuid():N}@example.test",
            PasswordHash = "x",
            DisplayName = "Admin",
            Role = UserRole.Admin,
            CreatedAt = DateTime.UtcNow,
        };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        _db.OrgContext.CurrentUserId = user.Id;
        return user.Id;
    }

    private async Task<int> SeedUserWithTokenAsync()
    {
        var id = await SeedUserAsync();
        await using var ctx = _db.NewContext();
        await new UserRepositoryTokenService(ctx, _db.OrgContext, NullLogger<UserRepositoryTokenService>.Instance, _db.DataProtectionProvider)
            .SaveTokenAsync(RepositoryProvider.AzureDevOps, "ado-pat", clear: false);
        return id;
    }
}
