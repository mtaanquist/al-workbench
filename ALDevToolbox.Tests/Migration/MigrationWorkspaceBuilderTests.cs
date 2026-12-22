using System.Diagnostics;
using System.Text.Json.Nodes;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services.Generation;
using ALDevToolbox.Services.Migration;
using ALDevToolbox.Tests.Builders;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using static ALDevToolbox.Tests.Migration.MigrationTestFiles;

namespace ALDevToolbox.Tests.Migration;

/// <summary>
/// The workspace a migration builds (#1700): the template's files at the root,
/// each source extension in its own folder with its app.json rebuilt on the
/// template's, the workspace files pointed at those folders, and everything
/// outside the extensions or ignored by the template's .gitignore left behind
/// and listed.
/// </summary>
public sealed class MigrationWorkspaceBuilderTests : IDisposable
{
    private const string BaseId = "11111111-1111-1111-1111-111111111111";
    private const string SalesId = "22222222-2222-2222-2222-222222222222";
    private const string SalesTestId = "33333333-3333-3333-3333-333333333333";

    private readonly TestDb _db = new();
    private readonly MigrationTempDir _temp = new();

    public void Dispose()
    {
        _temp.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task Builds_the_template_around_the_moved_extensions_and_lists_what_stays_behind()
    {
        if (!GitAvailable()) return;
        await MigrationTestServices.SeedTemplateAsync(_db);

        // A single-extension repository: the extension is the repository.
        var single = _temp.Sub("cronus-base");
        WriteApp(single, BaseId, "CRONUS Base");
        WriteFile(Path.Combine(single, "src", "Base.Codeunit.al"), "codeunit 50100 Base { }");
        WriteFile(Path.Combine(single, "azure-pipelines.yml"), "trigger: none");
        WriteFile(Path.Combine(single, ".vscode", "settings.json"), "{}");
        WriteFile(Path.Combine(single, "build", "CRONUS_CRONUS Base_1.0.0.0.app"), "compiled");
        WriteFile(Path.Combine(single, "Translations", "CRONUS Base.g.xlf"), "<xliff/>");

        // A workspace repository with an app and its test app nested inside it.
        var mono = _temp.Sub("cronus-sales");
        WriteApp(Path.Combine(mono, "Sales"), SalesId, "CRONUS Sales", dependencies: (BaseId, "CRONUS Base", "CRONUS"));
        WriteFile(Path.Combine(mono, "Sales", "src", "Sales.Codeunit.al"), "codeunit 50200 Sales { }");
        WriteApp(Path.Combine(mono, "Sales", "Test"), SalesTestId, "CRONUS Sales Test");
        WriteFile(Path.Combine(mono, "Sales", "Test", "SalesTest.Codeunit.al"), "codeunit 50300 SalesTest { }");
        WriteFile(Path.Combine(mono, "README.md"), "# Old readme");
        WriteFile(Path.Combine(mono, "scripts", "build.ps1"), "Write-Host");
        WriteFile(Path.Combine(mono, "scripts", "deploy.ps1"), "Write-Host");
        WriteFile(Path.Combine(mono, "cronus.code-workspace"), "{}");

        var sources = new[]
        {
            new ClonedSource("cronus-base", single, "https://dev.azure.com/cronus/Sales/_git/cronus-base"),
            new ClonedSource("cronus-sales", mono, "https://dev.azure.com/cronus/Sales/_git/cronus-sales"),
        };
        var analysis = MigrationSourceAnalyzer.Analyze(sources);
        analysis.CanMigrate.Should().BeTrue();
        var destination = Path.Combine(_temp.Path, "out");

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target(), sources, analysis,
                new Dictionary<string, string> { ["cronus-base"] = "abc1234", ["cronus-sales"] = "def5678" },
                destination, new AzureDevOpsProject("cronus", "Sales"), CancellationToken.None);
        }

