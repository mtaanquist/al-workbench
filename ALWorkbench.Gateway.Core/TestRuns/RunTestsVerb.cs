using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core.Policy;
using ALWorkbench.Gateway.Core.PowerShell;
using ALWorkbench.Gateway.Core.PublishInstall;
using Microsoft.Extensions.Logging;

namespace ALWorkbench.Gateway.Core.TestRuns;

/// <summary>Timings a test run waits on, so the tests can shorten them.</summary>
public sealed record TestRunTimings
{
    /// <summary>How long a container may take to say it is ready. The first start of a version downloads it.</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>How often the container's state and output are read while it starts.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan InspectTimeout { get; init; } = TimeSpan.FromMinutes(15);

    public TimeSpan PublishTimeout { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>How long a run waits for a free container slot before it gives up.</summary>
    public TimeSpan SlotTimeout { get; init; } = TimeSpan.FromHours(2);
}

/// <summary>
/// <c>run-tests</c>: starts a fresh Business Central container for the command's artifact,
/// imports the licence, publishes Microsoft's test framework from the artifact and then the
/// command's apps, runs the test apps' test codeunits with <c>al runtests</c>, and removes the
/// container whatever happened. Touches no service tier. See <c>.design/test-pipelines.md</c>,
/// "The run-tests command".
///
/// <para>The command succeeds when the tests ran, whatever they found; it fails when they
/// could not be run, and its result says which step it reached.</para>
/// </summary>
public sealed class RunTestsVerb : ICommandExecutor
{
    /// <summary>The server's line when it is ready, as Business Central's container image prints it.</summary>
    public const string ReadyLine = "Ready for connections!";

    /// <summary>The development endpoint's port inside a Business Central container.</summary>
    public const int DevelopmentPort = 7049;

    public const string UserName = "admin";

    private readonly IGatewayPolicy _policy;
    private readonly IContainerHost _containers;
    private readonly IAlToolSource _alTools;
    private readonly IAlTestRunner _runner;
    private readonly IGatewayClock _clock;
    private readonly ILogger _logger;
    private readonly string _workFolder;
    private readonly TestRunTimings _timings;

    private readonly Lock _lock = new();
    private readonly HashSet<long> _active = [];
    private int _inContainer;

    /// <param name="workFolder">Where each run's shared folder is made; the gateway's work folder.</param>
    public RunTestsVerb(
        IGatewayPolicy policy,
        IContainerHost containers,
        IAlToolSource alTools,
        IAlTestRunner runner,
        IGatewayClock clock,
        ILogger logger,
        string workFolder,
        TestRunTimings? timings = null)
    {
        _policy = policy;
        _containers = containers;
        _alTools = alTools;
        _runner = runner;
        _clock = clock;
        _logger = logger;
        _workFolder = workFolder;
        _timings = timings ?? new TestRunTimings();
    }

    /// <summary>The commands this gateway is running tests for now: the clean-up leaves their containers alone.</summary>
    public IReadOnlySet<long> Active
    {
        get
        {
            lock (_lock) return _active.ToHashSet();
        }
    }

