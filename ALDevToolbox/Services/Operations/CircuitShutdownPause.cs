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
/// <c>app-keys</c> volume. Only state a component persists explicitly comes
/// back. Most pages persist nothing and initialise again in place, which is
/// what a reload would have done, without the reload; the two pages that show
/// a value only once (a new access token, new recovery codes) persist it from
/// the circuit as well as from the prerender, so it survives the pause.
/// </para>
/// <para>
/// The pause has to run inside <see cref="IHostApplicationLifetime.ApplicationStopping"/>,
/// not in a hosted service's stop: SignalR closes every connection from its
/// own <c>ApplicationStopping</c> callback, and the host raises that token
/// before it stops any service. Token callbacks run newest first, so this one
/// is registered on the first circuit, after SignalR's own (a connection
/// already exists by then; SignalR registers when the hub is mapped at
/// startup), and it blocks until the pages disconnect or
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
        EnsureRegistered();
        // A page that connects while shutdown is waiting (another tab resuming
        // too early, or a fresh load) is asked straight away; otherwise it
        // would hold the wait for the whole budget and then lose its
        // connection mid-page. PauseAll sets the flag before it takes its
        // snapshot and this wrote the entry before reading it, so every
        // circuit is asked by one or the other.
        if (_stopping) RequestPause(circuitId, requestPause);
    }

    private void EnsureRegistered()
    {
        if (_registration is not null || _stopping) return;
        lock (_registrationLock)
        {
            if (_registration is not null || _stopping) return;
            // Register would run PauseAll synchronously, on this circuit's own
            // connection event, if stopping had already begun; that circuit
            // could then never pause. Add asks it directly instead.
            if (_lifetime.ApplicationStopping.IsCancellationRequested)
            {
                _stopping = true;
                return;
            }
            _registration = _lifetime.ApplicationStopping.Register(PauseAll);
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
        var circuits = _circuits.ToList();
        if (circuits.Count == 0) return;
        foreach (var (id, requestPause) in circuits) RequestPause(id, requestPause);
        var finished = _allGone.Task.Wait(_budget);
        _logger.LogInformation(
            "Asked {Count} open pages to pause for shutdown; {Remaining} still connected when shutdown went on.",
            circuits.Count, finished ? 0 : _circuits.Count);
    }

    /// <summary>
    /// Sends one pause request without waiting for it. The wait is on the
    /// disconnects, so one page whose request fails neither ends it early nor
    /// stops the others from being asked.
    /// </summary>
    private void RequestPause(string circuitId, Func<CancellationToken, Task<bool>> requestPause)
    {
        try
        {
            requestPause(CancellationToken.None).ContinueWith(
                t => _logger.LogWarning(t.Exception, "Could not pause page {CircuitId} for shutdown; it will show the reconnect dialog.", circuitId),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not pause page {CircuitId} for shutdown; it will show the reconnect dialog.", circuitId);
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