        Files(destination).Should().BeEquivalentTo(
            ".gitignore",
            "ARCHIVE.md",
            "README.md",
            ".assets/rulesets/Company.ruleset.json",
            "CRONUSAS.code-workspace",
            "workspace.aldt.toml",
            "cronus-base/app.json",
            "cronus-base/.vscode/settings.json",
            "cronus-base/src/Base.Codeunit.al",
            "cronus-base/Translations/CRONUS Base.g.xlf",
            "Sales/app.json",
            "Sales/src/Sales.Codeunit.al",
            "Test/app.json",
            "Test/SalesTest.Codeunit.al");
        workspace.FileCount.Should().Be(14);
        workspace.CanMigrate.Should().BeTrue();
        workspace.TemplateFolders.Should().BeEmpty("the template's own Core is only added when asked for");
        workspace.RootFiles.Should().Contain([".gitignore", "README.md", "CRONUSAS.code-workspace", "workspace.aldt.toml"]);
        File.ReadAllText(Path.Combine(destination, "README.md")).Should().NotContain("Old readme");
        workspace.RootFiles.Should().Contain(MigrationWorkspaceBuilder.ArchiveFile);
        File.ReadAllText(Path.Combine(destination, MigrationWorkspaceBuilder.ArchiveFile)).Should()
            .Contain("[cronus/Sales](https://dev.azure.com/cronus/Sales)")
            .And.Contain("| [cronus-base](https://dev.azure.com/cronus/Sales/_git/cronus-base) | [abc1234](https://dev.azure.com/cronus/Sales/_git/cronus-base/commit/abc1234) |")
            .And.Contain("[cronus-sales](https://dev.azure.com/cronus/Sales/_git/cronus-sales)");

        workspace.LeftBehind.Select(l => (l.RepositoryName, l.Path, l.Reason, l.FileCount)).Should().BeEquivalentTo(new[]
        {
            ("cronus-base", "azure-pipelines.yml", MigrationLeftBehindReason.NotInExtension, 1),
            ("cronus-base", "build/", MigrationLeftBehindReason.IgnoredByGitignore, 1),
            ("cronus-sales", "README.md", MigrationLeftBehindReason.ReplacedByTemplate, 1),
            ("cronus-sales", "cronus.code-workspace", MigrationLeftBehindReason.ReplacedByTemplate, 1),
            ("cronus-sales", "scripts/", MigrationLeftBehindReason.NotInExtension, 2),
        });

