using ALDevToolbox.Components.Pages.Admin.Administration;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Migration;
using ALDevToolbox.Tests.Infrastructure;
using ALDevToolbox.Tests.Migration;
using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Components;

/// <summary>
/// Earlier migrations lists the companion repositories a run created under its
/// main repository, beside it on the same GitHub host (#1827).
/// </summary>
public sealed class MigrationHistoryTests : IDisposable
{
    private readonly BunitContext _ctx = new();

    public MigrationHistoryTests()
    {
        _ctx.Services.AddUtcDisplayTimeZone();
        _ctx.Services.AddSingleton(new IconCatalog(NullLogger<IconCatalog>.Instance));
    }

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void A_run_lists_its_companion_repositories_under_the_main_one()
    {
        var cut = Render(Row("cronus-dk/cronus-as", "https://github.com/cronus-dk/cronus-as", ["cronus-dk/cronus-as-ridder-sync"]));

        cut.FindAll("a").Select(a => a.GetAttribute("href")).Should()
            .Contain("https://github.com/cronus-dk/cronus-as")
            .And.Contain("https://github.com/cronus-dk/cronus-as-ridder-sync");
        cut.Markup.Should().NotContain("else", "the placeholder belongs to a run without a repository");
    }

    [Fact]
    public void A_run_without_a_repository_shows_a_dash()
    {
        var cut = Render(Row(null, null, null));

        cut.Find("td span.u-muted").TextContent.Should().Be("-");
    }

    private IRenderedComponent<MigrationHistory> Render(RepositoryMigrationHistoryRow row) =>
        _ctx.Render<MigrationHistory>(p => p.Add(x => x.Page, new RepositoryMigrationHistoryPage([row], 1)));

    private static RepositoryMigrationHistoryRow Row(string? fullName, string? url, IReadOnlyList<string>? companions) => new(
        1, new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc), "CRONUS A/S", "cronus/Sales", "https://dev.azure.com/cronus/Sales",
        fullName, url, null, null, "Ad Min", url is not null, null, ["r1"], null, MigrationTestServices.TemplateKey, false, companions);
}
