using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core.Inventory;
using ALWorkbench.Gateway.Core.Policy;
using Microsoft.Extensions.Logging;

namespace ALWorkbench.Gateway.Core;

/// <summary>How <see cref="GatewayRunner.RunAsync"/> ended.</summary>
public enum GatewayRunOutcome
{
    /// <summary>Asked to stop (the service is stopping).</summary>
    Stopped,
    /// <summary>There are no registration settings; nothing to run.</summary>
    NotRegistered,
    /// <summary>
    /// Someone other than administrators can change the program folder, the policy
    /// file or a script it names; the gateway does not start (see <see cref="IGatewayPolicy.Start"/>).
    /// </summary>
    PolicyUnsafe,
    /// An unexpected error ended the loop (a damaged settings file, a key that cannot be
    /// opened, a state file that cannot be written). Logged; the service should exit
    /// with a failure code so Windows' recovery options restart it.
    /// </summary>
    Failed,
}

/// <summary>Where the runner keeps per-command files and how it describes itself.</summary>
/// <param name="WorkDirectory">A folder only the service account and Administrators can write; each command's files go in a subfolder, removed when it ends.</param>
/// <param name="MachineName">This computer's name, sent with every heartbeat.</param>
/// <param name="Version">The gateway program's version.</param>
public sealed record GatewayRunnerOptions(string WorkDirectory, string MachineName, string Version)
{
    public static readonly TimeSpan DefaultResultGrace = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a result may still take to arrive once the service is asked to stop.
    /// Must stay inside the host's shutdown timeout. A result that does not make it is
    /// kept on disk and sent on the next start.
    /// </summary>
    public TimeSpan ResultGrace { get; init; } = DefaultResultGrace;
}

/// <summary>
/// The service's main loop: heartbeat every 60 seconds, long-poll for the next
/// command while approved, run one command at a time, report its progress and
/// result. One loop rather than several, so the order is plain: the first heartbeat
/// (which reports commands a restart cut short) always goes before the first poll,
/// and heartbeats keep going while a command runs, because a data upgrade can take
/// a long time and a command is only kept alive while heartbeats list it. See
/// <c>.design/on-prem-gateway.md</c>, "Connection model" and "Commands".
///
/// <para>When AL Workbench cannot be reached it backs off (<see cref="Backoff"/>).
/// While the gateway waits for approval it does not poll at all, only heartbeats,
/// and polls again after the first heartbeat that says it is approved. A 401 (revoked,
/// or this computer's clock far off) does not stop it: it logs an error with what to
/// check and keeps trying on the same back-off, so a drifted clock never leaves the
/// customer with a dead service. A 426 (this gateway is older than AL Workbench accepts)
/// is handled the same way, with a line that says how to update.</para>
/// </summary>
public sealed class GatewayRunner
{
    /// <summary>Attempts at downloading one file before the command fails.</summary>
    public const int DownloadAttempts = 3;

    /// <summary>An empty long-poll that answered sooner than this is followed by a wait, so polls are never back to back.</summary>
    public static readonly TimeSpan MinimumEmptyPoll = TimeSpan.FromSeconds(2);

    private readonly HttpClient _http;
    private readonly IGatewaySettingsStore _settings;
    private readonly ISigningKeyStore _keys;
    private readonly IRunOnceStore _runOnce;
    private readonly ICommandExecutor _executor;
    private readonly IGatewayPolicy _policy;
    private readonly IGatewayClock _clock;
    private readonly ILogger _logger;
    private readonly GatewayRunnerOptions _options;
    private readonly Random? _random;
    private readonly GatewayInventory? _inventory;
    private readonly RestartGroup.StoppedTierRecovery? _recovery;

    private readonly Lock _lock = new();
    private readonly HashSet<long> _running = [];

    /// <summary>
    /// Test runs in progress. They run beside the loop's one command, because a run keeps a
    /// container busy for many minutes and touches no service tier; how many run at once is
    /// the test host's own limit, which the verb enforces, and AL Workbench sends no more.
    /// </summary>
    private readonly List<Task> _sideCommands = [];
    private readonly List<long> _interrupted = [];
    private bool? _approved;
    private string _fingerprint = string.Empty;
    private long _policySentVersion = -1;

    /// <summary>The policy version the latest inventory round read with; -1 before the first.</summary>
    private long _inventoryPolicyVersion = -1;
    private long? _policySentAt;
    /// <summary>When the last round of inventory ended (monotonic); null when one is due now.</summary>
    private long? _inventoryAt;
    /// <summary>How long after <see cref="_inventoryAt"/> the next round is due.</summary>
    private TimeSpan _inventoryWait = GatewayInventoryLimits.Interval;

