using System.IO.Compression;
using System.Text.Json;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Organizations;
using ALDevToolbox.Services.Templates;
using ALDevToolbox.Tests.Builders;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Templates;

/// <summary>
/// A template can keep its own body for a shared always-included file, such as
/// a <c>.gitignore</c> that keeps <c>.alpackages</c> for on-premises customers
/// while the SaaS template ignores it. The shared file stays as it is for every
/// other template.
/// </summary>
public sealed class TemplateIncludedFileOverrideTests : IDisposable
{
    private const string OnPremGitignore = "# on-premises: keep symbols\n.vscode/\n";

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Create_saves_the_override_and_authoring_reads_it_back()
    {
        await CreateAsync(NewAuthoring("onprem", OnPremGitignore));

        await using var ctx = _db.NewContext();
        var authoring = await NewService(ctx).GetAuthoringByKeyAsync("onprem");
        authoring!.IncludedFileOverrides.Should().ContainKey(PlatformOrganizationFiles.GitignorePath)
            .WhoseValue.Should().Be(OnPremGitignore);
        authoring.IncludedFilePaths.Should().Contain(PlatformOrganizationFiles.GitignorePath);
    }

    [Fact]
    public async Task Generation_ships_the_templates_own_body_and_leaves_other_templates_on_the_shared_one()
    {
        await CreateAsync(NewAuthoring("onprem", OnPremGitignore));
        await CreateAsync(NewAuthoring("saas", contentOverride: null));
        string shared;
        await using (var ctx = _db.NewContext())
        {
            shared = await ctx.OrganizationFiles.AsNoTracking()
                .Where(f => f.Path == PlatformOrganizationFiles.GitignorePath)
                .Select(f => f.Content)
                .SingleAsync();
        }

        (await GeneratedGitignoreAsync("onprem")).Should().Be(OnPremGitignore);
        (await GeneratedGitignoreAsync("saas")).Should().Be(shared);
    }

    [Fact]
    public async Task Update_without_the_override_goes_back_to_the_shared_file()
    {
        var id = await CreateAsync(NewAuthoring("onprem", OnPremGitignore));

        await using (var ctx = _db.NewContext())
        {
            await NewService(ctx).UpdateAsync(id, NewAuthoring("onprem", contentOverride: null));
        }

        await using var verify = _db.NewContext();
        var joins = await verify.RuntimeTemplateIncludedFiles.AsNoTracking()
            .Where(j => j.RuntimeTemplateId == id)
            .ToListAsync();
        joins.Should().NotBeEmpty();
        joins.Should().OnlyContain(j => j.ContentOverride == null);
    }

    [Fact]
    public async Task Update_changes_the_override_in_place()
    {
        var id = await CreateAsync(NewAuthoring("onprem", OnPremGitignore));
        int joinId;
        await using (var ctx = _db.NewContext())
        {
            joinId = await ctx.RuntimeTemplateIncludedFiles.AsNoTracking()
                .Where(j => j.RuntimeTemplateId == id && j.ContentOverride != null)
                .Select(j => j.Id)
                .SingleAsync();
            await NewService(ctx).UpdateAsync(id, NewAuthoring("onprem", "# changed\n"));
        }

        await using var verify = _db.NewContext();
        var join = await verify.RuntimeTemplateIncludedFiles.AsNoTracking().SingleAsync(j => j.Id == joinId);
        join.ContentOverride.Should().Be("# changed\n");
    }

    [Fact]
    public async Task An_override_for_a_file_the_template_does_not_ship_is_refused()
    {
        var input = NewAuthoring("onprem", OnPremGitignore) with
        {
            IncludedFilePaths = [PlatformOrganizationFiles.AppJsonPath],
        };

        await using var ctx = _db.NewContext();
        var act = () => NewService(ctx).CreateAsync(input);

        var ex = await act.Should().ThrowAsync<PlanValidationException>();
        ex.Which.Errors.Should().ContainKey(nameof(TemplateAuthoring.IncludedFileOverrides))
            .WhoseValue.Should().Contain(PlatformOrganizationFiles.GitignorePath);
        (await ctx.RuntimeTemplates.AsNoTracking().AnyAsync(t => t.Key == "onprem")).Should().BeFalse();
    }

    [Fact]
    public void The_override_round_trips_through_toml()
    {
        const string tricky = "# quotes \"\"\" and a backslash \\ stay\n.alpackages/\n";
        var authoring = NewAuthoring("onprem", tricky);

        var parsed = TemplateTomlMapper.FromToml(TemplateTomlMapper.ToToml(authoring), deprecated: false);

        parsed.IncludedFileOverrides.Should().ContainKey(PlatformOrganizationFiles.GitignorePath)
            .WhoseValue.Should().Be(tricky);
    }

    [Fact]
    public async Task A_saved_template_exports_its_override_as_toml()
    {
        await CreateAsync(NewAuthoring("onprem", OnPremGitignore));

        await using var ctx = _db.NewContext();
        var saved = await ctx.RuntimeTemplates.AsNoTracking()
            .Include(t => t.IncludedFiles).ThenInclude(j => j.OrganizationFile)
            .SingleAsync(t => t.Key == "onprem");
        var toml = TemplateTomlMapper.ToToml(saved);

        toml.Should().Contain("[[file_overrides]]");
        TemplateTomlMapper.FromToml(toml, deprecated: false).IncludedFileOverrides
            .Should().ContainKey(PlatformOrganizationFiles.GitignorePath)
            .WhoseValue.Should().Be(OnPremGitignore);
    }

