using ALDevToolbox.Components.Pages.Admin.Administration;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Migration;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Components;

/// <summary>
/// Renaming a moved extension's folder on the Migrate repositories preview (#1830):
/// the folder name is clicked, typed over and saved with Enter, and only a
/// finished preview that has not been used offers it.
/// </summary>
public sealed class MigrationPreviewDetailsTests : IDisposable
{
    private readonly BunitContext _ctx = new();

    public MigrationPreviewDetailsTests()
    {
        _ctx.Services.AddSingleton(new IconCatalog(NullLogger<IconCatalog>.Instance));
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public void Dispose() => _ctx.Dispose();

    private static MigrationPreview Preview(MigrationPreviewStatus status = MigrationPreviewStatus.Done, Guid? migratedBy = null) => new(
        Guid.NewGuid(), 1, 1, "cronus/Sales", "https://dev.azure.com/cronus/Sales", status, [], DateTime.UtcNow, DateTime.UtcNow,
        Analysis: new MigrationSourceAnalysis(
            [new MigrationExtension("CronusCore", "", "CronusCore", "11111111-1111-1111-1111-111111111111", "CRONUS Core", "CRONUS", "1.0.0.0")],
            []),
        Workspace: new MigrationWorkspace("Test Runtime", [], ["README.md"], [], [], [], 3),
        MigratedBy: migratedBy);

    [Fact]
    public void Clicking_the_folder_name_lets_it_be_typed_over_and_Enter_saves_it()
    {
        (string Source, string Folder)? saved = null;
        var cut = _ctx.Render<MigrationPreviewDetails>(p => p
            .Add(c => c.Preview, Preview())
            .Add(c => c.OnRenameFolder, EventCallback.Factory.Create<(string, string)>(this, r => saved = r)));

        cut.Find("button[title='Rename the folder']").Click();
        var input = cut.Find("input.mig__folder-input");
        input.GetAttribute("value").Should().Be("CronusCore");
        input.Input(" Core ");
        input.KeyDown("Enter");

        saved.Should().Be(("CronusCore", "Core"));
        cut.FindAll("input.mig__folder-input").Should().BeEmpty();
    }

    [Fact]
    public void Escape_leaves_the_folder_name_as_it_was()
    {
        var called = false;
        var cut = _ctx.Render<MigrationPreviewDetails>(p => p
            .Add(c => c.Preview, Preview())
            .Add(c => c.OnRenameFolder, EventCallback.Factory.Create<(string, string)>(this, _ => called = true)));

        cut.Find("button[title='Rename the folder']").Click();
        cut.Find("input.mig__folder-input").Input("Core");
        cut.Find("input.mig__folder-input").KeyDown("Escape");

        called.Should().BeFalse();
        cut.FindAll("input.mig__folder-input").Should().BeEmpty();
    }

    [Fact]
    public void A_shared_extension_sits_at_the_repository_root_with_no_folder_to_rename()
    {
        var cut = _ctx.Render<MigrationPreviewDetails>(p => p
            .Add(c => c.Preview, Preview() with { SharedExtension = true })
            .Add(c => c.OnRenameFolder, EventCallback.Factory.Create<(string, string)>(this, _ => { })));

        cut.FindAll("button[title='Rename the folder']").Should().BeEmpty();
        cut.Markup.Should().Contain("The repository's root");
    }

    [Fact]
    public void A_preview_already_used_for_a_migration_does_not_offer_a_rename()
    {
        var cut = _ctx.Render<MigrationPreviewDetails>(p => p
            .Add(c => c.Preview, Preview(migratedBy: Guid.NewGuid()))
            .Add(c => c.OnRenameFolder, EventCallback.Factory.Create<(string, string)>(this, _ => { })));

        cut.FindAll("button[title='Rename the folder']").Should().BeEmpty();
        cut.Markup.Should().Contain("CronusCore");
    }

    [Fact]
    public void A_refused_folder_name_is_shown_under_the_table()
    {
        var cut = _ctx.Render<MigrationPreviewDetails>(p => p
            .Add(c => c.Preview, Preview())
            .Add(c => c.FolderError, "\"CON\" is a name Windows keeps for itself.")
            .Add(c => c.OnRenameFolder, EventCallback.Factory.Create<(string, string)>(this, _ => { })));

        cut.Markup.Should().Contain("Windows keeps for itself");
    }
}