    /// <summary>After a round that could not be sent, the next try comes this much sooner than the usual interval.</summary>
    public static readonly TimeSpan InventoryRetry = TimeSpan.FromMinutes(2);

    public GatewayRunner(
        HttpClient http,
        IGatewaySettingsStore settings,
        ISigningKeyStore keys,
        IRunOnceStore runOnce,
        ICommandExecutor executor,
        IGatewayPolicy policy,
        IGatewayClock clock,
        ILogger logger,
        GatewayRunnerOptions options,
        Random? random = null,
        GatewayInventory? inventory = null,
        RestartGroup.StoppedTierRecovery? recovery = null)
    {
        _recovery = recovery;
        _http = http;
        _settings = settings;
        _keys = keys;
        _runOnce = runOnce;
        _executor = executor;
        _policy = policy;
        _clock = clock;
        _logger = logger;
        _options = options;
        _random = random;
        _inventory = inventory;
    }

    /// <summary>
    /// Runs until <paramref name="ct"/> is cancelled, or returns at once when there is
    /// nothing registered. Never throws: an unexpected error is logged and returned as
    /// <see cref="GatewayRunOutcome.Failed"/>, so the service can exit with a failure
    /// code rather than stop as if asked to.
    /// </summary>
    public async Task<GatewayRunOutcome> RunAsync(CancellationToken ct)
    {
        try
        {
            return await RunCoreAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return GatewayRunOutcome.Stopped;
        }
        catch (Exception ex)
        {
            _logger.Failed(ex, ex.Message);
            return GatewayRunOutcome.Failed;
        }
    }