    public async Task<GatewayCommandOutcome> ExecuteAsync(GatewayCommandContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var command = context.Command;
        var host = _policy.InForce.TestHost;
        if (host is null)
        {
            return Failed(GatewayTestRunSteps.Prepare, "This gateway is not a test host (gateway.toml has no [test_host] section).");
        }
        var parameters = GatewayRunTestsParameters.FromCommand(command.Parameters, command.Files, out var problem);
        if (parameters is null) return Failed(GatewayTestRunSteps.Prepare, problem ?? "The command does not say what to test.");

        lock (_lock) _active.Add(command.Id);
        try
        {
            return await RunAsync(context, parameters, host, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _active.Remove(command.Id);
        }
    }

    private async Task<GatewayCommandOutcome> RunAsync(GatewayCommandContext context, GatewayRunTestsParameters parameters, PolicyTestHost host, CancellationToken ct)
    {
        var command = context.Command;
        var progress = context.Progress;

        // 1. The command's apps, read from the files themselves.
        var byName = command.Files.ToDictionary(f => f.Name, f => f.Id, StringComparer.Ordinal);
        var apps = new List<(GatewayRunTestsApp App, string Path, IReadOnlyList<AppDependency> Dependencies, IReadOnlyList<TestCodeunit> Tests)>();
        foreach (var app in parameters.Apps)
        {
            if (!byName.TryGetValue(app.File, out var fileId) || !context.Files.TryGetValue(fileId, out var path))
            {
                return Failed(GatewayTestRunSteps.Prepare, $"The file {app.File} did not arrive.");
            }
            try
            {
                var info = AppFile.Read(path);
                if (info.Id != Guid.Parse(app.Id) || !AppVersions.TryParse(app.Version, out var version) || info.Version != version)
                {
                    return Failed(GatewayTestRunSteps.Prepare, $"{app.File} is not the app the command says it is ({app.Name} {app.Version}).");
                }
                // Name and publisher come from the file: Business Central syncs and installs by them.
                apps.Add((app with { Name = info.Name, Publisher = info.Publisher }, path, TestAppReader.Dependencies(path), app.IsTest ? TestAppReader.TestCodeunits(path) : []));
            }
            catch (AppFileException ex)
            {
                return Failed(GatewayTestRunSteps.Prepare, $"{app.File} could not be read: {ex.Message}");
            }
        }
        var codeunits = apps.Where(a => a.App.IsTest)
            .SelectMany(a => a.Tests.Select(t => (t.Id, t.Name, AppId: a.App.Id)))
            .GroupBy(t => t.Id).Select(g => g.First()).OrderBy(t => t.Id).ToList();
        if (codeunits.Count == 0)
        {
            return Failed(GatewayTestRunSteps.Prepare, "The test apps have no test codeunits (codeunits with Subtype = Test), so there is nothing to run.");
        }
        progress($"{codeunits.Count} test codeunit(s) in {apps.Count(a => a.App.IsTest)} test app(s); {apps.Count(a => !a.App.IsTest)} other app(s) to publish first.");

        // 2. The AL tool, before a container is started for nothing.
        string altool;
        try
        {
            altool = await _alTools.EnsureAsync(parameters.AlToolVersion, parameters.AlToolSha512, progress, ct).ConfigureAwait(false);
        }
        catch (AlToolException ex)
        {
            return Failed(GatewayTestRunSteps.Prepare, ex.Message);
        }

        // 3. Wait for a slot: the settings file says how many containers this machine runs.
        if (!await WaitForSlotAsync(host, progress, ct).ConfigureAwait(false))
        {
            return Failed(GatewayTestRunSteps.Prepare, $"No test container slot came free within {_timings.SlotTimeout.TotalHours:0} hours.");
        }
        var shared = Path.Combine(_workFolder, $"test-{command.Id.ToString(CultureInfo.InvariantCulture)}");
        // The settings file holds the container's password: a folder of its own, never
        // mounted into the container, removed with the run and by the start-up clear-out.
        var secrets = Path.Combine(_workFolder, $"test-{command.Id.ToString(CultureInfo.InvariantCulture)}-env");
        string? container = null;
        var startTried = false;
        var removed = true;
        var step = GatewayTestRunSteps.StartContainer;
        // The time limit counts from here: waiting for a slot is not the run's own time.
        var limit = TimeSpan.FromMinutes(parameters.TimeoutMinutes);
        var runStarted = _clock.Timestamp();
        using var deadline = new CancellationTokenSource(limit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var outer = ct;
        ct = linked.Token;
        try
        {
            // The folder the container sees as C:\run\my: the apps, the licence, the scripts.
            if (Directory.Exists(shared)) Directory.Delete(shared, recursive: true);
            Directory.CreateDirectory(Path.Combine(shared, "apps"));
            // Copied under names of our own: the command's file names came from app.json.
            for (var i = 0; i < apps.Count; i++) File.Copy(apps[i].Path, Path.Combine(shared, "apps", AppCopyName(i)));
            string? licence = null;
            if (parameters.LicenceFile is { } licenceName && byName.TryGetValue(licenceName, out var licenceId) && context.Files.TryGetValue(licenceId, out var licencePath))
            {
                licence = "licence" + GatewayLicenceFormats.FormatOf(licenceName);
                File.Copy(licencePath, Path.Combine(shared, licence));
            }
            await File.WriteAllTextAsync(Path.Combine(shared, TestContainerScripts.InspectFile), TestContainerScripts.Inspect, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(shared, TestContainerScripts.PublishFile), TestContainerScripts.Publish, ct).ConfigureAwait(false);
            var password = NewPassword();
            Directory.CreateDirectory(secrets);
            var environment = Path.Combine(secrets, "container.env");
            await File.WriteAllLinesAsync(environment, EnvironmentLines(parameters.ArtifactUrl, password, licence), ct).ConfigureAwait(false);
            Directory.CreateDirectory(host.ArtifactCache);

            var spec = new ContainerSpec(
                ContainerName(command.Id),
                host.Image,
                host.Isolation,
                host.Memory,
                new Dictionary<string, string>
                {
                    [TestRunLabels.TestRun] = "1",
                    [TestRunLabels.Command] = command.Id.ToString(CultureInfo.InvariantCulture),
                },
                environment,
                [new ContainerMount(shared, TestContainerScripts.SharedFolder), new ContainerMount(host.ArtifactCache, @"C:\dl")]);
            progress($"Starting a Business Central container ({host.Image}) for {parameters.ArtifactUrl}.");
            var started = _clock.Timestamp();
            try
            {
                startTried = true;
                container = await _containers.StartAsync(spec, ct).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteFile(environment);
            }
            var ready = await WaitForReadyAsync(container, progress, ct).ConfigureAwait(false);
            if (ready is not null) return Failed(step, ready);
            var startSeconds = (int)_clock.Elapsed(started).TotalSeconds;
            progress($"Business Central is ready after {startSeconds} seconds.");

            // 4. What the container has, and what of the test framework has to go in first.
            step = GatewayTestRunSteps.PublishApps;
            var inspect = await ExecScriptAsync(container, TestContainerScripts.InspectFile, _timings.InspectTimeout, ct).ConfigureAwait(false);
            if (inspect.Error is not null) return Failed(step, $"The container could not be read: {inspect.Error}");
            var facts = ReadInspect(inspect.Result!.Value);
            progress($"Business Central {facts.Version} is running as server instance {facts.Instance}.");
            var plan = TestFrameworkPlanner.Plan(apps.Select(a => (Guid.Parse(a.App.Id), a.Dependencies)).ToList(), facts.Published, facts.ArtifactApps);
            if (plan.Missing.Count > 0)
            {
                var names = string.Join(", ", plan.Missing.Select(m => m.Name.Length > 0 ? $"{m.Name} ({m.Id})" : m.Id.ToString()));
                return Failed(step, $"The apps depend on {names}, which neither this Business Central version nor the command provides.", facts.Version);
            }
            var list = plan.Publish.Select(a => new { path = a.Path, name = a.Name, publisher = a.Publisher, version = a.Version.ToString() })
                .Concat(apps.Select((a, i) => new
                {
                    path = TestContainerScripts.SharedFolder + "\\apps\\" + AppCopyName(i),
                    name = a.App.Name,
                    publisher = a.App.Publisher,
                    version = a.App.Version,
                }))
                .ToList();
            await File.WriteAllTextAsync(Path.Combine(shared, TestContainerScripts.PublishListFile), JsonSerializer.Serialize(list), ct).ConfigureAwait(false);
            progress($"Publishing {plan.Publish.Count} test framework app(s) from the artifact, then {apps.Count} app(s) from the build.");
            var publish = await ExecScriptAsync(container, TestContainerScripts.PublishFile, _timings.PublishTimeout, ct, progress).ConfigureAwait(false);
            if (publish.Error is not null) return Failed(step, $"Publishing failed: {publish.Error}", facts.Version);
            if (publish.Result!.Value.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                var app = publish.Result.Value.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                var message = publish.Result.Value.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return Failed(step, $"{app ?? "An app"} could not be published: {message ?? "Business Central gave no reason."}", facts.Version);
            }

            // 5. The tests.
            step = GatewayTestRunSteps.RunTests;
            var address = await _containers.AddressAsync(container, ct).ConfigureAwait(false);
            if (address is null) return Failed(step, "The container has no network address this computer can reach.", facts.Version);
            var groups = Path.Combine(shared, "testgroups.json");
            await File.WriteAllTextAsync(groups, JsonSerializer.Serialize(codeunits.Select(c => new { codeunitId = c.Id })), ct).ConfigureAwait(false);
            progress($"Running {codeunits.Count} test codeunit(s).");
            var testsStarted = _clock.Timestamp();
            var remaining = limit - _clock.Elapsed(runStarted);
            if (remaining <= TimeSpan.Zero) remaining = TimeSpan.FromSeconds(1);
            var outcome = await _runner.RunAsync(altool, new AlTestServer(address, facts.Instance, DevelopmentPort, UserName, password, "default"), groups, remaining, progress, ct).ConfigureAwait(false);
            var testSeconds = (int)_clock.Elapsed(testsStarted).TotalSeconds;
            var summary = AlTestOutput.Read(outcome.StandardOutput);
            if (summary is null)
            {
                var said = Tail(outcome.StandardError.Length > 0 ? outcome.StandardError : outcome.StandardOutput, 20);
                return Failed(step, outcome.TimedOut
                    ? "The tests did not finish in time."
                    : $"The AL test runner gave no results (exit code {outcome.ExitCode}). It said: {said}", facts.Version);
            }

            var names2 = codeunits.ToDictionary(c => c.Id);
            var results = summary.Results
                .Select(r => names2.TryGetValue(r.CodeunitId, out var c) ? r with { CodeunitName = c.Name, AppId = c.AppId } : r)
                .OrderBy(r => r.Status == GatewayTestStatuses.Failed ? 0 : 1)
                .ThenBy(r => r.CodeunitId).ThenBy(r => r.Method, StringComparer.Ordinal)
                .ToList();
            var passed = results.Count(r => r.Status == GatewayTestStatuses.Passed);
            var failed = results.Count(r => r.Status == GatewayTestStatuses.Failed);
            var skipped = results.Count(r => r.Status == GatewayTestStatuses.Skipped);
            progress($"Tests finished in {testSeconds} seconds: {passed} passed, {failed} failed, {skipped} skipped.");
            step = GatewayTestRunSteps.Done;
            removed = await RemoveAsync(container, progress).ConfigureAwait(false);
            container = null;
            startTried = false;
            return GatewayCommandOutcome.Success(new GatewayRunTestsResult
            {
                BcVersion = facts.Version,
                Step = step,
                Passed = passed,
                Failed = failed,
                Skipped = skipped,
                Results = results.Take(GatewayRunTestsLimits.MaxResults).ToList(),
                ResultsCut = results.Count > GatewayRunTestsLimits.MaxResults,
                StartSeconds = startSeconds,
                TestSeconds = testSeconds,
                ContainerRemoved = removed,
            }.ToJson());
        }
        catch (ContainerException ex)
        {
            return Failed(step, ex.Message);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !outer.IsCancellationRequested)
        {
            return Failed(step, $"The test run took longer than {parameters.TimeoutMinutes} minutes and was stopped.");
        }
        finally
        {
            // A docker run that failed or was cut off may still have made the container: remove it by name.
            if (container is not null) await RemoveAsync(container, progress).ConfigureAwait(false);
            else if (startTried) await RemoveAsync(ContainerName(command.Id), progress).ConfigureAwait(false);
            lock (_lock) _inContainer--;
            TryDeleteFolder(shared);
            TryDeleteFolder(secrets);
        }
    }

    /// <summary>
    /// Takes one of the host's container slots, waiting while all are in use. The slot is
    /// given back in <see cref="RunAsync"/>'s <c>finally</c>.
    /// </summary>
    private async Task<bool> WaitForSlotAsync(PolicyTestHost host, Action<string> progress, CancellationToken ct)
    {
        var waiting = false;
        var since = _clock.Timestamp();
        while (true)
        {
            lock (_lock)
            {
                // Read again each time: customer IT may change the number while runs wait.
                var limit = _policy.InForce.TestHost?.Containers ?? host.Containers;
                if (_inContainer < limit)
                {
                    _inContainer++;
                    return true;
                }
            }
            if (!waiting)
            {
                progress("Waiting for a free test container on this machine.");
                waiting = true;
            }
            if (_clock.Elapsed(since) >= _timings.SlotTimeout) return false;
            await _clock.Delay(_timings.PollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Null when the server said it is ready; otherwise why it never will be.</summary>
    private async Task<string?> WaitForReadyAsync(string container, Action<string> progress, CancellationToken ct)
    {
        var since = _clock.Timestamp();
        var shownOutput = 0;
        var shownErrors = 0;
        while (true)
        {
            var logs = await _containers.LogsAsync(container, ct).ConfigureAwait(false);
            // The container's own lines go to the command's log as they come.
            Show(logs.Output, ref shownOutput, progress);
            Show(logs.Errors, ref shownErrors, progress);
            if (logs.Output.Contains(ReadyLine, StringComparison.Ordinal) || logs.Errors.Contains(ReadyLine, StringComparison.Ordinal)) return null;
            var state = await _containers.StateAsync(container, ct).ConfigureAwait(false);
            if (!state.Running)
            {
                return $"The container stopped while Business Central was starting (exit code {state.ExitCode}). Its last lines: {Tail(logs.Output + "\n" + logs.Errors, 15)}";
            }
            if (_clock.Elapsed(since) >= _timings.ReadyTimeout)
            {
                return $"Business Central did not get ready within {_timings.ReadyTimeout.TotalMinutes:0} minutes. Its last lines: {Tail(logs.Output + "\n" + logs.Errors, 15)}";
            }
            await _clock.Delay(_timings.PollInterval, ct).ConfigureAwait(false);
        }
    }

    private static void Show(string text, ref int shown, Action<string> progress)
    {
        if (text.Length <= shown) return;
        foreach (var line in text[shown..].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            progress(line.Length > 500 ? line[..500] : line);
        }
        shown = text.Length;
    }

    private async Task<(JsonElement? Result, string? Error)> ExecScriptAsync(string container, string script, TimeSpan timeout, CancellationToken ct, Action<string>? progress = null)
    {
        var outcome = await _containers.ExecAsync(
            container,
            ["powershell", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(TestContainerScripts.SharedFolder, script).Replace('/', '\\')],
            timeout,
            ct).ConfigureAwait(false);
        if (progress is not null)
        {
            foreach (var line in outcome.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!line.StartsWith(TestContainerScripts.ResultMarker, StringComparison.Ordinal)) progress(line);
            }
        }
        if (outcome.TimedOut) return (null, $"it did not finish within {timeout.TotalMinutes:0} minutes.");
        var result = TestContainerOutput.Result(outcome.StandardOutput);
        if (result is null) return (null, $"it gave no answer (exit code {outcome.ExitCode}). {Tail(outcome.StandardError + outcome.StandardOutput, 10)}".Trim());
        if (result.Value.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False && script == TestContainerScripts.InspectFile)
        {
            return (null, result.Value.TryGetProperty("message", out var m) ? m.GetString() : "no reason given.");
        }
        return (result, null);
    }

    private sealed record ContainerFacts(string Instance, string Version, IReadOnlySet<Guid> Published, IReadOnlyList<ArtifactApp> ArtifactApps);

    private static ContainerFacts ReadInspect(JsonElement result)
    {
        string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
        IEnumerable<string> Texts(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            : v.ValueKind == JsonValueKind.String ? [v.GetString()!] : [];

        var published = Texts(result, "published").Select(t => Guid.TryParse(t, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();
        var artifact = new List<ArtifactApp>();
        if (result.TryGetProperty("artifactApps", out var list))
        {
            var items = list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : list.ValueKind == JsonValueKind.Object ? [list] : [];
            foreach (var item in items)
            {
                if (!Guid.TryParse(Text(item, "id"), out var id) || !AppVersions.TryParse(Text(item, "version"), out var version)) continue;
                var dependencies = Texts(item, "dependencies").Select(t => Guid.TryParse(t, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
                artifact.Add(new ArtifactApp(id, Text(item, "name"), Text(item, "publisher"), version, Text(item, "path"), dependencies));
            }
        }
        var instance = Text(result, "instance");
        return new ContainerFacts(instance.Length > 0 ? instance : "BC", Text(result, "version"), published, artifact);
    }

    private async Task<bool> RemoveAsync(string container, Action<string> progress)
    {
        try
        {
            // Not the run's token: a run that was stopped still removes its container.
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var gone = await _containers.RemoveAsync(container, timeout.Token).ConfigureAwait(false);
            progress(gone ? "Removed the container." : "The container could not be removed; the hourly clean-up will try again.");
            return gone;
        }
        catch (Exception ex) when (ex is ContainerException or OperationCanceledException)
        {
            _logger.LogWarning("Could not remove test container {Container}: {Reason}", container, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Removes every test container no run of this gateway owns: left by a run that was
    /// cut off by a restart or a crash. At start and every hour (<see cref="RunCleanUpAsync"/>).
    /// </summary>
    public async Task<int> CleanUpAsync(CancellationToken ct)
    {
        if (_policy.InForce.TestHost is null) return 0;
        var removed = 0;
        foreach (var leftover in await _containers.ListAsync(TestRunLabels.TestRun, ct).ConfigureAwait(false))
        {
            // Asked per container, after the list: a run that started meanwhile owns its container.
            if (leftover.CommandId is { } id && Active.Contains(id)) continue;
            if (await _containers.RemoveAsync(leftover.Id, ct).ConfigureAwait(false))
            {
                removed++;
                _logger.LogInformation("Removed test container {Container}, left over from an earlier run.", leftover.Name);
            }
        }
        return removed;
    }

    /// <summary>Runs <see cref="CleanUpAsync"/> now and then every hour until <paramref name="ct"/> stops it.</summary>
    public async Task RunCleanUpAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CleanUpAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Docker not running yet, say: try again at the next round.
                _logger.LogWarning("The test container clean-up could not run: {Reason}", ex.Message);
            }
            await _clock.Delay(TimeSpan.FromHours(1), ct).ConfigureAwait(false);
        }
    }

    /// <summary>The name an app is copied under for the container to publish it from.</summary>
    internal static string AppCopyName(int index) => $"app-{index.ToString(CultureInfo.InvariantCulture)}.app";

    public static string ContainerName(long commandId) => $"awb-test-{commandId.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The container's settings. Business Central's image reads these names; the password
    /// is made for this container and never leaves this computer.
    /// </summary>
    internal static IEnumerable<string> EnvironmentLines(string artifactUrl, string password, string? licence)
    {
        yield return "accept_eula=Y";
        yield return "accept_outdated=Y";
        yield return $"artifactUrl={artifactUrl}";
        yield return "auth=NavUserPassword";
        yield return $"username={UserName}";
        yield return $"password={password}";
        if (artifactUrl.Contains("/sandbox/", StringComparison.OrdinalIgnoreCase)) yield return "isBcSandbox=Y";
        if (licence is not null) yield return $"licenseFile={TestContainerScripts.SharedFolder}\\{licence}";
    }

    /// <summary>A password Business Central's rules accept: upper and lower case, a digit and a symbol, from a random source.</summary>
    internal static string NewPassword()
    {
        const string alphabet = "abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var chars = new char[24];
        for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return "Aa1!" + new string(chars);
    }

    private static GatewayCommandOutcome Failed(string step, string message, string? bcVersion = null) =>
        GatewayCommandOutcome.Failure(message, new GatewayRunTestsResult { Step = step, BcVersion = bcVersion }.ToJson());

    private static string Tail(string text, int lines)
    {
        var tail = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(lines);
        var joined = string.Join(" | ", tail);
        return joined.Length > 2000 ? joined[^2000..] : joined;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
