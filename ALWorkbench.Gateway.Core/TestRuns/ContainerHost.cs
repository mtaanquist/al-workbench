using System.Globalization;
using ALWorkbench.Gateway.Core.PowerShell;

namespace ALWorkbench.Gateway.Core.TestRuns;

/// <summary>A folder on this computer made visible inside the container.</summary>
public sealed record ContainerMount(string HostPath, string ContainerPath);

/// <summary>Everything <c>docker run</c> is told for one test container.</summary>
/// <param name="EnvironmentFile">
/// A file of <c>NAME=value</c> lines, so values such as the container's password never
/// appear on a command line another process could read.
/// </param>
public sealed record ContainerSpec(
    string Name,
    string Image,
    string Isolation,
    string Memory,
    IReadOnlyDictionary<string, string> Labels,
    string EnvironmentFile,
    IReadOnlyList<ContainerMount> Mounts);

/// <summary>A container's state as Docker reports it.</summary>
/// <summary>
/// A container's log so far, its two streams apart: each grows on its own, so a reader
/// that shows what is new keeps an offset into each.
/// </summary>
public sealed record ContainerLogs(string Output, string Errors);

public sealed record ContainerState(bool Exists, bool Running, int ExitCode);

/// <summary>A container that carries the test run label, for the clean-up.</summary>
public sealed record LabelledContainer(string Id, string Name, long? CommandId);

/// <summary>
/// The few Docker operations a test run needs. The seam the run goes through, so what it
/// asks Docker for is tested on Linux without Docker or Windows.
/// </summary>
public interface IContainerHost
{
    /// <summary>Creates and starts the container; returns its id. Throws <see cref="ContainerException"/> when Docker refuses.</summary>
    Task<string> StartAsync(ContainerSpec spec, CancellationToken ct);

    Task<ContainerState> StateAsync(string container, CancellationToken ct);

    /// <summary>Everything the container has written to its output so far.</summary>
    Task<ContainerLogs> LogsAsync(string container, CancellationToken ct);

    /// <summary>The container's address on Docker's network, which this computer can reach.</summary>
    Task<string?> AddressAsync(string container, CancellationToken ct);

    /// <summary>Runs a program inside the container.</summary>
    Task<ProcessOutcome> ExecAsync(string container, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken ct);

    /// <summary>Stops and removes the container; true when it is gone.</summary>
    Task<bool> RemoveAsync(string container, CancellationToken ct);

    /// <summary>Every container, running or not, that carries <paramref name="label"/>.</summary>
    Task<IReadOnlyList<LabelledContainer>> ListAsync(string label, CancellationToken ct);
}

/// <summary>Docker refused or failed an operation; the message says what it said.</summary>
public sealed class ContainerException(string message) : Exception(message);

/// <summary>
/// <see cref="IContainerHost"/> over the <c>docker</c> command line. Each argument goes to
/// the process on its own (<see cref="ProcessSpec"/>), never joined into a command line, and
/// everything from the command that reaches Docker has been checked before: the image comes
/// from the policy file, the artifact URL from <see cref="ALWorkbench.Gateway.Contracts.GatewayRunTestsLimits"/>.
/// </summary>
public sealed class DockerContainerHost : IContainerHost
{
    public const string Docker = "docker";

    private static readonly TimeSpan QuickTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Pulling an image the first time takes a while: Business Central's is several GB.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(45);

    private readonly IProcessRunner _processes;

    public DockerContainerHost(IProcessRunner processes)
    {
        _processes = processes;
    }