    [Fact]
    public void A_template_without_overrides_writes_no_override_tables()
    {
        var toml = TemplateTomlMapper.ToToml(NewAuthoring("saas", contentOverride: null));

        toml.Should().NotContain("file_overrides");
        TemplateTomlMapper.FromToml(toml, deprecated: false).IncludedFileOverrides.Should().BeNull();
    }

    [Fact]
    public async Task An_override_equal_to_the_shared_file_is_not_kept()
    {
        await using (var seed = _db.NewContext())
        {
            var shared = await seed.OrganizationFiles.AsNoTracking()
                .Where(f => f.Path == PlatformOrganizationFiles.GitignorePath)
                .Select(f => f.Content)
                .SingleAsync();
            await NewService(seed).CreateAsync(NewAuthoring("unchanged", shared));
        }

        await using var verify = _db.NewContext();
        (await verify.RuntimeTemplateIncludedFiles.AsNoTracking()
            .AnyAsync(j => j.RuntimeTemplate!.Key == "unchanged" && j.ContentOverride != null))
            .Should().BeFalse("a copy nobody changed would only stop shared edits reaching the template");
    }

    [Theory]
    [InlineData("windows\r\nline endings\r\n")]
    [InlineData("a lone \r carriage return")]
    [InlineData("an escape \u001b and a DEL \u007f")]
    [InlineData("")]
    [InlineData("no trailing newline")]
    [InlineData("ends in quotes \"\"")]
    public void Awkward_content_round_trips_through_toml(string content)
    {
        var parsed = TemplateTomlMapper.FromToml(TemplateTomlMapper.ToToml(NewAuthoring("onprem", content)), deprecated: false);

        parsed.IncludedFileOverrides![PlatformOrganizationFiles.GitignorePath].Should().Be(content);
    }

    [Fact]
    public void A_path_listed_twice_with_padding_keeps_its_override_on_the_way_to_the_form()
    {
        const string toml = """
            [template]
            key = "onprem"
            runtime = "15"
            name = "On-premises"
            core_id_range_from = 90000
            core_id_range_to = 90999
            module_id_range_start = 91000
            module_id_range_size = 200
            included_files = [" .gitignore", ".gitignore"]

            [[file_overrides]]
            path = ".gitignore"
            content = "keep"
            """;

        var parsed = TemplateTomlMapper.FromToml(toml, deprecated: false);
        var roundTripped = ALDevToolbox.Components.Shared.TemplateFormState.From(parsed).ToAuthoring();

        parsed.IncludedFilePaths.Should().Equal(".gitignore");
        roundTripped.IncludedFileOverrides.Should().ContainKey(".gitignore").WhoseValue.Should().Be("keep");
    }

    private async Task<int> CreateAsync(TemplateAuthoring input)
    {
        await using var ctx = _db.NewContext();
        return (await NewService(ctx).CreateAsync(input)).Id;
    }

    private async Task<string> GeneratedGitignoreAsync(string templateKey)
    {
        await using var ctx = _db.NewContext();
        var archive = await _db.NewGenerationService(ctx).GenerateWorkspaceAsync(
            PlanBuilder.WorkspacePlan(templateKey: templateKey, workspaceName: "Cronus Customer", extensionPrefix: "CRO"));
        using var zip = new ZipArchive(archive.Stream, ZipArchiveMode.Read);
        var entry = zip.GetEntry("CronusCustomer/.gitignore");
        entry.Should().NotBeNull();
        using var reader = new StreamReader(entry!.Open());
        return await reader.ReadToEndAsync();
    }

    private TemplateService NewService(Data.AppDbContext ctx) =>
        new(ctx, NullLogger<TemplateService>.Instance, _db.OrgContext, new FolderTreeHydrator(ctx), _db.NewQuotaGuard(ctx));

    private static TemplateAuthoring NewAuthoring(string key, string? contentOverride) => new(
        Key: key,
        Runtime: "15",
        Name: "Test " + key,
        Description: null,
        DefaultsJson: JsonSerializer.Serialize(new TemplateDefaults
        {
            Publisher = "CRONUS",
            Application = "24.0.0.0",
            Platform = "1.0.0.0",
            AffixType = AffixType.None,
        }),
        AppSourceCopJson: JsonSerializer.Serialize(new AppSourceCopSettings()),
        CoreIdRangeFrom: 90000,
        CoreIdRangeTo: 90999,
        ModuleIdRangeStart: 91000,
        ModuleIdRangeSize: 200,
        Deprecated: false,
        IsDefault: false,
        DefaultApplicationVersionKey: null,
        DefaultModuleKeys: [],
        Extensions:
        [
            new ExtensionAuthoring(
                Path: "Core",
                NameTemplate: "Core",
                Required: true,
                Application: null, Runtime: null,
                IdRangeFrom: null, IdRangeTo: null,
                Folders: [],
                Dependencies: []),
        ],
        IncludedFilePaths: [PlatformOrganizationFiles.AppJsonPath, PlatformOrganizationFiles.GitignorePath],
        IncludedFileOverrides: contentOverride is null
            ? null
            : new Dictionary<string, string> { [PlatformOrganizationFiles.GitignorePath] = contentOverride });
}
