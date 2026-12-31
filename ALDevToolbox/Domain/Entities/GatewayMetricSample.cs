namespace ALDevToolbox.Domain.Entities;

/// <summary>
/// How busy a gateway's computer was over one minute or one hour (#1809), from the readings
/// each heartbeat carries. Minute rows feed the last-day chart and are kept
/// <see cref="Services.Gateways.GatewayMetricsService.MinuteRetention"/>; hour rows are
/// summed from the same heartbeats as they arrive and kept
/// <see cref="Services.Gateways.GatewayMetricsService.HourRetention"/>. Written only by
/// <c>GatewayMetricsService</c>; nobody edits them, so they are not audited. See
/// <c>.design/on-prem-gateway.md</c>, "Machine readings".
/// </summary>
public class GatewayMetricSample
{
    public long Id { get; set; }

    public int OrganizationId { get; set; }

    public int GatewayId { get; set; }
    public Gateway? Gateway { get; set; }

    /// <summary>True for an hour row, false for a minute row.</summary>
    public bool Hourly { get; set; }

    /// <summary>The start of the minute or hour, UTC, by AL Workbench's clock (the gateway's may be off).</summary>
    public DateTime At { get; set; }

    /// <summary>How many 15-second readings the averages are over; the weight when more are added.</summary>
    public int Samples { get; set; }

    public double CpuAverage { get; set; }
    public double CpuPeak { get; set; }
    public long MemoryUsedAverage { get; set; }
    public long MemoryUsedPeak { get; set; }
    public long MemoryTotal { get; set; }

    /// <summary>Each fixed drive's least free space and size, as JSON (<c>[{name, free, total}]</c>).</summary>
    public string DrivesJson { get; set; } = "[]";

    /// <summary>
    /// Each service tier's server process, as JSON (<c>[{machine, instance, cpuAverage, cpuPeak,
    /// memoryAverage, memoryPeak, runningSamples}]</c>); a tier with no running samples was stopped.
    /// </summary>
    public string TiersJson { get; set; } = "[]";
}