    public async Task<string> StartAsync(ContainerSpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var arguments = new List<string> { "run", "--detach", "--name", spec.Name, "--isolation", spec.Isolation, "--memory", spec.Memory, "--env-file", spec.EnvironmentFile };
        foreach (var (key, value) in spec.Labels)
        {
            arguments.Add("--label");
            arguments.Add($"{key}={value}");
        }
        foreach (var mount in spec.Mounts)
        {
            arguments.Add("--volume");
            arguments.Add($"{mount.HostPath}:{mount.ContainerPath}");
        }
        arguments.Add(spec.Image);
        var outcome = await RunAsync(arguments, StartTimeout, ct).ConfigureAwait(false);
        var id = outcome.StandardOutput.Trim().Split('\n').LastOrDefault()?.Trim();
        if (outcome.ExitCode != 0 || string.IsNullOrEmpty(id))
        {
            throw new ContainerException($"Docker could not start the container: {Said(outcome)}");
        }
        return id;
    }

    public async Task<ContainerState> StateAsync(string container, CancellationToken ct)
    {
        var outcome = await RunAsync(["inspect", "--format", "{{.State.Running}} {{.State.ExitCode}}", container], QuickTimeout, ct).ConfigureAwait(false);
        if (outcome.ExitCode != 0) return new ContainerState(false, false, -1);
        var parts = outcome.StandardOutput.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var running = parts.Length > 0 && bool.TryParse(parts[0], out var r) && r;
        var exit = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var e) ? e : 0;
        return new ContainerState(true, running, exit);
    }

    public async Task<ContainerLogs> LogsAsync(string container, CancellationToken ct)
    {
        var outcome = await RunAsync(["logs", container], QuickTimeout, ct).ConfigureAwait(false);
        return new ContainerLogs(outcome.StandardOutput, outcome.StandardError);
    }

    public async Task<string?> AddressAsync(string container, CancellationToken ct)
    {
        var outcome = await RunAsync(["inspect", "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}", container], QuickTimeout, ct).ConfigureAwait(false);
        if (outcome.ExitCode != 0) return null;
        return outcome.StandardOutput.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(a => System.Net.IPAddress.TryParse(a, out _));
    }

    public Task<ProcessOutcome> ExecAsync(string container, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken ct) =>
        RunAsync(["exec", container, .. command], timeout, ct);

    public async Task<bool> RemoveAsync(string container, CancellationToken ct)
    {
        var outcome = await RunAsync(["rm", "--force", "--volumes", container], QuickTimeout, ct).ConfigureAwait(false);
        if (outcome.ExitCode == 0) return true;
        // Already gone counts as removed.
        return (outcome.StandardError + outcome.StandardOutput).Contains("No such container", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<LabelledContainer>> ListAsync(string label, CancellationToken ct)
    {
        var outcome = await RunAsync(
            ["ps", "--all", "--filter", $"label={label}", "--format", $"{{{{.ID}}}}\t{{{{.Names}}}}\t{{{{.Label \"{TestRunLabels.Command}\"}}}}"],
            QuickTimeout, ct).ConfigureAwait(false);
        if (outcome.ExitCode != 0) throw new ContainerException($"Docker could not list the test containers: {Said(outcome)}");
        var list = new List<LabelledContainer>();
        foreach (var line in outcome.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            long? command = parts.Length > 2 && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
            list.Add(new LabelledContainer(parts[0], parts[1], command));
        }
        return list;
    }

    private Task<ProcessOutcome> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct) =>
        _processes.RunAsync(new ProcessSpec(Docker, arguments, null, timeout), ct);

    private static string Said(ProcessOutcome outcome)
    {
        if (outcome.TimedOut) return "it did not answer in time.";
        var text = (outcome.StandardError.Trim().Length > 0 ? outcome.StandardError : outcome.StandardOutput).Trim();
        if (text.Length > 1000) text = text[..1000] + "...";
        return text.Length > 0 ? text : $"it exited with code {outcome.ExitCode}.";
    }
}

/// <summary>The labels every test container carries, so the clean-up can find and match them.</summary>
public static class TestRunLabels
{
    /// <summary>On every test container this gateway starts; the value is the gateway's id.</summary>
    public const string TestRun = "alworkbench.test-run";

    /// <summary>The command the container was started for.</summary>
    public const string Command = "alworkbench.command";
}