    private async Task<GatewayRunOutcome> RunCoreAsync(CancellationToken ct)
    {
        var settings = _settings.Load();
        if (settings is null || settings.GatewayId == 0 || string.IsNullOrEmpty(settings.KeyName))
        {
            _logger.NotRegistered();
            return GatewayRunOutcome.NotRegistered;
        }
        _fingerprint = settings.KeyFingerprint;
        ClearLeftoverWork();
        // The policy source logs what is wrong, in words for customer IT.
        if (_policy.Start().Count > 0) return GatewayRunOutcome.PolicyUnsafe;
        // Service tiers a restart group stopped and the last run never started again
        // (#1368): started before any command, and their command reported as failed.
        if (_recovery is not null) await _recovery.RecoverAsync(_policy.InForce).ConfigureAwait(false);
        // Results that finished before the last stop but never arrived: listed as
        // running until they are posted, not reported as interrupted.
        var savedResults = _runOnce.PendingResults();
        lock (_lock)
        {
            _interrupted.Clear();
            _interrupted.AddRange(_runOnce.Unfinished());
            _running.UnionWith(savedResults.Keys);
        }

        using var client = new WorkbenchClient(_http, settings, _keys, _clock);
        using var commandStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var backoff = new Backoff(_random);
        long? lastHeartbeat = null;
        Task? running = null;

        TimeSpan UntilHeartbeat() => lastHeartbeat is null
            ? TimeSpan.Zero
            : GatewayProtocol.HeartbeatInterval - _clock.Elapsed(lastHeartbeat.Value);

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                ReapSideCommands();
                try
                {
                    if (UntilHeartbeat() <= TimeSpan.Zero)
                    {
                        var answer = await HeartbeatAsync(client, ct).ConfigureAwait(false);
                        lastHeartbeat = _clock.Timestamp();
                        Reached(backoff);
                        SetApproved(answer.Approved, settings);
                    }

                    if (running is not null)
                    {
                        if (!running.IsCompleted) await WaitForAsync(running, UntilHeartbeat(), ct).ConfigureAwait(false);
                        if (running.IsCompleted)
                        {
                            var finished = running;
                            running = null;
                            try
                            {
                                await finished.ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                            {
                                // The command stays "started, not finished": AL Workbench fails it
                                // once heartbeats stop listing it, and it is never run again.
                                _logger.LogError(ex, "A command ended with an unexpected error in the gateway.");
                            }
                        }
                        continue;
                    }

                    if (_approved != true)
                    {
                        // Waiting for an Admin: no polling, only the heartbeat, which
                        // says when approval has come.
                        await _clock.Delay(UntilHeartbeat(), ct).ConfigureAwait(false);
                        continue;
                    }

                    if (savedResults.Count > 0)
                    {
                        // Before taking anything new: these commands are done, AL Workbench
                        // only has to hear how they ended.
                        running = PostSavedResultsAsync(client, savedResults, commandStop.Token);
                        savedResults = new Dictionary<long, GatewayCommandResultRequest>();
                        continue;
                    }

                    if (_inventory is not null && InventoryDue())
                    {
                        // At start, every 15 minutes, and after each command: read
                        // the tiers, one at a time like a command, with heartbeats going on.
                        running = RunScheduledInventoryAsync(client, commandStop.Token);
                        continue;
                    }

                    var polledAt = _clock.Timestamp();
                    var command = await client.NextCommandAsync(ct).ConfigureAwait(false);
                    var receivedAt = _clock.Timestamp();
                    Reached(backoff);
                    if (command is not null && command.Verb == GatewayVerb.RunTests)
                    {
                        _sideCommands.Add(HandleCommandAsync(client, command, receivedAt, commandStop.Token));
                    }
                    else if (command is not null)
                    {
                        running = HandleCommandAsync(client, command, receivedAt, commandStop.Token);
                    }
                    else if (_clock.Elapsed(polledAt) < MinimumEmptyPoll)
                    {
                        // The workbench holds an empty poll for 30 seconds. One that comes
                        // back at once (a proxy that does not wait, say) must not turn the
                        // loop into a stream of requests.
                        await _clock.Delay(MinimumEmptyPoll - _clock.Elapsed(polledAt), ct).ConfigureAwait(false);
                    }
                }
                catch (GatewayNotApprovedException)
                {
                    SetApproved(false, settings);
                }
                catch (GatewayCredentialRefusedException ex)
                {
                    // One error line per attempt, and the attempts follow the back-off, so a
                    // gateway left refused for days writes a line every five minutes, not a flood.
                    var wait = backoff.Next();
                    _logger.CredentialRefused(ex.Message, (int)Math.Ceiling(wait.TotalSeconds));
                    await _clock.Delay(wait, ct).ConfigureAwait(false);
                }
                catch (GatewayOutdatedException ex)
                {
                    // Like a refused credential: not a reason to stop. Customer IT updates
                    // the program, which restarts the service; until then one line per
                    // attempt says what to do, at most every five minutes.
                    var wait = backoff.Next();
                    _logger.Outdated(_options.Version, ex.Message, (int)Math.Ceiling(wait.TotalSeconds));
                    await _clock.Delay(wait, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is WorkbenchUnreachableException or WorkbenchRefusedException)
                {
                    var wait = backoff.Next();
                    _logger.Unreachable(ex.Message, (int)Math.Ceiling(wait.TotalSeconds));
                    await _clock.Delay(wait, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await commandStop.CancelAsync().ConfigureAwait(false);
            foreach (var side in _sideCommands)
            {
                try
                {
                    await side.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected while stopping.
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "A command ended with an unexpected error in the gateway.");
                }
            }
            _sideCommands.Clear();
            if (running is not null)
            {
                // A command cut short stays "started, not finished" in the run-once
                // store, and the next start reports it as interrupted; one that finished
                // has its result saved, and the next start sends that.
                try
                {
                    await running.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected while stopping.
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "A command ended with an unexpected error in the gateway.");
                }
            }
        }
    }

    /// <summary>Forgets test runs that have ended, logging any that ended with an error the run itself did not catch.</summary>
    private void ReapSideCommands()
    {
        for (var i = _sideCommands.Count - 1; i >= 0; i--)
        {
            var side = _sideCommands[i];
            if (!side.IsCompleted) continue;
            _sideCommands.RemoveAt(i);
            if (side.Exception is { } ex)
            {
                // As for the loop's own command: it stays "started, not finished" and AL
                // Workbench fails it once heartbeats stop listing it.
                _logger.LogError(ex.GetBaseException(), "A command ended with an unexpected error in the gateway.");
            }
        }
    }

    /// <summary>Sends results saved before the last stop, then forgets them.</summary>
    private async Task PostSavedResultsAsync(WorkbenchClient client, IReadOnlyDictionary<long, GatewayCommandResultRequest> results, CancellationToken ct)
    {
        await Task.Yield();
        foreach (var (id, result) in results)
        {
            await ReportAsync(client, id, result, ct).ConfigureAwait(false);
            _runOnce.MarkFinished(id);
            lock (_lock) _running.Remove(id);
            _logger.ResultReportedLate(id);
        }
    }

    private async Task<GatewayHeartbeatResponse> HeartbeatAsync(WorkbenchClient client, CancellationToken ct)
    {
        List<long> running;
        List<long> interrupted;
        lock (_lock)
        {
            running = _running.Order().ToList();
            interrupted = _interrupted.ToList();
        }
        // The policy goes with the first heartbeat, after it changed, and every
        // fifteen minutes; the other heartbeats stay a few hundred bytes.
        var policy = _policy.Refresh();
        var sendPolicy = policy.Version != _policySentVersion
            || _policySentAt is null
            || _clock.Elapsed(_policySentAt.Value) >= GatewayPolicyReport.ResendInterval;
        var answer = await client.HeartbeatAsync(new GatewayHeartbeatRequest
        {
            Version = _options.Version,
            MachineName = _options.MachineName,
            RunningCommandIds = running,
            InterruptedCommandIds = interrupted,
            Policy = sendPolicy ? policy.Report : null,
        }, ct).ConfigureAwait(false);
        // AL Workbench keeps a pending gateway's policy out of what Admins build settings
        // from, so it is sent again with every heartbeat until one is answered as approved.
        if (sendPolicy && answer.Approved)
        {
            // An edited gateway.toml can list a tier the last round did not read, or
            // stop listing one: read them again now rather than at the next round,
            // unless a round already ran on this version.
            if (_policySentVersion != -1 && policy.Version != _policySentVersion && policy.Version != Volatile.Read(ref _inventoryPolicyVersion)) RequestInventory();
            _policySentVersion = policy.Version;
            _policySentAt = _clock.Timestamp();
        }

        // AL Workbench only applies the lists for an approved gateway, so a pending one
        // keeps reporting them until a heartbeat is answered as approved. Then AL
        // Workbench has them: it fails each one and never sends it again.
        if (!answer.Approved) return answer;
        foreach (var id in interrupted)
        {
            _runOnce.MarkFinished(id);
            _logger.CommandInterrupted(id);
        }
        lock (_lock) _interrupted.RemoveAll(interrupted.Contains);
        return answer;
    }

    private void SetApproved(bool approved, GatewaySettings settings)
    {
        if (_approved == approved) return;
        _approved = approved;
        if (approved) _logger.Approved(settings.WorkbenchUrl, settings.GatewayId);
        else _logger.WaitingForApproval(_fingerprint);
    }

    private void Reached(Backoff backoff)
    {
        if (backoff.Failures > 0) _logger.Reconnected(backoff.Failures);
        backoff.Reset();
    }

    /// <summary>Waits for the command to finish, or until the next heartbeat is due, whichever is first.</summary>
    private async Task WaitForAsync(Task running, TimeSpan timeout, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = _clock.Delay(timeout, wait.Token);
        await Task.WhenAny(running, delay).ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private static string Requester(GatewayCommandMessage command)
    {
        var who = string.IsNullOrWhiteSpace(command.RequestedBy) ? "AL Workbench (no person named)" : command.RequestedBy;
        return command.StartedByAgent ? who + " through an AI assistant" : who;
    }

    private async Task HandleCommandAsync(WorkbenchClient client, GatewayCommandMessage command, long receivedAt, CancellationToken ct)
    {
        // Leave the loop's turn before doing any work, so the loop sees a running task.
        await Task.Yield();
        var verb = GatewayVerbs.ToWire(command.Verb);
        var who = Requester(command);

        if (_runOnce.HasStarted(command.Id))
        {
            const string replayed = "This gateway already started this command once, and never runs a command twice.";
            _logger.CommandRefused(command.Id, verb, who, replayed);
            await ReportAsync(client, command.Id, ToRequest(GatewayCommandOutcome.Failure(replayed)), ct).ConfigureAwait(false);
            return;
        }

        // Counted from when the answer arrived, by this computer's own monotonic
        // clock: the two clocks are never compared.
        var left = TimeSpan.FromSeconds(command.SecondsLeft) - _clock.Elapsed(receivedAt);
        if (command.SecondsLeft <= 0 || left <= TimeSpan.Zero)
        {
            const string expired = "The command's time to start ran out before the gateway could start it. Nothing was changed.";
            _runOnce.MarkStarted(command.Id);
            _logger.CommandRefused(command.Id, verb, who, expired);
            await SaveAndReportAsync(client, command.Id, GatewayCommandOutcome.Failure(expired), ct).ConfigureAwait(false);
            _runOnce.MarkFinished(command.Id);
            return;
        }

        // The customer's own policy file, whatever AL Workbench sent: checked before a
        // file is downloaded or the verb sees the command.
        var decision = _policy.Check(command);
        if (!decision.Allowed)
        {
            var reason = decision.Reason ?? "Not allowed by the customer's gateway settings.";
            _runOnce.MarkStarted(command.Id);
            _logger.CommandRefused(command.Id, verb, who, reason);
            await SaveAndReportAsync(client, command.Id, GatewayCommandOutcome.Failure(reason + " Nothing was changed."), ct).ConfigureAwait(false);
            _runOnce.MarkFinished(command.Id);
            return;
        }

        // On disk before anything is done for the command.
        _runOnce.MarkStarted(command.Id);
        lock (_lock) _running.Add(command.Id);
        _logger.CommandStarted(command.Id, verb, who);
        var folder = Path.Combine(_options.WorkDirectory, command.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            using var batcher = new ProgressBatcher((lines, sequence, t) => client.PostProgressAsync(command.Id, lines, sequence, t), _clock, _logger);
            using var verbStop = CancellationTokenSource.CreateLinkedTokenSource(ct, batcher.Closed);
            using var pumpStop = new CancellationTokenSource();
            var pump = batcher.RunAsync(pumpStop.Token, ct);
            // The downloaded files stay open, deny-write and deny-delete, from their
            // hash check until the verb has finished: what was checked is what runs.
            var held = new List<FileStream>();
            GatewayCommandOutcome outcome;
            try
            {
                var (files, refusal) = await DownloadFilesAsync(client, command, folder, held, verbStop.Token, ct).ConfigureAwait(false);
                var context = new GatewayCommandContext(command, files, batcher.Add,
                    _inventory is null ? null : (tier, token) => RefreshTierAsync(client, tier, batcher.Add, token));
                outcome = refusal ?? await ExecuteAsync(client, context, verbStop.Token, ct).ConfigureAwait(false);
            }
            finally
            {
                foreach (var file in held) await file.DisposeAsync().ConfigureAwait(false);
                await pumpStop.CancelAsync().ConfigureAwait(false);
                try
                {
                    await pump.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Stopping mid-post: the lines go, the result still matters.
                }
            }

            // The verb has finished: from here a stop must not lose its result. The last
            // lines are sent only while not stopping; the result is kept on disk and
            // sent within the grace period, or on the next start.
            if (!ct.IsCancellationRequested)
            {
                try
                {
                    await batcher.DrainAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // As above.
                }
            }

            if (batcher.Closed.IsCancellationRequested)
            {
                _logger.CommandFailed(command.Id, verb, who, "AL Workbench closed the command while it was running (it expired or was failed there).");
            }
            else
            {
                await SaveAndReportAsync(client, command.Id, outcome, ct).ConfigureAwait(false);
                if (outcome.Succeeded) _logger.CommandSucceeded(command.Id, verb, who);
                else _logger.CommandFailed(command.Id, verb, who, outcome.FailureMessage ?? "No reason given.");
            }
            _runOnce.MarkFinished(command.Id);
            // Whatever the verb did, the tiers may look different now: read them
            // again before the next poll. A refresh has just read them.
            if (command.Verb is not (GatewayVerb.RefreshInventory or GatewayVerb.RunTests)) RequestInventory();
        }
        finally
        {
            lock (_lock) _running.Remove(command.Id);
            TryDelete(folder);
        }
    }

    private async Task<GatewayCommandOutcome> ExecuteAsync(WorkbenchClient client, GatewayCommandContext context, CancellationToken verbStop, CancellationToken ct)
    {
        try
        {
            if (context.Command.Verb == GatewayVerb.RefreshInventory && _inventory is not null)
            {
                return await RunCommandedInventoryAsync(client, context, verbStop).ConfigureAwait(false);
            }
            return await _executor.ExecuteAsync(context, verbStop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (verbStop.IsCancellationRequested)
        {
            return GatewayCommandOutcome.Failure("Stopped because AL Workbench closed the command.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Command {CommandId} hit an unexpected error.", context.Command.Id);
            return GatewayCommandOutcome.Failure($"The gateway hit an unexpected error: {ex.Message}");
        }
    }

    private bool InventoryDue()
    {
        lock (_lock) return _inventoryAt is not { } at || _clock.Elapsed(at) >= _inventoryWait;
    }

    private void RequestInventory()
    {
        lock (_lock) _inventoryAt = null;
    }

    private void InventoryDone(TimeSpan wait)
    {
        lock (_lock)
        {
            _inventoryAt = _clock.Timestamp();
            _inventoryWait = wait;
        }
    }

    /// <summary>
    /// The gateway's own round of inventory. Not a command: nothing is recorded as
    /// started, and a round that cannot be sent is simply tried again a little later.
    /// Skipped while someone other than administrators can change the gateway's files,
    /// when nothing may be read at all.
    /// </summary>
    private async Task RunScheduledInventoryAsync(WorkbenchClient client, CancellationToken ct)
    {
        await Task.Yield();
        var snapshot = _policy.Refresh();
        Volatile.Write(ref _inventoryPolicyVersion, snapshot.Version);
        if (snapshot.Report.State == GatewayPolicyStates.Unsafe)
        {
            InventoryDone(GatewayInventoryLimits.Interval);
            return;
        }
        var inForce = _policy.InForce;
        if (!IsInForce(snapshot, inForce))
        {
            InventoryDone(GatewayInventoryLimits.Interval);
            _logger.InventorySkipped();
            return;
        }
        try
        {
            var summary = await _inventory!.RunAsync(inForce, null, client.PostInventoryAsync, null, ct).ConfigureAwait(false);
            InventoryDone(GatewayInventoryLimits.Interval);
            _logger.InventorySent(summary.Read, summary.Failed);
            foreach (var refused in summary.Refused) _logger.InventoryRefused(refused);
        }
        catch (Exception ex) when (ex is WorkbenchUnreachableException or WorkbenchRefusedException or GatewayNotApprovedException
                                   or GatewayCredentialRefusedException or GatewayOutdatedException or CommandClosedException)
        {
            InventoryDone(InventoryRetry);
            _logger.InventoryNotSent(ex.Message, (int)InventoryRetry.TotalMinutes);
        }
    }

    /// <summary>
    /// Whether a policy is really in force. <see cref="GatewayPolicy.Empty"/> stands for
    /// none (no file, or a broken one with no earlier good version); reporting it would
    /// send an empty roster and have AL Workbench mark every tier missing. A valid file
    /// that lists no tiers is a policy of its own, and its empty roster is meant.
    /// </summary>
    private static bool IsInForce(PolicySnapshot snapshot, GatewayPolicy inForce) =>
        snapshot.Report.State is not (GatewayPolicyStates.Missing or GatewayPolicyStates.Unsafe)
        && !ReferenceEquals(inForce, GatewayPolicy.Empty);

    /// <summary>
    /// <c>refresh-inventory</c>: the policy check has already allowed it. Reads the tier
    /// the command names, or every readable tier when it names none, and sends each as
    /// the scheduled round does; the command's result counts what was read.
    /// </summary>
    private async Task<GatewayCommandOutcome> RunCommandedInventoryAsync(WorkbenchClient client, GatewayCommandContext context, CancellationToken ct)
    {
        var target = PolicyRequest.FromCommand(context.Command, out _)?.Target;
        var inForce = _policy.InForce;
        if (!IsInForce(_policy.Refresh(), inForce))
        {
            return GatewayCommandOutcome.Failure(
                "The gateway has no settings in force (gateway.toml is missing, or has mistakes and there is no earlier good version), so it read nothing. Ask the customer's IT to fix gateway.toml.");
        }
        InventoryRunSummary summary;
        try
        {
            summary = await _inventory!.RunAsync(inForce, target, client.PostInventoryAsync, context.Progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WorkbenchUnreachableException or WorkbenchRefusedException or GatewayNotApprovedException
                                   or GatewayCredentialRefusedException or GatewayOutdatedException or CommandClosedException)
        {
            return GatewayCommandOutcome.Failure($"The gateway read the service tiers but could not send what it read to AL Workbench: {ex.Message}");
        }
        if (target is null) InventoryDone(GatewayInventoryLimits.Interval);
        foreach (var refused in summary.Refused) _logger.InventoryRefused(refused);
        var result = new JsonObject { ["read"] = summary.Read, ["failed"] = summary.Failed, ["refused"] = summary.Refused.Count };
        if (target is not null && summary.Read + summary.Failed == 0)
        {
            return GatewayCommandOutcome.Failure($"{target} is not a service tier the gateway may read.", result);
        }
        return GatewayCommandOutcome.Success(result);
    }

    /// <summary>
    /// Reads one tier again and sends it, for a verb that changed what the tier reports
    /// (a licence import, #1369) and wants that shown before its result arrives. Null when
    /// it went through; otherwise why not, in a sentence. A refusal or an unreachable
    /// AL Workbench is answered, never thrown: the loop reads every tier again after the
    /// command anyway, so the verb only says so.
    /// </summary>
    private async Task<string?> RefreshTierAsync(WorkbenchClient client, TierRef tier, Action<string> progress, CancellationToken ct)
    {
        var inForce = _policy.InForce;
        if (!IsInForce(_policy.Refresh(), inForce))
        {
            return "The gateway has no settings in force, so it read nothing.";
        }
        InventoryRunSummary summary;
        try
        {
            summary = await _inventory!.RunAsync(inForce, tier, client.PostInventoryAsync, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WorkbenchUnreachableException or WorkbenchRefusedException or GatewayNotApprovedException
                                   or GatewayCredentialRefusedException or GatewayOutdatedException or CommandClosedException)
        {
            return $"The gateway read {tier} but could not send it to AL Workbench: {ex.Message}";
        }
        foreach (var refused in summary.Refused) _logger.InventoryRefused(refused);
        if (summary.Refused.Count > 0) return $"AL Workbench did not take what was read from {tier}.";
        if (summary.Read == 0)
        {
            return summary.Failed > 0 ? $"The gateway could not read {tier}." : $"{tier} is not a service tier the gateway may read.";
        }
        return null;
    }

    /// <summary>
    /// Downloads each file and checks its SHA-256. Any mismatch fails the command
    /// before the verb sees a single file: a swapped or damaged file is never run.
    /// Each file is opened read-only, sharing read only, before it is hashed, and the
    /// handle goes into <paramref name="held"/> for the caller to close once the verb
    /// is done; on Windows nothing can then change or delete the file between the
    /// check and its use.
    /// </summary>
    private async Task<(Dictionary<long, string> Files, GatewayCommandOutcome? Refusal)> DownloadFilesAsync(
        WorkbenchClient client, GatewayCommandMessage command, string folder, List<FileStream> held,
        CancellationToken verbStop, CancellationToken ct)
    {
        var files = new Dictionary<long, string>();
        if (command.Files.Count == 0) return (files, null);
        // AL Workbench caps an upload at 50 MB; anything far past that is not a file it
        // would send, and filling the disk is not something a server should be able to do.
        if (command.Files.FirstOrDefault(f => f.Size is < 0 or > MaxFileBytes) is not null
            || command.Files.Sum(f => f.Size) > MaxCommandBytes)
        {
            var which = command.Files.FirstOrDefault(f => f.Size is < 0 or > MaxFileBytes)?.Name;
            return (files, GatewayCommandOutcome.Failure(which is null
                ? $"The command's files add up to more than the gateway accepts ({MaxCommandBytes / 1024 / 1024} MB). Nothing was run."
                : $"The file '{which}' is larger than the gateway accepts ({MaxFileBytes / 1024 / 1024} MB). Nothing was run."));
        }
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var file in command.Files)
            {
                var path = Path.Combine(folder, $"{file.Id}-{SafeFileName(file.Name)}");
                var downloaded = await DownloadOneAsync(client, command.Id, file, path, verbStop).ConfigureAwait(false);
                if (downloaded is not null) return (files, downloaded);

                var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                held.Add(locked);
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(locked, verbStop).ConfigureAwait(false));
                locked.Position = 0;
                if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    held.Remove(locked);
                    await locked.DisposeAsync().ConfigureAwait(false);
                    File.Delete(path);
                    return (files, GatewayCommandOutcome.Failure(
                        $"The file '{file.Name}' that arrived is not the one AL Workbench sent: its SHA-256 does not match. Nothing was run."));
                }
                files[file.Id] = path;
            }
            return (files, null);
        }
        catch (OperationCanceledException) when (verbStop.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return (files, GatewayCommandOutcome.Failure("Stopped because AL Workbench closed the command. Nothing was run."));
        }
    }

    /// <summary>Null when the file is on disk at its declared size; otherwise the outcome to fail the command with.</summary>
    private async Task<GatewayCommandOutcome?> DownloadOneAsync(WorkbenchClient client, long commandId, GatewayCommandFileMessage file, string path, CancellationToken ct)
    {
        var backoff = new Backoff(_random);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                long size;
                await using (var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    size = await client.DownloadFileAsync(commandId, file.Id, target, file.Size, ct).ConfigureAwait(false);
                }
                if (size != file.Size)
                {
                    File.Delete(path);
                    return GatewayCommandOutcome.Failure(
                        $"The file '{file.Name}' that arrived is not the one AL Workbench sent: it is {(size < 0 ? "larger" : "smaller")} than expected. Nothing was run.");
                }
                return null;
            }
            catch (Exception ex) when ((ex is WorkbenchUnreachableException or GatewayCredentialRefusedException) && attempt < DownloadAttempts)
            {
                _logger.LogWarning("Downloading '{File}' for command {CommandId} failed ({Reason}); trying again.", file.Name, commandId, ex.Message);
                await _clock.Delay(backoff.Next(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WorkbenchUnreachableException or WorkbenchRefusedException or GatewayNotApprovedException
                                       or GatewayCredentialRefusedException or GatewayOutdatedException)
            {
                return GatewayCommandOutcome.Failure($"Could not download '{file.Name}': {ex.Message} Nothing was run.");
            }
        }
    }

    private static GatewayCommandResultRequest ToRequest(GatewayCommandOutcome outcome) => new()
    {
        Succeeded = outcome.Succeeded,
        Result = outcome.Result,
        FailureMessage = outcome.Succeeded ? null : outcome.FailureMessage ?? "The command failed.",
    };

    /// <summary>
    /// Saves the result, then posts it. A stop (<paramref name="ct"/>) does not cut the
    /// post off at once: it gets <see cref="GatewayRunnerOptions.ResultGrace"/> more.
    /// If even that is not enough the result stays saved and the next start sends it.
    /// </summary>
    private async Task SaveAndReportAsync(WorkbenchClient client, long commandId, GatewayCommandOutcome outcome, CancellationToken ct)
    {
        var request = ToRequest(outcome);
        _runOnce.SaveResult(commandId, request);
        using var report = new CancellationTokenSource();
        using var stopping = ct.Register(() => report.CancelAfter(_options.ResultGrace));
        await ReportAsync(client, commandId, request, report.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Posts the result, retrying while AL Workbench cannot be reached: the result is
    /// the one report that must arrive. A 409 means AL Workbench already closed the
    /// command, which is logged and accepted.
    /// </summary>
    private async Task ReportAsync(WorkbenchClient client, long commandId, GatewayCommandResultRequest request, CancellationToken ct)
    {
        var backoff = new Backoff(_random);
        while (true)
        {
            try
            {
                await client.PostResultAsync(commandId, request, ct).ConfigureAwait(false);
                return;
            }
            catch (CommandClosedException ex)
            {
                _logger.LogWarning("AL Workbench had already closed command {CommandId}: {Reason}", commandId, ex.Message);
                return;
            }
            catch (WorkbenchRefusedException ex)
            {
                _logger.LogError("AL Workbench refused the result of command {CommandId}: {Reason}", commandId, ex.Message);
                return;
            }
            catch (Exception ex) when (ex is WorkbenchUnreachableException or GatewayCredentialRefusedException
                                       or GatewayNotApprovedException or GatewayOutdatedException)
            {
                // Not approved: the key was replaced and an Admin has not approved the new
                // one yet. Outdated: AL Workbench was updated past this gateway's version
                // while the command ran. Either way the result waits rather than being
                // lost; it is saved, so an updated gateway sends it on its first start.
                var wait = backoff.Next();
                _logger.LogWarning("Could not report the result of command {CommandId} ({Reason}); trying again in {Seconds} seconds.",
                    commandId, ex.Message, (int)Math.Ceiling(wait.TotalSeconds));
                await _clock.Delay(wait, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The most one downloaded file may be.</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    /// <summary>The most all of one command's files may add up to.</summary>
    public const long MaxCommandBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// The file's own name with anything Windows would not accept replaced, and never a path.
    /// Square brackets go too: PowerShell's <c>-Path</c> reads them as a wildcard.
    /// </summary>
    public static string SafeFileName(string name)
    {
        var leaf = Path.GetFileName(name.Replace('\\', '/'));
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '|', '?', '*', '/', '\\', '[', ']']).ToHashSet();
        var safe = new string(leaf.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim('.', ' ');
        if (safe.Length > 100) safe = safe[^100..];
        return safe.Length == 0 ? "file" : safe;
    }

    /// <summary>
    /// A command's folder is deleted when it ends, but not when the service was killed in
    /// the middle of one. No command runs yet at this point, so whatever is there is left
    /// over, and it may hold a licence file.
    /// </summary>
    private void ClearLeftoverWork()
    {
        if (!Directory.Exists(_options.WorkDirectory)) return;
        foreach (var folder in Directory.EnumerateDirectories(_options.WorkDirectory)) TryDelete(folder);
    }

    private void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not remove the working folder {Folder}: {Reason}", folder, ex.Message);
        }
    }
}
