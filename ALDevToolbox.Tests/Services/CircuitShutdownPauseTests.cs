using System.Diagnostics;
using ALDevToolbox.Services.Operations;
using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Services;

/// <summary>
/// Shutdown pauses the open interactive pages and waits for them to go (#1763).
/// The real round trip through SignalR was checked by restarting the app under
/// compose with a page open; these pin the bookkeeping around it.
/// </summary>
public class CircuitShutdownPauseTests
{
    [Fact]
    public void Stopping_asks_every_open_page_to_pause_and_waits_until_they_have_gone()
    {
        var lifetime = new FakeLifetime();
        using var pause = new CircuitShutdownPause(lifetime, NullLogger<CircuitShutdownPause>.Instance, TimeSpan.FromSeconds(10));
        var asked = new List<string>();
        Func<CancellationToken, Task<bool>> Pauses(string id) => ct =>
        {
            lock (asked) asked.Add(id);
            // The browser disconnects once it has taken the page's state.
            _ = Task.Run(async () => { await Task.Delay(50); pause.Remove(id); });
            return Task.FromResult(true);
        };
        pause.Add("a", Pauses("a"));
        pause.Add("b", Pauses("b"));

        lifetime.StopApplication();

        asked.Should().BeEquivalentTo(["a", "b"]);
        pause.OpenCount.Should().Be(0, "stopping returns only once the pages have disconnected");
    }

    [Fact]
    public void A_page_that_never_disconnects_holds_shutdown_only_for_the_budget()
    {
        var lifetime = new FakeLifetime();
        using var pause = new CircuitShutdownPause(lifetime, NullLogger<CircuitShutdownPause>.Instance, TimeSpan.FromMilliseconds(200));
        pause.Add("stuck", _ => Task.FromResult(true));

        var clock = Stopwatch.StartNew();
        lifetime.StopApplication();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        pause.OpenCount.Should().Be(1);
    }

    [Fact]
    public void A_failing_pause_request_does_not_stop_shutdown()
    {
        var lifetime = new FakeLifetime();
        using var pause = new CircuitShutdownPause(lifetime, NullLogger<CircuitShutdownPause>.Instance, TimeSpan.FromMilliseconds(200));
        pause.Add("broken", _ => Task.FromException<bool>(new InvalidOperationException("gone")));

        var stop = () => lifetime.StopApplication();

        stop.Should().NotThrow();
    }

    [Fact]
    public void A_page_that_closed_before_shutdown_is_not_asked()
    {
        var lifetime = new FakeLifetime();
        using var pause = new CircuitShutdownPause(lifetime, NullLogger<CircuitShutdownPause>.Instance, TimeSpan.FromSeconds(10));
        var asked = false;
        pause.Add("closed", _ => { asked = true; return Task.FromResult(true); });
        pause.Remove("closed");

        lifetime.StopApplication();

        asked.Should().BeFalse();
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();
    }
}
