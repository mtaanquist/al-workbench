using System.Collections.Concurrent;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace ALDevToolbox.Services.Operations;

/// <summary>
/// Pauses every open interactive page when the app shuts down, so a deploy
/// shows "restarting" and the page carries on in place once the new container
/// is up, instead of the reconnect dialog counting down against a server that
/// is gone (#1763).
/// <para>
/// A paused circuit hands its state to the browser, protected by the Data
/// Protection key ring, and the browser resumes it against whichever process
/// answers next. That works across a restart because the key ring is on the
/// <c>app-keys</c> volume. Components that keep no persistent state simply
/// initialise again, which is what a reload would have done.
/// </para>
/// <para>
/// The pause has to run inside <see cref="IHostApplicationLifetime.ApplicationStopping"/>,
/// not in a hosted service's stop: SignalR closes every connection from its
/// own <c>ApplicationStopping</c> callback, and the host raises that token
/// before it stops any service. Token callbacks run newest first, so this one
/// is registered on the first circuit, after SignalR's own (a connection
/// already exists by then), and it blocks until the pauses finish or
/// <see cref="Budget"/> runs out. The budget stays well inside Docker's
/// ten-second stop grace, which the rest of shutdown needs too.
/// </para>
/// </summary>
public sealed class CircuitShutdownPause : IDisposable
{
    /// <summary>How long shutdown waits for open pages to pause.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<CircuitShutdownPause> _logger;
    private readonly TimeSpan _budget;
    private readonly ConcurrentDictionary<string, Func<CancellationToken, Task<bool>>> _circuits = new();
    private readonly TaskCompletionSource _allGone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _registrationLock = new();
    private CancellationTokenRegistration? _registration;
    private volatile bool _stopping;

    public CircuitShutdownPause(IHostApplicationLifetime lifetime, ILogger<CircuitShutdownPause> logger)
        : this(lifetime, logger, Budget)
    {
    }

    internal CircuitShutdownPause(IHostApplicationLifetime lifetime, ILogger<CircuitShutdownPause> logger, TimeSpan budget)
    {
        _lifetime = lifetime;
        _logger = logger;
        _budget = budget;
    }

    /// <summary>The number of circuits with a live connection.</summary>
    internal int OpenCount => _circuits.Count;

    /// <summary>
    /// Records a circuit with a live connection, by its id and the call that
    /// asks it to pause (<see cref="Circuit.RequestCircuitPauseAsync"/>).
    /// </summary>
    internal void Add(string circuitId, Func<CancellationToken, Task<bool>> requestPause)
    {
        _circuits[circuitId] = requestPause;
        if (_registration is not null) return;
        lock (_registrationLock)
        {
            _registration ??= _lifetime.ApplicationStopping.Register(PauseAll);
        }
    }

    internal void Remove(string circuitId)
    {
        _circuits.TryRemove(circuitId, out _);
        if (_stopping && _circuits.IsEmpty) _allGone.TrySetResult();
    }

    /// <summary>
    /// Asks every open circuit to pause and waits, synchronously because a
    /// token callback cannot be awaited, until they have all disconnected or
    /// the budget is spent. Never throws: shutdown goes on either way, and a
    /// page that did not pause falls back to the reconnect dialog.
    /// </summary>
    internal void PauseAll()
    {
        _stopping = true;
        var circuits = _circuits.Values.ToList();
        if (circuits.Count == 0) return;
        try
        {
            var requests = circuits.Select(requestPause => requestPause(CancellationToken.None));
            var finished = Task.WhenAll(Task.WhenAll(requests), _allGone.Task).Wait(_budget);
            _logger.LogInformation(
                "Asked {Count} open pages to pause for shutdown; {Remaining} still connected when shutdown went on.",
                circuits.Count, finished ? 0 : _circuits.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not pause the open pages for shutdown; they will show the reconnect dialog.");
        }
    }

    public void Dispose() => _registration?.Dispose();
}

/// <summary>
/// Feeds <see cref="CircuitShutdownPause"/> the circuits that have a live
/// connection. One per circuit, as every <see cref="CircuitHandler"/> is.
/// </summary>
public sealed class CircuitShutdownPauseHandler : CircuitHandler
{
    private readonly CircuitShutdownPause _pause;

    public CircuitShutdownPauseHandler(CircuitShutdownPause pause)
    {
        _pause = pause;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _pause.Add(circuit.Id, circuit.RequestCircuitPauseAsync);
        return Task.CompletedTask;
    }

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _pause.Remove(circuit.Id);
        return Task.CompletedTask;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _pause.Remove(circuit.Id);
        return Task.CompletedTask;
    }
}
