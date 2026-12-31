using ALDevToolbox.Components.Shared;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Services;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Components;

/// <summary>
/// The progress line under a running build (#1939): what it says within, past and without
/// the pipeline's usual time. The waiting wording is reached by the page tests.
/// </summary>
public sealed class BuildProgressLineTests : IDisposable
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly BunitContext _ctx = new();

    public BuildProgressLineTests() =>
        _ctx.Services.AddSingleton(new IconCatalog(NullLogger<IconCatalog>.Instance));

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void Within_its_usual_time_it_says_about_how_long_is_left_and_fills_the_bar()
    {
        var cut = Render(runningMinutes: 4, usualMinutes: 6);

        cut.Find(".build-progress__main").TextContent.Trim().Should().Be("Building for 4 min");
        cut.Find(".build-progress__sub").TextContent.Trim().Should().Be("About 2 min left (usually 6 min)");
        cut.Find("progress").GetAttribute("value").Should().Be("67");
    }

    [Fact]
    public void Past_its_usual_time_it_says_so_and_the_bar_stops_filling()
    {
        var cut = Render(runningMinutes: 9, usualMinutes: 6);

        cut.Find(".build-progress__sub").TextContent.Trim().Should().Be("Taking longer than usual (usually 6 min)");
        cut.Find("progress").HasAttribute("value").Should().BeFalse("a bar parked near the end reads as stuck");
    }

    [Fact]
    public void With_nothing_to_go_by_it_says_there_is_no_estimate()
    {
        var cut = Render(runningMinutes: 3, usualMinutes: null);

        cut.Find(".build-progress__sub").TextContent.Trim().Should().Be("No estimate yet");
        cut.Find("progress").HasAttribute("value").Should().BeFalse();
    }

    private IRenderedComponent<BuildProgressLine> Render(int runningMinutes, int? usualMinutes) =>
        _ctx.Render<BuildProgressLine>(p => p
            .Add(c => c.Progress, new BuildProgress(
                1, ProjectBuildStatus.Building, Now.AddMinutes(-runningMinutes - 1), Now.AddMinutes(-runningMinutes),
                null, usualMinutes is { } u ? TimeSpan.FromMinutes(u) : null))
            .Add(c => c.At, Now));
}
