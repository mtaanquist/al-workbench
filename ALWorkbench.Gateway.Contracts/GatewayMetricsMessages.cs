using System.Text.Json.Serialization;

namespace ALWorkbench.Gateway.Contracts;

/// <summary>
/// How busy the gateway's own computer was over the last minute or so (#1809): processor,
/// memory, free space per fixed drive, and each linked service tier's own processor and
/// memory. The gateway samples every <see cref="SampleInterval"/> and sends one summary,
/// average and peak, with each heartbeat. Read-only and this computer only: tiers on other
/// computers in a restart group are not sampled. Customer IT turns it off with
/// <c>report_metrics = false</c> under <c>[gateway]</c> in <c>gateway.toml</c>.
/// See <c>.design/on-prem-gateway.md</c>, "Machine readings".
/// </summary>
public sealed record GatewayMachineMetrics
{
    /// <summary>How often the gateway samples the computer.</summary>
    public static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(15);

    /// <summary>The most drives and tiers one summary carries; far above a real server.</summary>
    public const int MaxDrives = 26;

    /// <summary>The most service tiers one summary carries.</summary>
    public const int MaxTiers = 50;

    /// <summary>When the first sample in this summary was taken, UTC, by the gateway's clock.</summary>
    [JsonPropertyName("from")]
    public DateTime From { get; init; }

    /// <summary>When the last sample in this summary was taken, UTC, by the gateway's clock.</summary>
    [JsonPropertyName("to")]
    public DateTime To { get; init; }

    /// <summary>How many samples the averages and peaks are over.</summary>
    [JsonPropertyName("samples")]
    public int Samples { get; init; }

    /// <summary>The whole computer's processor use, 0 to 100, averaged over the samples.</summary>
    [JsonPropertyName("cpuAverage")]
    public double CpuAverage { get; init; }

    /// <summary>The highest processor use of any sample.</summary>
    [JsonPropertyName("cpuPeak")]
    public double CpuPeak { get; init; }

    /// <summary>Memory in use, in bytes, averaged over the samples.</summary>
    [JsonPropertyName("memoryUsedAverage")]
    public long MemoryUsedAverage { get; init; }

    /// <summary>The most memory in use in any sample, in bytes.</summary>
    [JsonPropertyName("memoryUsedPeak")]
    public long MemoryUsedPeak { get; init; }

    /// <summary>The computer's physical memory, in bytes.</summary>
    [JsonPropertyName("memoryTotal")]
    public long MemoryTotal { get; init; }

    /// <summary>Each fixed drive, with the least free space seen.</summary>
    [JsonPropertyName("drives")]
    public IReadOnlyList<GatewayDriveMetrics> Drives { get; init; } = [];

    /// <summary>Each service tier on this computer the settings file names, with its server process's use.</summary>
    [JsonPropertyName("tiers")]
    public IReadOnlyList<GatewayTierMetrics> Tiers { get; init; } = [];
}

/// <summary>One fixed drive in a <see cref="GatewayMachineMetrics"/> summary.</summary>
public sealed record GatewayDriveMetrics
{
    /// <summary>The drive, as Windows names it (<c>C:\</c>).</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>The least free space seen, in bytes.</summary>
    [JsonPropertyName("free")]
    public long Free { get; init; }

    /// <summary>The drive's size, in bytes.</summary>
    [JsonPropertyName("total")]
    public long Total { get; init; }
}

/// <summary>One service tier's server process in a <see cref="GatewayMachineMetrics"/> summary.</summary>
public sealed record GatewayTierMetrics
{
    /// <summary>The computer the tier runs on, as the settings file names it; always this one.</summary>
    [JsonPropertyName("machine")]
    public string Machine { get; init; } = string.Empty;

    /// <summary>The tier's instance name.</summary>
    [JsonPropertyName("instance")]
    public string Instance { get; init; } = string.Empty;

    /// <summary>
    /// The share of the whole computer's processor its process used, 0 to 100, averaged over
    /// the samples it was running for; 0 when it was not running.
    /// </summary>
    [JsonPropertyName("cpuAverage")]
    public double CpuAverage { get; init; }

    /// <summary>The highest share of any sample.</summary>
    [JsonPropertyName("cpuPeak")]
    public double CpuPeak { get; init; }

    /// <summary>Its process's memory (working set), in bytes, averaged over the samples.</summary>
    [JsonPropertyName("memoryAverage")]
    public long MemoryAverage { get; init; }

    /// <summary>The most memory its process held in any sample, in bytes.</summary>
    [JsonPropertyName("memoryPeak")]
    public long MemoryPeak { get; init; }

    /// <summary>How many of the summary's samples found its process running.</summary>
    [JsonPropertyName("runningSamples")]
    public int RunningSamples { get; init; }
}