        var sales = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "Sales", "app.json")))!;
        sales["id"]!.GetValue<string>().Should().Be(SalesId);
        sales["dependencies"]![0]!["id"]!.GetValue<string>().Should().Be(BaseId);
        sales["application"]!.GetValue<string>().Should().Be("24.0.0.0", "the template's application is filled in");
        workspace.AppJson.Select(a => a.Folder).Should().Equal("cronus-base", "Sales", "Test");
        workspace.AppJson.Single(a => a.Folder == "Sales").Changes.Should().Contain(c => c.Property == "application" && c.Before == null);

        var codeWorkspace = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "CRONUSAS.code-workspace")))!;
        codeWorkspace["folders"]!.AsArray().Select(f => f!["path"]!.GetValue<string>())
            .Should().Equal("cronus-base", "Sales", "Test", ".");
        codeWorkspace["settings"]!["files.exclude"]!.AsObject().Select(p => p.Key)
            .Should().Contain(["cronus-base", "Sales", "Test"]).And.NotContain("Core");

        await using (var ctx = _db.NewContext())
        {
            var config = await new WorkspaceConfigService(ctx).ParseAsync(File.ReadAllText(Path.Combine(destination, "workspace.aldt.toml")));
            config.Extensions.Select(e => (e.Kind, e.Folder, e.Id.ToString(), e.SourceRepository, e.SourceCommit)).Should().Equal(
                (WorkspaceExtensionIdentity.MigratedKind, "cronus-base", BaseId, "cronus-base", "abc1234"),
                (WorkspaceExtensionIdentity.MigratedKind, "Sales", SalesId, "cronus-sales/Sales", "def5678"),
                (WorkspaceExtensionIdentity.MigratedKind, "Test", SalesTestId, "cronus-sales/Sales/Test", "def5678"));
            config.Workspace!.WorkspaceName.Should().Be("CRONUS A/S");
        }
    }

    [Fact]
    public async Task A_logo_left_behind_in_the_old_repository_is_replaced_by_the_workspaces_own()
    {
        if (!GitAvailable()) return;
        await MigrationTestServices.SeedTemplateAsync(_db);
        await using (var ctx = _db.NewContext())
        {
            var settings = await ctx.OrganizationSettings.FirstOrDefaultAsync(s => s.OrganizationId == TestDb.DefaultOrgId);
            if (settings is null)
            {
                settings = new OrganizationSettings { OrganizationId = TestDb.DefaultOrgId, UpdatedAt = DateTime.UtcNow };
                ctx.OrganizationSettings.Add(settings);
            }
            settings.DefaultLogo = "../assets/logo.png";
            ctx.OrganizationAssets.Add(new OrganizationAsset
            {
                OrganizationId = TestDb.DefaultOrgId,
                Kind = OrganizationAssetKind.Logo,
                ContentType = "image/png",
                Content = [0x89, 0x50],
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        // One repository keeps its logo beside the extensions, which stays behind;
        // the other keeps it inside the extension, which comes along.
        var mono = _temp.Sub("cronus-sales");
        WriteFile(Path.Combine(mono, "Sales", "app.json"),
            $$"""{ "id": "{{SalesId}}", "name": "CRONUS Sales", "publisher": "CRONUS", "version": "1.0.0.0", "logo": "../.assets/images/logo.png" }""");
        WriteFile(Path.Combine(mono, ".assets", "images", "logo.png"), "old");
        var single = _temp.Sub("cronus-base");
        WriteFile(Path.Combine(single, "app.json"),
            $$"""{ "id": "{{BaseId}}", "name": "CRONUS Base", "publisher": "CRONUS", "version": "1.0.0.0", "logo": "images/own.png" }""");
        WriteFile(Path.Combine(single, "images", "own.png"), "own");

        var sources = new[] { new ClonedSource("cronus-sales", mono, null), new ClonedSource("cronus-base", single, null) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources);
        var destination = Path.Combine(_temp.Path, "out");

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target(), sources, analysis,
                new Dictionary<string, string> { ["cronus-sales"] = "abc1234", ["cronus-base"] = "def5678" },
                destination, null, CancellationToken.None);
        }

        File.Exists(Path.Combine(destination, "assets", "logo.png")).Should().BeTrue();
        var sales = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "Sales", "app.json")))!;
        sales["logo"]!.GetValue<string>().Should().Be("../assets/logo.png", "the old repository's logo was not moved");
        File.Exists(Path.GetFullPath(Path.Combine(destination, "Sales", sales["logo"]!.GetValue<string>()))).Should().BeTrue();
        workspace.AppJson.Single(a => a.Folder == "Sales").Changes.Should().Contain(c => c.Property == "logo");

        var baseApp = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "cronus-base", "app.json")))!;
        baseApp["logo"]!.GetValue<string>().Should().Be("images/own.png", "a logo inside the extension moves with it");
    }

    /// <summary>The test template plus a required "Test" extension that depends on its Core.</summary>
    private static void WithTestApp(RuntimeTemplate template) => template.WorkspaceExtensions.Add(new WorkspaceExtension
    {
        OrganizationId = template.OrganizationId,
        Path = "Test",
        NameTemplate = "{{extension_prefix}} Test",
        Required = true,
        Ordering = 1,
        Dependencies = [new WorkspaceExtensionDependency { OrganizationId = template.OrganizationId, RefExtensionPath = TemplateBuilder.CoreExtensionPath }],
    });

    [Fact]
    public async Task A_template_extension_whose_folder_a_moved_extension_already_has_is_left_out()
    {
        await MigrationTestServices.SeedTemplateAsync(_db, WithTestApp);
        var repo = _temp.Sub("cronus-core");
        WriteApp(Path.Combine(repo, "Core"), BaseId, "CRONUS Core");
        WriteApp(Path.Combine(repo, "Sales"), SalesId, "CRONUS Sales");
        var sources = new[] { new ClonedSource("cronus-core", repo) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources);
        var destination = Path.Combine(_temp.Path, "out");

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target(addTemplateExtensions: true), sources, analysis,
                new Dictionary<string, string>(), destination, null, CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeTrue();
        workspace.TemplateFolders.Should().Equal("Test");
        workspace.Findings.Should().ContainSingle(f => f.Severity == MigrationFindingSeverity.Warning && f.Message.Contains("\"CRONUS Core\""));
        var core = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "Core", "app.json")))!;
        core["id"]!.GetValue<string>().Should().Be(BaseId);

        // The template's Test app now depends on the moved Core, not the left-out one.
        var test = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "Test", "app.json")))!;
        var dependency = test["dependencies"]!.AsArray().Single()!;
        dependency["id"]!.GetValue<string>().Should().Be(BaseId);
        dependency["name"]!.GetValue<string>().Should().Be("CRONUS Core");

        await using (var ctx = _db.NewContext())
        {
            var config = await new WorkspaceConfigService(ctx).ParseAsync(File.ReadAllText(Path.Combine(destination, "workspace.aldt.toml")));
            config.Extensions.Where(e => e.Folder.Equals("Core", StringComparison.OrdinalIgnoreCase))
                .Should().ContainSingle().Which.Kind.Should().Be(WorkspaceExtensionIdentity.MigratedKind);
            config.Extensions.Select(e => e.Folder).Should().Contain("Test");
        }
    }

    [Fact]
    public async Task A_template_extension_a_moved_extension_matches_by_name_and_publisher_is_left_out()
    {
        await MigrationTestServices.SeedTemplateAsync(_db, WithTestApp);
        WorkspaceExtensionIdentity core;
        await using (var ctx = _db.NewContext())
        {
            var template = await MigrationTestServices.NewBuilder(_db, ctx)
                .GenerateTemplateAsync(MigrationTestServices.Target().Plan, CancellationToken.None);
            core = template.Extensions.Single(e => e.Folder == TemplateBuilder.CoreExtensionPath);
        }

        // Named like the template's Core, in a folder of its own; and one with the
        // same name by another publisher, which does not count.
        var repo = _temp.Sub("cronus-legacy");
        WriteApp(Path.Combine(repo, "Legacy"), BaseId, core.Name.ToUpperInvariant(), core.Publisher);
        var sources = new[] { new ClonedSource("cronus-legacy", repo) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources);
        var destination = Path.Combine(_temp.Path, "out");

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target(addTemplateExtensions: true), sources, analysis,
                new Dictionary<string, string>(), destination, null, CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeTrue();
        workspace.TemplateFolders.Should().Equal("Test");
        Directory.Exists(Path.Combine(destination, TemplateBuilder.CoreExtensionPath)).Should().BeFalse();
        Directory.Exists(Path.Combine(destination, "Legacy")).Should().BeTrue();

        var other = _temp.Sub("other");
        WriteApp(Path.Combine(other, "Legacy"), BaseId, core.Name, "Someone Else");
        var otherSources = new[] { new ClonedSource("other", other) };
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target(addTemplateExtensions: true), otherSources, MigrationSourceAnalyzer.Analyze(otherSources),
                new Dictionary<string, string>(), Path.Combine(_temp.Path, "out2"), null, CancellationToken.None);
        }
        workspace.TemplateFolders.Should().Equal(TemplateBuilder.CoreExtensionPath, "Test");
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("archive.md")]
    public async Task A_moved_folder_named_like_a_file_at_the_templates_root_blocks_instead_of_failing(string folder)
    {
        await MigrationTestServices.SeedTemplateAsync(_db);
        var repo = _temp.Sub("cronus-core");
        WriteApp(repo, BaseId, "CRONUS Core");
        var sources = new[] { new ClonedSource("cronus-core", repo) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources, new Dictionary<string, string> { ["cronus-core"] = folder });

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target(), sources, analysis,
                new Dictionary<string, string>(), Path.Combine(_temp.Path, "out"), null, CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeFalse();
        workspace.Findings.Should().ContainSingle(f => f.Severity == MigrationFindingSeverity.Blocking && f.Message.Contains(folder));
    }

    [Fact]
    public async Task A_folder_name_typed_back_to_its_own_still_stands_in_for_the_template_extension()
    {
        await MigrationTestServices.SeedTemplateAsync(_db, WithTestApp);
        var repo = _temp.Sub("cronus-core");
        WriteApp(Path.Combine(repo, TemplateBuilder.CoreExtensionPath), SalesId, "CRONUS Sales");
        var typed = new Dictionary<string, string> { [$"cronus-core/{TemplateBuilder.CoreExtensionPath}"] = TemplateBuilder.CoreExtensionPath.ToLowerInvariant() };
        var sources = new[] { new ClonedSource("cronus-core", repo) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources, typed);

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target(addTemplateExtensions: true) with { FolderNames = typed }, sources, analysis,
                new Dictionary<string, string>(), Path.Combine(_temp.Path, "out"), null, CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeTrue();
        workspace.TemplateFolders.Should().Equal("Test");
    }

    [Fact]
    public async Task A_folder_renamed_to_a_template_extensions_folder_clashes_rather_than_replacing_it()
    {
        await MigrationTestServices.SeedTemplateAsync(_db, WithTestApp);
        var repo = _temp.Sub("cronus-sales");
        WriteApp(repo, SalesId, "CRONUS Sales");
        var renamed = new Dictionary<string, string> { ["cronus-sales"] = TemplateBuilder.CoreExtensionPath };
        var sources = new[] { new ClonedSource("cronus-sales", repo) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources, renamed);

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target(addTemplateExtensions: true) with { FolderNames = renamed }, sources, analysis,
                new Dictionary<string, string>(), Path.Combine(_temp.Path, "out"), null, CancellationToken.None);
        }

        // A typed name is a choice, not a sign that Sales is the template's Core.
        workspace.CanMigrate.Should().BeFalse();
        workspace.Findings.Should().Contain(f => f.Severity == MigrationFindingSeverity.Blocking && f.Message.Contains(TemplateBuilder.CoreExtensionPath));
    }

    [Fact]
    public async Task A_folder_name_the_templates_gitignore_ignores_blocks_instead_of_dropping_the_extension()
    {
        if (!GitAvailable()) return;
        await MigrationTestServices.SeedTemplateAsync(_db);
        var repo = _temp.Sub("cronus-base");
        WriteApp(repo, BaseId, "CRONUS Base");
        WriteFile(Path.Combine(repo, "src", "Base.Codeunit.al"), "codeunit 50100 Base { }");
        var renamed = new Dictionary<string, string> { ["cronus-base"] = "Base.app" };
        var sources = new[] { new ClonedSource("cronus-base", repo) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources, renamed);
        var destination = Path.Combine(_temp.Path, "out");

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.Target() with { FolderNames = renamed }, sources, analysis,
                new Dictionary<string, string>(), destination, null, CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeFalse();
        workspace.Findings.Should().ContainSingle(f => f.Severity == MigrationFindingSeverity.Blocking && f.Message.Contains("Base.app"));
        File.Exists(Path.Combine(destination, "Base.app", "app.json")).Should().BeTrue("nothing is deleted on the strength of the folder's own name");
    }

    private static List<string> Files(string root) => Directory
        .EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
        .ToList();

    [Fact]
    public async Task A_template_kept_from_the_preview_is_laid_out_even_after_the_template_is_deleted()
    {
        if (!GitAvailable()) return;
        await MigrationTestServices.SeedTemplateAsync(_db);
        var single = _temp.Sub("cronus-base");
        WriteApp(single, BaseId, "CRONUS Base");
        var sources = new[] { new ClonedSource("cronus-base", single, "https://dev.azure.com/cronus/Sales/_git/cronus-base") };
        var analysis = MigrationSourceAnalyzer.Analyze(sources);
        var movedOn = DateTimeOffset.UtcNow.AddDays(-40);
        var clock = new ALDevToolbox.Tests.Auth.FakeTimeProvider(movedOn);
        var commits = new Dictionary<string, string> { ["cronus-base"] = "abc1234" };

        // What a preview keeps: the template as generated then.
        MigrationTarget kept;
        await using (var ctx = _db.NewContext())
        {
            var target = MigrationTestServices.Target();
            kept = target with { Template = await MigrationTestServices.NewBuilder(_db, ctx).GenerateTemplateAsync(target.Plan, CancellationToken.None) };
        }
        await using (var ctx = _db.NewContext())
        {
            var template = await ctx.RuntimeTemplates.SingleAsync(t => t.Key == MigrationTestServices.TemplateKey);
            template.DeletedAt = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        }

        MigrationWorkspace workspace;
        var destination = Path.Combine(_temp.Path, "out");
        await using (var ctx = _db.NewContext())
        {
            var builder = MigrationTestServices.NewBuilder(_db, ctx, clock);
            var regenerate = () => builder.BuildAsync(
                MigrationTestServices.Target(), sources, analysis, commits, Path.Combine(_temp.Path, "again"), null, CancellationToken.None);
            await regenerate.Should().ThrowAsync<Exception>("without the kept template it would be generated again, and it is gone");

            workspace = await builder.BuildAsync(kept, sources, analysis, commits, destination, null, CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeTrue();
        workspace.RootFiles.Should().Contain(["README.md", "workspace.aldt.toml"]);
        File.ReadAllText(Path.Combine(destination, MigrationWorkspaceBuilder.ArchiveFile))
            .Should().Contain($"on {movedOn:yyyy-MM-dd} with AL Workbench", "the date comes from the clock");
    }

    [Fact]
    public async Task A_shared_extension_is_laid_out_at_the_repository_root_like_a_new_extension()
    {
        if (!GitAvailable()) return;
        await MigrationTestServices.SeedTemplateAsync(_db);
        var repo = _temp.Sub("sharepoint-site-connector");
        WriteApp(repo, BaseId, "SharePoint Site Connector", version: "2.3.0.0", dependencies: (SalesId, "CRONUS Sales", "CRONUS"));
        WriteFile(Path.Combine(repo, "src", "Connector.Codeunit.al"), "codeunit 50100 Connector { }");
        WriteFile(Path.Combine(repo, ".vscode", "settings.json"), "{ \"own\": true }");
        WriteFile(Path.Combine(repo, "README.md"), "# Old readme");
        WriteFile(Path.Combine(repo, "azure-pipelines.yml"), "trigger: none");
        WriteFile(Path.Combine(repo, "build", "Connector.app"), "compiled");
        var sources = new[] { new ClonedSource("sharepoint-site-connector", repo, "https://dev.azure.com/cronus/Internal/_git/sharepoint-site-connector") };
        var analysis = MigrationSourceAnalyzer.Analyze(sources);
        var destination = Path.Combine(_temp.Path, "out");

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.SharedTarget(), sources, analysis,
                new Dictionary<string, string> { ["sharepoint-site-connector"] = "abc1234" },
                destination, new AzureDevOpsProject("cronus", "Internal"), CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeTrue();
        Files(destination).Should().BeEquivalentTo(
            ".gitignore",
            "ARCHIVE.md",
            "README.md",
            ".assets/rulesets/Company.ruleset.json",
            "workspace.aldt.toml",
            "app.json",
            ".vscode/settings.json",
            "src/Connector.Codeunit.al");
        Files(destination).Should().NotContain(f => f.EndsWith(".code-workspace"), "a shared extension is one extension, not a workspace");
        File.ReadAllText(Path.Combine(destination, ".vscode", "settings.json")).Should().Contain("own", "the extension's own files win inside folders");
        File.ReadAllText(Path.Combine(destination, "README.md")).Should().NotContain("Old readme", "the template's root files win");

        var app = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "app.json")))!;
        app["id"]!.GetValue<string>().Should().Be(BaseId);
        app["name"]!.GetValue<string>().Should().Be("SharePoint Site Connector");
        app["version"]!.GetValue<string>().Should().Be("2.3.0.0");
        app["dependencies"]![0]!["id"]!.GetValue<string>().Should().Be(SalesId);
        workspace.AppJson.Should().ContainSingle().Which.Folder.Should().BeEmpty();
        workspace.RootFiles.Should().Contain(["app.json", "workspace.aldt.toml", MigrationWorkspaceBuilder.ArchiveFile]);

        workspace.LeftBehind.Select(l => (l.Path, l.Reason)).Should().BeEquivalentTo(new[]
        {
            ("README.md", MigrationLeftBehindReason.ReplacedByTemplate),
            ("azure-pipelines.yml", MigrationLeftBehindReason.NotInExtension),
            ("build/", MigrationLeftBehindReason.IgnoredByGitignore),
        });

        await using (var ctx = _db.NewContext())
        {
            var config = await new WorkspaceConfigService(ctx).ParseAsync(File.ReadAllText(Path.Combine(destination, "workspace.aldt.toml")));
            config.Extension.Should().NotBeNull("New Extension can reopen it");
            config.Extension!.ExtensionName.Should().Be("SharePoint Site Connector");
            config.Extension.Dependencies.Should().ContainSingle(d => d.DepId == SalesId);
        }
    }

    [Fact]
    public async Task A_shared_extension_in_a_subfolder_leaves_its_repository_files_behind()
    {
        if (!GitAvailable()) return;
        await MigrationTestServices.SeedTemplateAsync(_db);
        var repo = _temp.Sub("markdown-editor");
        WriteApp(Path.Combine(repo, "App"), BaseId, "Markdown Editor");
        WriteFile(Path.Combine(repo, "App", "src", "Editor.Page.al"), "page 50100 Editor { }");
        WriteFile(Path.Combine(repo, "App", "azure-pipelines.yml"), "trigger: none");
        WriteFile(Path.Combine(repo, "App", "editor.code-workspace"), "{}");
        WriteFile(Path.Combine(repo, "App", ".github", "workflows", "build.yml"), "on: push");
        var sources = new[] { new ClonedSource("markdown-editor", repo, null) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources);
        var destination = Path.Combine(_temp.Path, "out");

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.SharedTarget(), sources, analysis,
                new Dictionary<string, string>(), destination, null, CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeTrue();
        Files(destination).Should().Contain(["app.json", "src/Editor.Page.al"])
            .And.NotContain(f => f.EndsWith(".code-workspace") || f.StartsWith(".github/") || f == "azure-pipelines.yml");
        workspace.LeftBehind.Select(l => l.Path).Should().Contain(["App/azure-pipelines.yml", "App/editor.code-workspace", "App/.github/"]);

        await using (var ctx = _db.NewContext())
        {
            var config = await new WorkspaceConfigService(ctx).ParseAsync(File.ReadAllText(Path.Combine(destination, "workspace.aldt.toml")));
            config.Extension!.IdRangeFrom.Should().Be(50000, "the moved app.json's range is kept");
        }
    }

    [Fact]
    public async Task A_shared_extension_move_with_more_than_one_extension_is_blocked()
    {
        if (!GitAvailable()) return;
        await MigrationTestServices.SeedTemplateAsync(_db);
        var mono = _temp.Sub("internal");
        WriteApp(Path.Combine(mono, "Profiles"), BaseId, "Consortio Profiles");
        WriteApp(Path.Combine(mono, "Markdown"), SalesId, "Markdown Editor");
        var sources = new[] { new ClonedSource("internal", mono, null) };
        var analysis = MigrationSourceAnalyzer.Analyze(sources);

        MigrationWorkspace workspace;
        await using (var ctx = _db.NewContext())
        {
            workspace = await MigrationTestServices.NewBuilder(_db, ctx).BuildAsync(
                MigrationTestServices.SharedTarget(), sources, analysis,
                new Dictionary<string, string>(), Path.Combine(_temp.Path, "out"), null, CancellationToken.None);
        }

        workspace.CanMigrate.Should().BeFalse();
        workspace.Findings.Should().ContainSingle(f => f.Severity == MigrationFindingSeverity.Blocking && f.Message.Contains("2 extensions"));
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
}
