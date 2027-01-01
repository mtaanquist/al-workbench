using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// Which pull requests are built: the organisation's branch choice, and the rule that
/// tells a change to an extension from one to workspace files, workflows or documentation.
/// </summary>
public sealed class PullRequestBuildPolicyTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    // --- What counts as a change to an extension -----------------------------

    private static readonly string[] Extensions = ["app", "test"];

    [Theory]
    [InlineData("app/src/Vat.Codeunit.al", true)]
    [InlineData("App/src/Vat.Codeunit.al", true)]
    [InlineData("app/Translations/Customer App.da-DK.xlf", true)]
    [InlineData("app/logo.png", true)]
    [InlineData("test/src/Vat.Test.Codeunit.al", true)]
    [InlineData("app/app.json", true)]
    [InlineData("shared/app.json", true)]
    [InlineData(".alpackages/Microsoft_Base Application_26.0.0.0.app", true)]
    [InlineData("app/.alpackages/Vendor_Thing_1.0.0.0.app", true)]
    [InlineData(".netpackages/Vendor.dll", true)]
    [InlineData(".gitattributes", true)]
    [InlineData("app/.gitattributes", true)]
    [InlineData(".gitmodules", true)]
    [InlineData(".lfsconfig", true)]
    [InlineData("application/src/Other.Codeunit.al", false)]
    [InlineData("CRONUS.code-workspace", false)]
    [InlineData(".vscode/settings.json", false)]
    [InlineData("ruleset.json", false)]
    [InlineData("scripts/build.ps1", false)]
    [InlineData(".github/workflows/refresh-test.yml", false)]
    [InlineData("README.md", false)]
    [InlineData("app/README.md", false)]
    [InlineData(".gitignore", false)]
    public void A_path_counts_when_a_build_would_compile_it(string path, bool counts) =>
        ExtensionChangeDetector.ChangesExtensions([path], Extensions).Should().Be(counts);

    [Fact]
    public void An_extension_at_the_repository_root_makes_every_file_but_documentation_count()
    {
        ExtensionChangeDetector.ChangesExtensions(["logo.png"], [""]).Should().BeTrue();
        ExtensionChangeDetector.ChangesExtensions(["CRONUS.code-workspace"], [""]).Should().BeTrue();
        ExtensionChangeDetector.ChangesExtensions(["README.md", ".github/workflows/ci.yml"], [""]).Should().BeFalse();
    }

    [Fact]
    public void One_counting_path_among_workspace_files_is_enough()
    {
        ExtensionChangeDetector.ChangesExtensions(
            ["CRONUS.code-workspace", ".vscode/settings.json", "app/src/Vat.Codeunit.al"], Extensions).Should().BeTrue();
        ExtensionChangeDetector.ChangesExtensions(
            ["CRONUS.code-workspace", ".vscode/settings.json", ".gitignore"], Extensions).Should().BeFalse();
    }

    // --- Which branches are built ----------------------------------------------

    [Theory]
    [InlineData(PullRequestBuildBranches.All, "test", "main", true)]
    [InlineData(PullRequestBuildBranches.DefaultBranch, "main", "main", true)]
    [InlineData(PullRequestBuildBranches.DefaultBranch, "test", "main", false)]
    [InlineData(PullRequestBuildBranches.DefaultBranch, "Main", "main", false)]
    [InlineData(PullRequestBuildBranches.DefaultBranch, "test", "", true)]
    [InlineData(PullRequestBuildBranches.Listed, "test", "main", true)]
    [InlineData(PullRequestBuildBranches.Listed, "staging", "main", true)]
    [InlineData(PullRequestBuildBranches.Listed, "main", "main", false)]
    public void A_pull_request_is_built_by_the_branch_it_goes_into(
        PullRequestBuildBranches branches, string baseBranch, string defaultBranch, bool built) =>
        new PullRequestBuildSettings(branches, ["test", "staging"]).Builds(baseBranch, defaultBranch).Should().Be(built);

    [Fact]
    public void Branch_names_are_read_from_a_comma_separated_list()
    {
        PullRequestBuildPolicyService.ParseBranchList(" main, test ,,release/26, test ")
            .Should().Equal("main", "test", "release/26");
        PullRequestBuildPolicyService.ParseBranchList(null).Should().BeEmpty();
    }

    [Fact]
    public async Task Settings_start_at_every_branch_and_round_trip()
    {
        await using (var ctx = _db.NewContext())
        {
            var service = NewService(ctx);
            (await service.GetSettingsAsync()).Branches.Should().Be(PullRequestBuildBranches.All);
            await service.SaveSettingsAsync(new PullRequestBuildSettings(PullRequestBuildBranches.Listed, ["main", "test"]));
        }

        await using (var ctx = _db.NewContext())
        {
            var saved = await NewService(ctx).GetSettingsAsync();
            saved.Branches.Should().Be(PullRequestBuildBranches.Listed);
            saved.ListedBranches.Should().Equal("main", "test");

            await NewService(ctx).SaveSettingsAsync(new PullRequestBuildSettings(PullRequestBuildBranches.DefaultBranch, ["main", "test"]));
        }

        await using var read = _db.NewContext();
        var row = await read.OrganizationSettings.AsNoTracking().SingleAsync(s => s.OrganizationId == TestDb.DefaultOrgId);
        row.PullRequestBuildBranches.Should().Be(PullRequestBuildBranches.DefaultBranch);
        row.PullRequestBuildBranchList.Should().Equal(["main", "test"], "switching away keeps the list for switching back");
    }

    [Theory]
    [InlineData(PullRequestBuildBranches.Listed, new string[0])]
    [InlineData(PullRequestBuildBranches.Listed, new[] { "main", "not a branch" })]
    [InlineData(PullRequestBuildBranches.DefaultBranch, new[] { "-main" })]
    public async Task A_list_that_is_empty_or_names_something_that_is_not_a_branch_is_refused(
        PullRequestBuildBranches branches, string[] listed)
    {
        await using var ctx = _db.NewContext();

        var act = () => NewService(ctx).SaveSettingsAsync(new PullRequestBuildSettings(branches, listed));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey(PullRequestBuildPolicyService.BranchListField);
    }

    [Fact]
    public async Task A_list_longer_than_the_limit_is_refused()
    {
        await using var ctx = _db.NewContext();
        var listed = Enumerable.Range(1, PullRequestBuildPolicyService.MaxListedBranches + 1).Select(i => $"release/{i}").ToList();

        var act = () => NewService(ctx).SaveSettingsAsync(new PullRequestBuildSettings(PullRequestBuildBranches.Listed, listed));

        await act.Should().ThrowAsync<PlanValidationException>();
    }

    private PullRequestBuildPolicyService NewService(Data.AppDbContext ctx) =>
        new(ctx, _db.OrgContext, NullLogger<PullRequestBuildPolicyService>.Instance);
}
