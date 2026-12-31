using System.IO.Compression;
using System.Text.Json;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services;
using ALDevToolbox.Tests.Builders;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ALDevToolbox.Services.Generation;
using ALDevToolbox.Services.Templates;

namespace ALDevToolbox.Tests.Generation;

/// <summary>
/// End-to-end coverage for the unified-extensions <see cref="GenerationService"/>:
/// required vs. optional extension emission, module-clone path, recursive
/// folder layout, mustache substitution (<c>{{affix}}</c> and
/// <c>{{extension_prefix}}</c>), id-range allocation, and dependency
/// resolution by stable identifier. Drives the public
/// <see cref="GenerationService.GenerateWorkspaceAsync"/> API and reads the
/// ZIP back so a private-helper refactor still has to honour the contract.
/// </summary>
public sealed class WorkspaceGenerationTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Required_extension_emits_its_folder_with_app_json_and_appsourcecop()
    {
        // AppSourceCop.json now ships only when the org has an
        // OrganizationFile at that path with Scope = EveryExtension and the
        // template opts in. Seed one before generation to keep the per-
        // extension emission covered by this test.
        await using (var ctx = _db.NewContext())
        {
            ctx.OrganizationFiles.Add(new OrganizationFile
            {
                OrganizationId = ALDevToolbox.Tests.Builders.TemplateBuilder.DefaultOrganizationId,
                Path = "AppSourceCop.json",
                Content = "{ \"mandatoryPrefix\": \"ACME\" }",
                MustacheEnabled = false,
                Scope = ALDevToolbox.Domain.ValueObjects.OrganizationFileScope.EveryExtension,
                Ordering = 2000,
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        zip.GetEntry("AcmeCustomer/Core/app.json").Should().NotBeNull();
        zip.GetEntry("AcmeCustomer/Core/AppSourceCop.json").Should().NotBeNull();
        // No fallback folder injection — what the template declares is what
        // ships, per issue #60.
        zip.GetEntry("AcmeCustomer/Core/libs/.gitkeep").Should().BeNull();
        zip.GetEntry("AcmeCustomer/Core/permissionsets/.gitkeep").Should().BeNull();
        zip.GetEntry("AcmeCustomer/Core/Translations/.gitkeep").Should().BeNull();
        // Workspace-root metadata files.
        zip.GetEntry("AcmeCustomer/AcmeCustomer.code-workspace").Should().NotBeNull();
        zip.GetEntry("AcmeCustomer/README.md").Should().NotBeNull();
        zip.GetEntry("AcmeCustomer/.gitignore").Should().NotBeNull();
    }

    [Fact]
    public async Task AppSourceCop_omitted_when_the_org_has_none()
    {
        // No OrganizationFile at path AppSourceCop.json, so there is nothing
        // to emit. The template-level AppSourceCop.Include flag is no longer
        // consulted by the generator (it's kept on the entity for the TOML
        // round-trip until the column gets dropped).
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        zip.GetEntry("AcmeCustomer/Core/AppSourceCop.json").Should().BeNull();
    }

    [Fact]
    public async Task An_org_file_the_template_did_not_opt_into_is_left_out()
    {
        // The files exist in the org but have no join row to this template,
        // which is what the opt-in rule turns on (generation-engine.md).
        await SeedTemplateAsync(TemplateBuilder.Default());
        await AddOrgFileAsync("AppSourceCop.json", "{ }", OrganizationFileScope.EveryExtension);
        await AddOrgFileAsync(".editorconfig", "root = true", OrganizationFileScope.WorkspaceRoot);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        zip.GetEntry("AcmeCustomer/Core/app.json").Should().NotBeNull("the opted-in files still ship");
        zip.GetEntry("AcmeCustomer/Core/AppSourceCop.json").Should().BeNull();
        zip.GetEntry("AcmeCustomer/.editorconfig").Should().BeNull();
    }

    [Fact]
    public async Task AppSourceCop_content_is_admin_authored_verbatim_per_extension()
    {
        // Admin-authored content lands as-is into every extension folder
        // (mustache disabled here for the simple shape; templating still
        // works for adminstrators that need {{affix}} or {{name}}).
        const string adminAuthored = """
            {
              "mandatoryPrefix": "ACME",
              "supportedCountries": ["US", "DK"]
            }
            """;
        await using (var ctx = _db.NewContext())
        {
            ctx.OrganizationFiles.Add(new OrganizationFile
            {
                OrganizationId = ALDevToolbox.Tests.Builders.TemplateBuilder.DefaultOrganizationId,
                Path = "AppSourceCop.json",
                Content = adminAuthored,
                MustacheEnabled = false,
                Scope = ALDevToolbox.Domain.ValueObjects.OrganizationFileScope.EveryExtension,
                Ordering = 2000,
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        var content = ReadEntry(zip.GetEntry("AcmeCustomer/Core/AppSourceCop.json")!);
        content.Should().Be(adminAuthored,
            "with the OrganizationFile concept the generator no longer synthesises "
            + "AppSourceCop content from a structured column — the admin owns the JSON.");
    }

    [Fact]
    public async Task A_customer_name_outside_ascii_still_gets_a_folder_and_a_workspace_file()
    {
        // The name a Danish consultant actually types. It used to be refused;
        // now it is transliterated into the folder and the .code-workspace file
        // name, and kept as typed everywhere a person reads it.
        // See .design/customer-naming.md.
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(workspaceName: "Jørgensen Møbler"));

        zip.GetEntry("JorgensenMobler/JorgensenMobler.code-workspace").Should().NotBeNull();
        zip.GetEntry("JorgensenMobler/Core/app.json").Should().NotBeNull();
        zip.Entries.Should().OnlyContain(e => !e.FullName.Contains('ø'),
            "nothing in the archive is named with a character the name was transliterated out of");
    }

    [Fact]
    public async Task Optional_extension_emits_only_when_user_selected()
    {
        var template = TemplateBuilder.Default();
        // Append an optional Hotfix extension to the template's required Core.
        template.WorkspaceExtensions.Add(new WorkspaceExtension
        {
            OrganizationId = template.OrganizationId,
            Path = "Hotfix",
            NameTemplate = "{{extension_prefix}} Hotfix",
            Required = false,
            Ordering = 1,
        });
        await SeedTemplateAsync(template);

        // Without selection: only Core ships.
        using (var zipDefault = await GenerateAsync(PlanBuilder.WorkspacePlan()))
        {
            zipDefault.GetEntry("AcmeCustomer/Core/app.json").Should().NotBeNull();
            zipDefault.GetEntry("AcmeCustomer/Hotfix/app.json").Should().BeNull();
        }

        // With selection: both ship.
        using var zipSelected = await GenerateAsync(
            PlanBuilder.WorkspacePlan(selectedExtensions: new[] { "Hotfix" }));
        zipSelected.GetEntry("AcmeCustomer/Core/app.json").Should().NotBeNull();
        zipSelected.GetEntry("AcmeCustomer/Hotfix/app.json").Should().NotBeNull();
    }

    [Fact]
    public async Task Module_selection_clones_extension_tree_into_workspace()
    {
        var template = TemplateBuilder.Default();
        var module = ModuleBuilder.Default("document-capture", "Document Capture")
            .WithExtensionFolder("src", ("IDocumentSink.al", "interface \"{{affix}} IDocumentSink\" { }"));
        await SeedTemplateAsync(template, module);

        using var zip = await GenerateAsync(
            PlanBuilder.WorkspacePlan(selectedModules: new[] { "document-capture" }));

        // Module's PascalCase ExtensionName ("DocumentCapture") is the folder
        // name (the admin slug `document-capture` is only used in URLs and as
        // a dep-ref target). Its declared file ships under that folder.
        var entry = zip.GetEntry("AcmeCustomer/DocumentCapture/src/IDocumentSink.al");
        entry.Should().NotBeNull();
        ReadEntry(entry!).Should().Contain("interface \"ACME IDocumentSink\"");

        // Module clone gets an implicit dependency on the required Core extension.
        var moduleAppJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/DocumentCapture/app.json")!));
        var deps = moduleAppJson.RootElement.GetProperty("dependencies").EnumerateArray().ToList();
        var coreId = ReadId(zip.GetEntry("AcmeCustomer/Core/app.json")!);
        deps.Should().ContainSingle(d => d.GetProperty("name").GetString() == "ACME Core")
            .Which.GetProperty("id").GetString().Should().Be(coreId);
    }

    [Fact]
    public async Task A_dependency_on_a_module_that_was_not_ticked_is_left_out()
    {
        // generation-engine.md: with the module unticked there is no app to
        // depend on, and a placeholder GUID would not compile.
        var template = TemplateBuilder.Default();
        template.WorkspaceExtensions.Single().Dependencies.Add(new WorkspaceExtensionDependency
        {
            OrganizationId = template.OrganizationId,
            RefModuleKey = "document-capture",
            Ordering = 0,
        });
        await SeedTemplateAsync(template, ModuleBuilder.Default("document-capture", "Document Capture"));

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        zip.GetEntry("AcmeCustomer/DocumentCapture/app.json").Should().BeNull();
        using var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!));
        appJson.RootElement.GetProperty("dependencies").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task A_module_copied_from_a_repository_adds_its_dependencies_and_records_where_it_came_from()
    {
        // #1415: the repository's own app.json dependencies follow the typed
        // ones, a typed entry for the same app wins, and the workspace file
        // notes the repository and commit for whoever opens it later.
        var module = ModuleBuilder.Default("document-capture", "Document Capture")
            .WithExtensionFolder("src", ("Doc.al", "codeunit 91000 \"{{affix}} Doc\" { }"));
        module.Dependencies.Add(new ModuleDependency
        {
            OrganizationId = module.OrganizationId,
            DepId = "4b915d7e-c02a-435f-85ab-649086c1e002",
            DepName = "Continia Core",
            DepPublisher = "Continia Software",
            DepVersion = "2.0.0.0",
            Ordering = 0,
        });
        module.SourceRepository = "contoso/document-capture";
        module.SourceCommitSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        module.SourceDependenciesJson = JsonSerializer.Serialize(new[]
        {
            new ModuleDependencyInput("4b915d7e-c02a-435f-85ab-649086c1e002", "Continia Core", "Continia Software", "1.0.0.0"),
            new ModuleDependencyInput("9c8a4b3e-0000-4000-8000-000000000001", "Continia Delivery Network", "Continia Software", "1.0.0.0"),
        }, ALDevToolbox.Data.PersistenceJson.Options);
        await SeedTemplateAsync(TemplateBuilder.Default(), module);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(selectedModules: new[] { "document-capture" }));

        using var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/DocumentCapture/app.json")!));
        var deps = appJson.RootElement.GetProperty("dependencies").EnumerateArray()
            .ToDictionary(d => d.GetProperty("name").GetString()!, d => d.GetProperty("version").GetString());
        deps.Should().ContainKey("ACME Core");
        deps["Continia Core"].Should().Be("2.0.0.0", "the typed dependency wins over the repository's");
        deps.Should().ContainKey("Continia Delivery Network");

        var toml = ReadEntry(zip.GetEntry($"AcmeCustomer/{WorkspaceConfigService.FileName}")!);
        toml.Should().Contain("contoso/document-capture").And.Contain(module.SourceCommitSha);
    }

    [Fact]
    public async Task Module_clone_does_not_depend_on_a_ticked_optional_extension()
    {
        // #1237: the implicit dependency is on required template extensions
        // only. A ticked optional "Test" extension must not become a
        // dependency of every module.
        var template = TemplateBuilder.Default();
        template.WorkspaceExtensions.Add(new WorkspaceExtension
        {
            OrganizationId = template.OrganizationId,
            Path = "Test",
            NameTemplate = "{{extension_prefix}} Test",
            Required = false,
            Ordering = 1,
        });
        var module = ModuleBuilder.Default("document-capture", "Document Capture");
        await SeedTemplateAsync(template, module);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(
            selectedExtensions: new[] { "Test" },
            selectedModules: new[] { "document-capture" }));

        zip.GetEntry("AcmeCustomer/Test/app.json").Should().NotBeNull();
        var moduleAppJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/DocumentCapture/app.json")!));
        moduleAppJson.RootElement.GetProperty("dependencies").EnumerateArray()
            .Select(d => d.GetProperty("name").GetString())
            .Should().Equal("ACME Core");
    }

    [Fact]
    public async Task Two_modules_with_the_same_extension_name_are_refused()
    {
        // #1240: both would be written to Banking/, and only one app.json
        // would survive extraction.
        var template = TemplateBuilder.Default();
        await SeedTemplateAsync(template,
            ModuleBuilder.Default("banking-dk", "Banking DK", extensionName: "Banking"),
            ModuleBuilder.Default("banking-no", "Banking NO", extensionName: "Banking"));

        var act = () => NewService().GenerateWorkspaceAsync(
            PlanBuilder.WorkspacePlan(selectedModules: new[] { "banking-dk", "banking-no" }));

        var ex = await act.Should().ThrowAsync<PlanValidationException>();
        ex.Which.Errors.Should().ContainKey("SelectedModuleKeys")
            .WhoseValue.Should().Contain("banking-dk").And.Contain("banking-no").And.Contain("Banking");
    }

    [Fact]
    public async Task An_unknown_module_key_is_refused_rather_than_dropped()
    {
        // #1242: the key used to be skipped while the saved settings still
        // listed it, and those settings then could not be read back.
        await SeedTemplateAsync(TemplateBuilder.Default(), ModuleBuilder.Default("banking", "Banking"));

        var act = () => NewService().GenerateWorkspaceAsync(
            PlanBuilder.WorkspacePlan(selectedModules: new[] { "banking", "bankng" }));

        var ex = await act.Should().ThrowAsync<PlanValidationException>();
        ex.Which.Errors.Should().ContainKey("SelectedModuleKeys")
            .WhoseValue.Should().Contain("'bankng'").And.NotContain("'banking'");
    }

    [Fact]
    public async Task An_unknown_extension_name_is_refused_rather_than_dropped()
    {
        // #1342: "Tests" for "Test" used to produce a workspace without the
        // test app, report success, and record the typo in the saved settings.
        var template = TemplateBuilder.Default();
        template.WorkspaceExtensions.Add(new WorkspaceExtension
        {
            OrganizationId = template.OrganizationId,
            Path = "Test",
            NameTemplate = "{{extension_prefix}} Test",
            Required = false,
            Ordering = 1,
        });
        await SeedTemplateAsync(template);

        var act = () => NewService().GenerateWorkspaceAsync(
            PlanBuilder.WorkspacePlan(selectedExtensions: new[] { "Tests" }));

        var ex = await act.Should().ThrowAsync<PlanValidationException>();
        ex.Which.Errors.Should().ContainKey("SelectedExtensionPaths")
            .WhoseValue.Should().Contain("'Tests'").And.Contain("'Test'");
    }

    [Fact]
    public async Task Naming_a_required_extension_among_the_selected_ones_is_accepted()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());

        var errors = await NewService().ValidateWorkspaceAsync(
            PlanBuilder.WorkspacePlan(selectedExtensions: new[] { "Core" }));

        errors.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_module_key_is_refused()
    {
        var deleted = ModuleBuilder.Default("payroll", "Payroll");
        deleted.DeletedAt = DateTime.UtcNow;
        await SeedTemplateAsync(TemplateBuilder.Default(), deleted);

        var errors = await NewService().ValidateWorkspaceAsync(
            PlanBuilder.WorkspacePlan(selectedModules: new[] { "payroll" }));

        errors.Should().ContainKey("SelectedModuleKeys")
            .WhoseValue.Should().Contain("'payroll'");
    }

    [Fact]
    public async Task A_module_named_like_a_template_extension_is_refused_whatever_the_case()
    {
        var template = TemplateBuilder.Default();
        await SeedTemplateAsync(template, ModuleBuilder.Default("core-addon", "Core Addon", extensionName: "CORE"));

        var errors = await NewService().ValidateWorkspaceAsync(
            PlanBuilder.WorkspacePlan(selectedModules: new[] { "core-addon" }));

        errors.Should().ContainKey("SelectedModuleKeys");
    }

    [Fact]
    public async Task Recursive_folder_tree_emits_files_at_correct_depth()
    {
        var template = TemplateBuilder.Default()
            .WithCoreFolder("src/codeunits", ("AppInstall.Codeunit.al", "codeunit 90000 \"{{affix}} App Install\" { Subtype = Install; }"));
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        var entry = zip.GetEntry("AcmeCustomer/Core/src/codeunits/AppInstall.Codeunit.al");
        entry.Should().NotBeNull();
        ReadEntry(entry!).Should().Contain("ACME App Install");
    }

    [Fact]
    public async Task Example_files_skipped_when_include_examples_is_false()
    {
        var template = TemplateBuilder.Default()
            .WithCoreFolder("src",
                ("Real.al", "codeunit Real {}"),
                ("Example.al", "codeunit Example {}"));
        // Flag the second file as an example. The builder's WithCoreFolder
        // doesn't expose IsExample; reach into the tree directly.
        var core = template.WorkspaceExtensions.Single(e => e.Path == "Core");
        var folder = core.Folders.Single(f => f.Path == "src");
        folder.Files.Single(f => f.Path == "Example.al").IsExample = true;
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(includeExamples: false));

        zip.GetEntry("AcmeCustomer/Core/src/Real.al").Should().NotBeNull();
        zip.GetEntry("AcmeCustomer/Core/src/Example.al").Should().BeNull();
    }

    [Fact]
    public async Task An_empty_leaf_folder_ships_a_gitkeep()
    {
        var template = TemplateBuilder.Default().WithCoreFolder("src/permissionsets");
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        zip.GetEntry("AcmeCustomer/Core/src/permissionsets/.gitkeep").Should().NotBeNull(
            "a ZIP carries no empty directory, so the placeholder is what keeps the folder");
        zip.GetEntry("AcmeCustomer/Core/src/.gitkeep").Should().BeNull("src is not a leaf");
    }

    [Fact]
    public async Task A_folder_left_empty_by_skipped_examples_ships_a_gitkeep()
    {
        var template = TemplateBuilder.Default()
            .WithCoreFolder("src/samples", ("Example.al", "codeunit Example {}"));
        template.WorkspaceExtensions.Single().Folders.Single().Folders.Single().Files.Single().IsExample = true;
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(includeExamples: false));

        zip.GetEntry("AcmeCustomer/Core/src/samples/Example.al").Should().BeNull();
        zip.GetEntry("AcmeCustomer/Core/src/samples/.gitkeep").Should().NotBeNull();
    }

    [Fact]
    public async Task Only_al_files_in_an_extension_folder_are_rendered()
    {
        // A .json or .xml file under an extension folder is written as
        // authored; only .al files go through the placeholder renderer.
        var template = TemplateBuilder.Default()
            .WithCoreFolder("src/codeunits",
                ("Marker.al", "// {{affix}} in {{namespace}}"),
                ("settings.json", "{ \"affix\": \"{{affix}}\" }"),
                ("Layout.xml", "<x>{{namespace}}</x>"));
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        ReadEntry(zip.GetEntry("AcmeCustomer/Core/src/codeunits/Marker.al")!)
            .Should().Be("// ACME in src.codeunits");
        ReadEntry(zip.GetEntry("AcmeCustomer/Core/src/codeunits/settings.json")!)
            .Should().Be("{ \"affix\": \"{{affix}}\" }");
        ReadEntry(zip.GetEntry("AcmeCustomer/Core/src/codeunits/Layout.xml")!)
            .Should().Be("<x>{{namespace}}</x>");
    }

    [Fact]
    public async Task Affix_type_none_substitutes_to_empty_string()
    {
        var template = TemplateBuilder.Default();
        template.Defaults.AffixType = AffixType.None;
        template.Defaults.Affix = "ignored";
        template.WorkspaceExtensions.Single().NameTemplate = "Core";
        template.WithCoreFolder("src", ("Sample.al", "codeunit \"{{affix}} Sample\" {}"));
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        var content = ReadEntry(zip.GetEntry("AcmeCustomer/Core/src/Sample.al")!);
        // AffixType.None ⇒ {{affix}} collapses to the empty string regardless
        // of the configured affix value.
        content.Should().Be("codeunit \" Sample\" {}");
    }

    [Fact]
    public async Task Extension_prefix_substitutes_into_extension_name_and_file_content()
    {
        var template = TemplateBuilder.Default()
            .WithCoreFolder("src", ("Marker.al", "// brand={{extension_prefix}}"));
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(
            PlanBuilder.WorkspacePlan(extensionPrefix: "CRO"));

        // Extension name rendered through {{extension_prefix}}.
        var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!));
        appJson.RootElement.GetProperty("name").GetString().Should().Be("CRO Core");
        // {{extension_prefix}} substitutes in file content too.
        ReadEntry(zip.GetEntry("AcmeCustomer/Core/src/Marker.al")!)
            .Should().Be("// brand=CRO");
    }

    [Fact]
    public async Task Extension_dependency_by_path_resolves_to_generated_guid()
    {
        var template = TemplateBuilder.Default();
        // Add a second required extension that depends on Core by stable path.
        var hotfix = new WorkspaceExtension
        {
            OrganizationId = template.OrganizationId,
            Path = "Hotfix",
            NameTemplate = "{{extension_prefix}} Hotfix",
            Required = true,
            Ordering = 1,
        };
        hotfix.Dependencies.Add(new WorkspaceExtensionDependency
        {
            OrganizationId = template.OrganizationId,
            RefExtensionPath = "Core",
            Ordering = 0,
        });
        template.WorkspaceExtensions.Add(hotfix);
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        var coreId = ReadId(zip.GetEntry("AcmeCustomer/Core/app.json")!);
        var hotfixAppJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Hotfix/app.json")!));
        var deps = hotfixAppJson.RootElement.GetProperty("dependencies").EnumerateArray().ToList();
        deps.Should().HaveCount(1);
        deps[0].GetProperty("id").GetString().Should().Be(coreId);
        deps[0].GetProperty("name").GetString().Should().Be("ACME Core");
    }

    [Fact]
    public async Task Literal_dependency_emits_verbatim()
    {
        var template = TemplateBuilder.Default();
        var core = template.WorkspaceExtensions.Single();
        core.Dependencies.Add(new WorkspaceExtensionDependency
        {
            OrganizationId = template.OrganizationId,
            LitId = "63ca2fa4-4f03-4f2b-a480-172fef340d3f",
            LitName = "System Application",
            LitPublisher = "Microsoft",
            LitVersion = "27.0.0.0",
            Ordering = 0,
        });
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!));
        var dep = appJson.RootElement.GetProperty("dependencies").EnumerateArray().Single();
        dep.GetProperty("id").GetString().Should().Be("63ca2fa4-4f03-4f2b-a480-172fef340d3f");
        dep.GetProperty("name").GetString().Should().Be("System Application");
        dep.GetProperty("publisher").GetString().Should().Be("Microsoft");
        dep.GetProperty("version").GetString().Should().Be("27.0.0.0");
    }

    [Fact]
    public async Task App_json_is_emitted_in_microsoft_two_space_pretty_printed_style()
    {
        // The canonical template interpolates {{dependencies_array}} and
        // {{id_ranges_array}} as compact single-line JSON; the generator
        // re-serialises the whole app.json so those land as pretty-printed,
        // 2-space-indented arrays matching Microsoft's own app.json style.
        var template = TemplateBuilder.Default();
        template.WorkspaceExtensions.Single().Dependencies.Add(new WorkspaceExtensionDependency
        {
            OrganizationId = template.OrganizationId,
            LitId = "63ca2fa4-4f03-4f2b-a480-172fef340d3f",
            LitName = "System Application",
            LitPublisher = "Microsoft",
            LitVersion = "27.0.0.0",
            Ordering = 0,
        });
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());
        var content = ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!);

        // Top-level keys indent two spaces (not the canonical template's four).
        content.Should().Contain("\n  \"id\":");
        // dependencies + idRanges are pretty-printed arrays, not the compact
        // single-line interpolation.
        content.Should().Contain(
            "\n  \"dependencies\": [\n    {\n      \"id\": \"63ca2fa4-4f03-4f2b-a480-172fef340d3f\",");
        content.Should().Contain("\n  \"idRanges\": [\n    {\n      \"from\": 90000,");
        // …and it's still valid JSON with the expected single dependency.
        JsonDocument.Parse(content).RootElement.GetProperty("dependencies")
            .EnumerateArray().Should().ContainSingle();
    }

    [Fact]
    public async Task App_json_free_text_is_not_over_escaped()
    {
        // The relaxed encoder keeps ampersands/angle brackets literal so a
        // brief like "Acme & Co" doesn't render as "Acme & Co".
        var template = TemplateBuilder.Default();
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(brief: "Acme & Co <reporting>"));
        var content = ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!);

        content.Should().Contain("\"brief\": \"Acme & Co <reporting>\"");
        content.Should().NotContain("\\u0026");
    }

    [Fact]
    public async Task App_json_stays_valid_when_the_brief_and_description_hold_quotes_and_backslashes()
    {
        // #1241: the canonical body is "brief": "{{brief}}", so an unescaped
        // quote or backslash ended the string and the file was no longer JSON.
        var template = TemplateBuilder.Default();
        await SeedTemplateAsync(template);
        const string brief = "Sync orders with \"Shopify\"";
        const string description = @"Exports land in C:\exports";

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(brief: brief) with { Description = description });
        var content = ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!);

        using var appJson = JsonDocument.Parse(content);
        appJson.RootElement.GetProperty("brief").GetString().Should().Be(brief);
        appJson.RootElement.GetProperty("description").GetString().Should().Be(description);
        appJson.RootElement.GetProperty("dependencies").ValueKind.Should().Be(JsonValueKind.Array,
            "the raw JSON fragments are still spliced in unescaped");
    }

    [Fact]
    public async Task Per_extension_id_range_override_takes_precedence_over_template_defaults()
    {
        var template = TemplateBuilder.Default();
        var core = template.WorkspaceExtensions.Single();
        core.IdRangeFrom = 70000;
        core.IdRangeTo = 70999;
        await SeedTemplateAsync(template);

        // Plan's CoreIdRange is the usual 90000..90999 but the extension
        // override should win.
        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!));
        var range = appJson.RootElement.GetProperty("idRanges")[0];
        range.GetProperty("from").GetInt32().Should().Be(70000);
        range.GetProperty("to").GetInt32().Should().Be(70999);
    }

    [Fact]
    public async Task Module_id_range_uses_size_override_and_advances_the_cursor()
    {
        var template = TemplateBuilder.Default();
        var wide = ModuleBuilder.Default("wide", "Wide", idRangeSize: 500);
        var follow = ModuleBuilder.Default("follow", "Follow");
        await SeedTemplateAsync(template, wide, follow);

        using var zip = await GenerateAsync(
            PlanBuilder.WorkspacePlan(selectedModules: new[] { "wide", "follow" }));

        // wide gets 91000..91499 (500 wide), follow gets 91500..91699 (default 200).
        // ModuleBuilder backfills ExtensionName from name ("Wide" / "Follow").
        ReadIdRange(zip, "AcmeCustomer/Wide/app.json").Should().Be((91000, 91499));
        ReadIdRange(zip, "AcmeCustomer/Follow/app.json").Should().Be((91500, 91699));
    }

    [Fact]
    public async Task Auto_allocated_extension_takes_a_module_slice()
    {
        var template = TemplateBuilder.Default();
        // First extension keeps Core's range from the plan (auto).
        // Second extension has no explicit range and no module → falls onto the
        // template's module_id_range_start cursor.
        template.WorkspaceExtensions.Add(new WorkspaceExtension
        {
            OrganizationId = template.OrganizationId,
            Path = "Auto",
            NameTemplate = "Auto",
            Required = true,
            Ordering = 1,
        });
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        ReadIdRange(zip, "AcmeCustomer/Core/app.json").Should().Be((90000, 90999));
        ReadIdRange(zip, "AcmeCustomer/Auto/app.json").Should().Be((91000, 91199));
    }

    [Fact]
    public async Task Publisher_resolves_to_org_configuration_default_over_template_default()
    {
        // {{publisher}} is documented as "Organisation publisher from the
        // configuration defaults" — the value an admin sets at
        // /admin/configuration/defaults (OrganizationSettings.DefaultPublisher),
        // not the template's own defaults_json.publisher. A populated org
        // setting wins. Regression guard for the publisher going missing from
        // generated app.json after it moved off the workspace form onto org
        // settings (the standalone flow already sourced it from there).
        var template = TemplateBuilder.Default();
        template.Defaults.Publisher = "Template Default Publisher";
        await SeedTemplateAsync(template);
        await SetOrgPublisherAsync("Acme Software A/S");

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        ReadPublisher(zip, "AcmeCustomer/Core/app.json").Should().Be("Acme Software A/S",
            "the org configuration default publisher should win over the template default");
    }

    [Fact]
    public async Task Publisher_falls_back_to_template_default_when_org_default_is_blank()
    {
        // A fresh org whose settings row carries no publisher yet still renders
        // a sensible {{publisher}} from the template default rather than an
        // empty string — the fallback the original code relied on.
        var template = TemplateBuilder.Default();
        template.Defaults.Publisher = "Template Default Publisher";
        await SeedTemplateAsync(template);
        // No OrganizationSettings row → DefaultPublisher is blank.

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        ReadPublisher(zip, "AcmeCustomer/Core/app.json").Should().Be("Template Default Publisher",
            "a blank org default should fall back to the template default publisher");
    }

    [Fact]
    public async Task Overlapping_id_ranges_surface_a_field_keyed_validation_error()
    {
        // Two extensions with explicit overlapping ranges.
        var template = TemplateBuilder.Default();
        template.WorkspaceExtensions.Single().IdRangeFrom = 70000;
        template.WorkspaceExtensions.Single().IdRangeTo = 70999;
        template.WorkspaceExtensions.Add(new WorkspaceExtension
        {
            OrganizationId = template.OrganizationId,
            Path = "Clash",
            NameTemplate = "Clash",
            Required = true,
            Ordering = 1,
            IdRangeFrom = 70500,
            IdRangeTo = 71499,
        });
        await SeedTemplateAsync(template);

        var service = NewService();
        var act = () => service.GenerateWorkspaceAsync(PlanBuilder.WorkspacePlan());

        var ex = await act.Should().ThrowAsync<PlanValidationException>();
        ex.Which.Errors.Keys.Should().Contain(k => k.Contains("IdRange"));
    }

    [Fact]
    public async Task The_folder_and_workspace_file_follow_the_organisations_folder_style()
    {
        await SetNamingAsync(folderStyle: NamingStyle.Lowercase);
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(workspaceName: "Jørgensen Møbler"));

        // Transliterated, then joined in the organisation's style. The
        // extension folders inside keep the paths the template declares (#757).
        zip.GetEntry("jorgensenmobler/Core/app.json").Should().NotBeNull();
        zip.GetEntry("jorgensenmobler/jorgensenmobler.code-workspace").Should().NotBeNull();
    }

    [Fact]
    public async Task A_fixed_organisation_prefix_beats_the_one_the_caller_passed()
    {
        await SetNamingAsync(prefixMode: ExtensionPrefixMode.Fixed, prefix: "PARTNER");
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan(extensionPrefix: "TYPED"));

        var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!));
        appJson.RootElement.GetProperty("name").GetString().Should().Be("PARTNER Core");
    }

    [Fact]
    public async Task With_no_prefix_convention_the_short_name_names_the_extensions()
    {
        await SetNamingAsync(prefixMode: ExtensionPrefixMode.Hidden);
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(
            PlanBuilder.WorkspacePlan(shortName: "JM", extensionPrefix: "TYPED"));

        var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!));
        appJson.RootElement.GetProperty("name").GetString().Should().Be("JM Core");
    }

    // ===== helpers =====

    private GenerationService NewService()
    {
        var ctx = _db.NewContext();
        var mustache = new ALDevToolbox.Services.Generation.MustacheRenderer(
            NullLogger<ALDevToolbox.Services.Generation.MustacheRenderer>.Instance);
        return new GenerationService(
            ctx,
            _db.NewOrganizationConfigService(ctx),
            new FolderTreeHydrator(ctx),
            _db.OrgContext,
            mustache,
            new ALDevToolbox.Services.Generation.WorkspaceZipBuilder(mustache, new WorkspaceConfigService(ctx)),
            NullLogger<GenerationService>.Instance);
    }

    // ===== Empty root folders =====

    [Fact]
    public async Task Declared_root_folders_ship_as_empty_directories()
    {
        var template = TemplateBuilder.Default();
        template.RootFolders.Add(new RuntimeTemplateRootFolder
        {
            OrganizationId = TemplateBuilder.DefaultOrganizationId,
            Path = ".alpackages",
            Ordering = 0,
        });
        template.RootFolders.Add(new RuntimeTemplateRootFolder
        {
            OrganizationId = TemplateBuilder.DefaultOrganizationId,
            Path = "docs/decisions",
            Ordering = 1,
        });
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        // A ZIP carries no empty directory, so the placeholder is what makes
        // the folder exist on disk and survive a git commit.
        zip.GetEntry("AcmeCustomer/.alpackages/.gitkeep").Should().NotBeNull();
        zip.GetEntry("AcmeCustomer/docs/decisions/.gitkeep").Should().NotBeNull();
    }

    [Fact]
    public async Task Root_folder_that_an_included_file_already_fills_gets_no_placeholder()
    {
        // SeedTemplateAsync opts the template into every org file the fixture
        // seeds, which includes the ruleset at .assets/rulesets/... — so
        // .assets is in the ZIP with real content and a placeholder beside it
        // would be litter.
        var template = TemplateBuilder.Default();
        template.RootFolders.Add(new RuntimeTemplateRootFolder
        {
            OrganizationId = TemplateBuilder.DefaultOrganizationId,
            Path = ".assets",
            Ordering = 0,
        });
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        zip.GetEntry("AcmeCustomer/.assets/rulesets/Company.ruleset.json").Should().NotBeNull();
        zip.GetEntry("AcmeCustomer/.assets/.gitkeep").Should().BeNull();
    }

    [Fact]
    public async Task Root_folders_get_no_code_workspace_entry_of_their_own()
    {
        // .alpackages holds no app.json and already shows under the
        // workspace-root entry, so it is not listed separately.
        var template = TemplateBuilder.Default();
        template.RootFolders.Add(new RuntimeTemplateRootFolder
        {
            OrganizationId = TemplateBuilder.DefaultOrganizationId,
            Path = ".alpackages",
            Ordering = 0,
        });
        await SeedTemplateAsync(template);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        var entry = zip.GetEntry("AcmeCustomer/AcmeCustomer.code-workspace");
        entry.Should().NotBeNull();
        using var reader = new StreamReader(entry!.Open());
        using var doc = JsonDocument.Parse(await reader.ReadToEndAsync());
        var folders = doc.RootElement.GetProperty("folders")
            .EnumerateArray()
            .Select(f => f.GetProperty("path").GetString())
            .ToList();
        folders.Should().Equal("Core", ".");
    }

    [Fact]
    public async Task Template_with_no_root_folders_generates_exactly_as_before()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan());

        zip.Entries.Should().NotContain(e => e.FullName.EndsWith("/.alpackages/.gitkeep", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Application_version_parts_substitute_into_every_extension_file()
    {
        // A per-extension org file stands in for the canonical app.json so
        // the assertion reads one value rather than parsing the whole file.
        await using (var ctx = _db.NewContext())
        {
            ctx.OrganizationFiles.Add(new OrganizationFile
            {
                OrganizationId = TemplateBuilder.DefaultOrganizationId,
                Path = "version.txt",
                Content = "{{application_version_major}}.{{application_version_minor}}.0.0",
                MustacheEnabled = true,
                Scope = OrganizationFileScope.EveryExtension,
                Ordering = 2000,
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan() with { ApplicationVersion = "28.2.0.0" });

        ReadEntry(zip.GetEntry("AcmeCustomer/Core/version.txt")!).Should().Be("28.2.0.0");
    }

    [Fact]
    public async Task Latest_application_version_resolves_before_the_version_parts_render()
    {
        await using (var ctx = _db.NewContext())
        {
            ctx.ApplicationVersions.Add(new ApplicationVersion
            {
                OrganizationId = TemplateBuilder.DefaultOrganizationId,
                Key = "bc-latest",
                Name = "Latest test version",
                Application = "28.2.0.0",
                Runtime = "16.0",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            ctx.OrganizationFiles.Add(new OrganizationFile
            {
                OrganizationId = TemplateBuilder.DefaultOrganizationId,
                Path = "version.txt",
                Content = "{{application_version_major}}.{{application_version_minor}}.0.0",
                MustacheEnabled = true,
                Scope = OrganizationFileScope.EveryExtension,
                Ordering = 2000,
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        await SeedTemplateAsync(TemplateBuilder.Default());

        using var zip = await GenerateAsync(
            PlanBuilder.WorkspacePlan() with { ApplicationVersion = ApplicationVersionService.LatestSentinel });

        ReadEntry(zip.GetEntry("AcmeCustomer/Core/version.txt")!).Should().Be("28.2.0.0");
        using var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!));
        appJson.RootElement.GetProperty("application").GetString().Should().Be("28.2.0.0");
    }

    // ── Shared extensions copied in (#1872, #1921) ─────────────────────────────

    [Fact]
    public async Task A_picked_shared_extension_is_copied_in_as_its_own_extension_and_the_first_extension_depends_on_the_copy()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());
        var appId = await SeedSharedExtensionAsync("1.4.0.0", folder: "src/Profiles");

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan() with { SharedExtensionAppIds = [appId] });

        using var appJson = JsonDocument.Parse(ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!));
        var dep = appJson.RootElement.GetProperty("dependencies").EnumerateArray().Single();
        dep.GetProperty("id").GetString().Should().Be(appId);
        dep.GetProperty("name").GetString().Should().Be("CRONUS Profiles");
        dep.GetProperty("publisher").GetString().Should().Be("CRONUS A/S");
        dep.GetProperty("version").GetString().Should().Be("1.0.0.0", "the dependency is on the copy, at the version its app.json gives");

        // The copy is written as the build kept it, binary files included, with nothing of
        // the template's rendered into it.
        ReadEntry(zip.GetEntry("AcmeCustomer/Profiles/app.json")!).Should().Be(CopiedAppJson(appId));
        ReadEntry(zip.GetEntry("AcmeCustomer/Profiles/src/Profile.Codeunit.al")!).Should().Be("codeunit 70000 Profile { }");
        using (var layout = zip.GetEntry("AcmeCustomer/Profiles/layouts/Profile.docx")!.Open())
        using (var buffer = new MemoryStream())
        {
            layout.CopyTo(buffer);
            buffer.ToArray().Should().Equal(LayoutBytes);
        }
        zip.Entries.Where(e => e.FullName.StartsWith("AcmeCustomer/Profiles/", StringComparison.Ordinal))
            .Should().HaveCount(3, "no per-extension template file goes into a copy");

        var workspace = ReadEntry(zip.GetEntry("AcmeCustomer/AcmeCustomer.code-workspace")!);
        workspace.Should().Contain("Profiles");
        var toml = ReadEntry(zip.GetEntry($"AcmeCustomer/{WorkspaceConfigService.FileName}")!);
        toml.Should().Contain("kind = \"shared\"").And.Contain("https://github.com/cronus/profiles").And.Contain("abc123");
    }

    [Fact]
    public async Task A_shared_extension_at_the_repository_root_is_copied_into_a_folder_named_after_it()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());
        var appId = await SeedSharedExtensionAsync("1.4.0.0", folder: "");

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan() with { SharedExtensionAppIds = [appId] });

        zip.GetEntry("AcmeCustomer/CRONUSProfiles/app.json").Should().NotBeNull();
    }

    [Fact]
    public async Task A_shared_extension_whose_build_kept_no_source_is_refused_and_says_to_build_it_again()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());
        var appId = await SeedSharedExtensionAsync("1.4.0.0", folder: null);

        var errors = await NewService().ValidateWorkspaceAsync(PlanBuilder.WorkspacePlan() with { SharedExtensionAppIds = [appId] });

        errors[nameof(ProjectPlan.SharedExtensionAppIds)].Should().Contain("Build CRONUS Profiles again");
    }

    [Fact]
    public async Task A_shared_extension_whose_ids_overlap_the_workspace_is_refused_under_its_field()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());
        var appId = await SeedSharedExtensionAsync("1.4.0.0", folder: "Profiles");

        var errors = await NewService().ValidateWorkspaceAsync(
            PlanBuilder.WorkspacePlan(coreFrom: 70050, coreTo: 70500) with { SharedExtensionAppIds = [appId] });

        errors[nameof(ProjectPlan.SharedExtensionAppIds)].Should().Contain("70000-70099").And.Contain("overlap");
    }

    [Fact]
    public async Task A_copied_shared_extension_with_several_id_ranges_is_recorded_by_the_span_covering_them()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());
        var appId = await SeedSharedExtensionAsync("1.4.0.0", folder: "Profiles",
            idRanges: "[ { \"from\": 70000, \"to\": 70099 }, { \"from\": 70200, \"to\": 70299 } ]");

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan() with { SharedExtensionAppIds = [appId] });

        var toml = ReadEntry(zip.GetEntry($"AcmeCustomer/{WorkspaceConfigService.FileName}")!);
        await using var ctx = _db.NewContext();
        var config = await new WorkspaceConfigService(ctx).ParseAsync(toml);
        var copy = config.Extensions.Single(e => e.Kind == WorkspaceExtensionIdentity.SharedKind);
        (copy.IdRangeFrom, copy.IdRangeTo).Should().Be((70000, 70299), "New Extension must see every id the copy may use");
    }

    [Fact]
    public async Task A_shared_extension_whose_folder_clashes_with_the_template_is_named_after_its_app()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());
        var appId = await SeedSharedExtensionAsync("1.4.0.0", folder: "shared/Core");

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan() with { SharedExtensionAppIds = [appId] });

        zip.GetEntry("AcmeCustomer/CRONUSProfiles/app.json").Should().NotBeNull();
        ReadEntry(zip.GetEntry("AcmeCustomer/Core/app.json")!).Should().NotContain("kept as written", "the template's Core is left alone");
    }

    [Fact]
    public async Task A_copied_app_json_with_a_byte_order_mark_is_read()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());
        var appId = await SeedSharedExtensionAsync("1.4.0.0", folder: "Profiles", byteOrderMark: true);

        using var zip = await GenerateAsync(PlanBuilder.WorkspacePlan() with { SharedExtensionAppIds = [appId] });

        zip.GetEntry("AcmeCustomer/Profiles/app.json").Should().NotBeNull();
    }

    [Fact]
    public async Task A_shared_extension_that_is_no_longer_offered_is_refused_under_its_field()
    {
        await SeedTemplateAsync(TemplateBuilder.Default());

        var errors = await NewService().ValidateWorkspaceAsync(PlanBuilder.WorkspacePlan() with { SharedExtensionAppIds = [Guid.NewGuid().ToString()] });

        errors.Should().ContainKey(nameof(ProjectPlan.SharedExtensionAppIds));
    }

    private static readonly byte[] LayoutBytes = [0x50, 0x4B, 0x03, 0x04, 0x00, 0xFF, 0x10];

    private const string OneIdRange = "[ { \"from\": 70000, \"to\": 70099 } ]";

    private static string CopiedAppJson(string appId, string idRanges = OneIdRange) =>
        "{\n  // kept as written\n  \"id\": \"" + appId + "\",\n  \"name\": \"CRONUS Profiles\",\n  \"publisher\": \"CRONUS A/S\",\n"
        + "  \"version\": \"1.0.0.0\",\n  \"idRanges\": " + idRanges + ",\n}\n";

    /// <summary>
    /// A shared extension with one successful pipeline build of <paramref name="version"/>.
    /// With a <paramref name="folder"/>, the build kept its source, taken from that folder of
    /// its repository; with null it kept none, as a build from before #1921.
    /// </summary>
    private async Task<string> SeedSharedExtensionAsync(string version, string? folder, bool byteOrderMark = false, string idRanges = OneIdRange)
    {
        await using var ctx = _db.NewContext();
        var now = DateTime.UtcNow;
        var project = new ALDevToolbox.Domain.Entities.ObjectExplorer.OeProject
        {
            OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS Profiles",
            Kind = ALDevToolbox.Domain.Entities.ObjectExplorer.ProjectKind.SharedExtension, CreatedAt = now, UpdatedAt = now,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        var pipeline = new ALDevToolbox.Domain.Entities.ObjectExplorer.OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = "Build", CreatedAt = now, UpdatedAt = now,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        var build = new ALDevToolbox.Domain.Entities.ObjectExplorer.OeProjectBuild
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, PipelineId = pipeline.Id,
            Status = ALDevToolbox.Domain.Entities.ObjectExplorer.ProjectBuildStatus.Ready, StartedAt = now,
        };
        ctx.OeProjectBuilds.Add(build);
        await ctx.SaveChangesAsync();
        var appId = Guid.NewGuid().ToString();
        var bytes = ALDevToolbox.Tests.ObjectExplorer.SyntheticApp.Build(appId, "CRONUS Profiles", "CRONUS A/S", version);
        var artifact = new ALDevToolbox.Domain.Entities.ObjectExplorer.OeProjectBuildArtifact
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectBuildId = build.Id, FileName = "CRONUS Profiles.app",
            AppId = appId, AppName = "CRONUS Profiles", AppVersion = version, SizeBytes = bytes.Length, Content = bytes, CreatedAt = now,
        };
        ctx.OeProjectBuildArtifacts.Add(artifact);
        if (folder is not null)
        {
            var dir = Directory.CreateTempSubdirectory("shared-src-");
            try
            {
                File.WriteAllText(Path.Combine(dir.FullName, "app.json"), CopiedAppJson(appId, idRanges),
                    new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: byteOrderMark));
                Directory.CreateDirectory(Path.Combine(dir.FullName, "src"));
                File.WriteAllText(Path.Combine(dir.FullName, "src", "Profile.Codeunit.al"), "codeunit 70000 Profile { }");
                Directory.CreateDirectory(Path.Combine(dir.FullName, "layouts"));
                File.WriteAllBytes(Path.Combine(dir.FullName, "layouts", "Profile.docx"), LayoutBytes);
                Directory.CreateDirectory(Path.Combine(dir.FullName, ".alpackages"));
                File.WriteAllBytes(Path.Combine(dir.FullName, ".alpackages", "Microsoft_System.app"), [1, 2, 3]);
                var (zip, _) = ALDevToolbox.Services.ObjectExplorer.Projects.SharedExtensionSource.Capture(dir.FullName, []);
                ctx.OeProjectBuildArtifactSources.Add(new ALDevToolbox.Domain.Entities.ObjectExplorer.OeProjectBuildArtifactSource
                {
                    OrganizationId = TestDb.DefaultOrgId, Artifact = artifact, Folder = folder,
                    RepositoryUrl = "https://github.com/cronus/profiles", CommitSha = "abc123", Content = zip!, CreatedAt = now,
                });
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        }
        await ctx.SaveChangesAsync();
        return appId;
    }

    private async Task SeedTemplateAsync(RuntimeTemplate template, params Module[] modules)
    {
        await using var ctx = _db.NewContext();
        ctx.RuntimeTemplates.Add(template);
        if (modules.Length > 0) ctx.Modules.AddRange(modules);
        await ctx.SaveChangesAsync();

        // The MovePlatformFilesToOrgFiles migration backfills the join only
        // for templates that existed at migration time. Tests create their
        // template here, after the migration ran — preserve the legacy
        // expectation that `.gitignore`, the shared ruleset, and README.md
        // land at the workspace root by joining the new template to every
        // org file the fixture's Default org has.
        var orgFileIds = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            ctx.OrganizationFiles
                .Where(f => f.OrganizationId == template.OrganizationId)
                .OrderBy(f => f.Ordering)
                .Select(f => f.Id));
        for (var i = 0; i < orgFileIds.Count; i++)
        {
            ctx.Set<ALDevToolbox.Domain.Entities.RuntimeTemplateIncludedFile>().Add(
                new ALDevToolbox.Domain.Entities.RuntimeTemplateIncludedFile
                {
                    OrganizationId = template.OrganizationId,
                    RuntimeTemplateId = template.Id,
                    OrganizationFileId = orgFileIds[i],
                    Ordering = i,
                });
        }
        if (orgFileIds.Count > 0)
        {
            await ctx.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Adds an organisation file after <see cref="SeedTemplateAsync"/> has run,
    /// so the template is not opted into it.
    /// </summary>
    private async Task AddOrgFileAsync(string path, string content, OrganizationFileScope scope)
    {
        await using var ctx = _db.NewContext();
        ctx.OrganizationFiles.Add(new OrganizationFile
        {
            OrganizationId = TemplateBuilder.DefaultOrganizationId,
            Path = path,
            Content = content,
            Scope = scope,
            Ordering = 3000,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task<ZipArchive> GenerateAsync(ProjectPlan plan)
    {
        var archive = await NewService().GenerateWorkspaceAsync(plan);
        return new ZipArchive(archive.Stream, ZipArchiveMode.Read, leaveOpen: false);
    }

    /// <summary>
    /// Writes the organisation's naming block (#757). Separate from
    /// <see cref="SetOrgPublisherAsync"/> because a test needs one or the
    /// other, and the settings row is unique per organisation.
    /// </summary>
    private async Task SetNamingAsync(
        NamingStyle folderStyle = NamingStyle.PascalCase,
        ExtensionPrefixMode prefixMode = ExtensionPrefixMode.PerWorkspace,
        string? prefix = null)
    {
        await using var ctx = _db.NewContext();
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = TemplateBuilder.DefaultOrganizationId,
            NamingFolderStyle = folderStyle,
            ExtensionPrefixMode = prefixMode,
            ExtensionPrefix = prefix,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task SetOrgPublisherAsync(string publisher)
    {
        await using var ctx = _db.NewContext();
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = TemplateBuilder.DefaultOrganizationId,
            DefaultPublisher = publisher,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private static string ReadPublisher(ZipArchive archive, string path)
    {
        var entry = archive.GetEntry(path)
            ?? throw new InvalidOperationException($"ZIP entry '{path}' not found.");
        return JsonDocument.Parse(ReadEntry(entry)).RootElement.GetProperty("publisher").GetString()!;
    }

    private static string ReadEntry(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static string ReadId(ZipArchiveEntry entry) =>
        JsonDocument.Parse(ReadEntry(entry)).RootElement.GetProperty("id").GetString()!;

    private static (int From, int To) ReadIdRange(ZipArchive archive, string path)
    {
        var entry = archive.GetEntry(path)
            ?? throw new InvalidOperationException($"ZIP entry '{path}' not found.");
        var doc = JsonDocument.Parse(ReadEntry(entry));
        var range = doc.RootElement.GetProperty("idRanges")[0];
        return (range.GetProperty("from").GetInt32(), range.GetProperty("to").GetInt32());
    }
}
