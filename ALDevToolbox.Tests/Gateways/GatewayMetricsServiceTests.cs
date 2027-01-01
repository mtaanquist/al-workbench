using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services.Gateways;
using ALDevToolbox.Tests.Auth;
using ALDevToolbox.Tests.Infrastructure;
using ALWorkbench.Gateway.Contracts;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Gateways;

/// <summary>
/// Storing and reading a gateway computer's readings (#1809): the minute and hour rows a
/// heartbeat adds to, what is dropped, the prune, and a tier's points.
/// </summary>
public sealed class GatewayMetricsServiceTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 30, TimeSpan.Zero);

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _clock = new(Start);

    public void Dispose() => _db.Dispose();

    private GatewayMetricsService Service(AppDbContext ctx) => new(ctx, _db.OrgContext, _clock, NullLogger<GatewayMetricsService>.Instance);

    private async Task<int> GatewayAsync()
    {
        var admin = await GatewayTestKit.SeedUserAsync(_db, TestDb.DefaultOrgId, UserRole.Admin, $"admin{Guid.NewGuid():N}@cronus.example");
        using var key = GatewayTestKit.NewKey();
        return (await GatewayTestKit.RegisterAsync(_db, _clock, TestDb.DefaultOrgId, admin.Id, key, approve: true)).GatewayId;
    }

    private static GatewayMachineMetrics Summary(int samples, double cpu, double peak, long memory, long free, double tierCpu = 10, int running = -1) => new()
    {
        From = Start.UtcDateTime,
        To = Start.UtcDateTime,
        Samples = samples,
        CpuAverage = cpu,
        CpuPeak = peak,
        MemoryUsedAverage = memory,
        MemoryUsedPeak = memory,
        MemoryTotal = 16_000_000_000,
        Drives = [new GatewayDriveMetrics { Name = @"C:\", Free = free, Total = 500_000_000_000 }],
        Tiers =
        [
            new GatewayTierMetrics
            {
                Machine = "CRONUS-BC01", Instance = "BC250",
                CpuAverage = tierCpu, CpuPeak = tierCpu, MemoryAverage = 2_000_000_000, MemoryPeak = 2_000_000_000,
                RunningSamples = running < 0 ? samples : running,
            },
        ],
    };

    private async Task RecordAsync(int gatewayId, GatewayMachineMetrics metrics)
    {
        await using var ctx = _db.NewContext();
        await Service(ctx).RecordAsync(gatewayId, metrics);
    }

    private async Task<List<GatewayMetricSample>> RowsAsync()
    {
        await using var ctx = _db.NewContext();
        return await ctx.GatewayMetricSamples.AsNoTracking().OrderBy(s => s.Hourly).ThenBy(s => s.At).ToListAsync();
    }

    [Fact]
    public async Task A_heartbeat_adds_to_this_minute_and_this_hour_weighted_by_samples()
    {
        var gatewayId = await GatewayAsync();

        await RecordAsync(gatewayId, Summary(4, cpu: 10, peak: 20, memory: 4_000, free: 300));
        _clock.Advance(TimeSpan.FromSeconds(20));
        await RecordAsync(gatewayId, Summary(2, cpu: 40, peak: 90, memory: 10_000, free: 100));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await RecordAsync(gatewayId, Summary(4, cpu: 40, peak: 50, memory: 4_000, free: 200));

        var rows = await RowsAsync();
        var minutes = rows.Where(r => !r.Hourly).ToList();
        minutes.Should().HaveCount(2);
        minutes[0].At.Should().Be(new DateTime(2026, 10, 14, 12, 0, 0, DateTimeKind.Utc));
        minutes[0].Samples.Should().Be(6);
        minutes[0].CpuAverage.Should().Be(20, "(4 x 10 + 2 x 40) / 6");
        minutes[0].CpuPeak.Should().Be(90);
        minutes[0].MemoryUsedAverage.Should().Be(6_000);
        minutes[0].DrivesJson.Should().Contain("\"free\": 100", "the least free space seen in the minute");

        var hour = rows.Single(r => r.Hourly);
        hour.At.Should().Be(new DateTime(2026, 10, 14, 12, 0, 0, DateTimeKind.Utc));
        hour.Samples.Should().Be(10);
        hour.CpuAverage.Should().Be(28);
        hour.CpuPeak.Should().Be(90);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1000, 10)]
    [InlineData(4, 150)]
    [InlineData(4, double.NaN)]
    public async Task A_summary_outside_the_limits_is_dropped_not_refused(int samples, double cpu)
    {
        var gatewayId = await GatewayAsync();

        await RecordAsync(gatewayId, Summary(samples, cpu, cpu, 4_000, 300));

        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_tier_with_more_running_samples_than_the_summary_is_dropped()
    {
        var gatewayId = await GatewayAsync();

        await RecordAsync(gatewayId, Summary(4, 10, 10, 4_000, 300, running: 5));

        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_name_with_a_control_character_or_memory_that_does_not_add_up_is_dropped()
    {
        var gatewayId = await GatewayAsync();
        var good = Summary(4, 10, 10, 4_000, 300);

        await RecordAsync(gatewayId, good with { Drives = [new GatewayDriveMetrics { Name = "C:\0", Free = 1, Total = 2 }] });
        await RecordAsync(gatewayId, good with { MemoryTotal = 0 });
        await RecordAsync(gatewayId, good with { MemoryUsedPeak = good.MemoryTotal + 1 });

        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_never_holds_more_drives_than_one_summary_may()
    {
        var gatewayId = await GatewayAsync();
        for (var i = 0; i < 3; i++)
        {
            var drives = Enumerable.Range(0, GatewayMachineMetrics.MaxDrives)
                .Select(n => new GatewayDriveMetrics { Name = $"X{i}-{n}", Free = 1, Total = 2 }).ToList();
            await RecordAsync(gatewayId, Summary(4, 10, 10, 4_000, 300) with { Drives = drives });
        }

        var minute = (await RowsAsync()).First(r => !r.Hourly);
        System.Text.Json.JsonSerializer.Deserialize<List<GatewayDriveMetrics>>(minute.DrivesJson)!
            .Should().HaveCount(GatewayMachineMetrics.MaxDrives);
    }

    [Fact]
    public async Task The_prune_keeps_minutes_a_week_and_hours_ninety_days()
    {
        var gatewayId = await GatewayAsync();
        await RecordAsync(gatewayId, Summary(4, 10, 20, 4_000, 300));

        _clock.Advance(TimeSpan.FromDays(8));
        await RecordAsync(gatewayId, Summary(4, 10, 20, 4_000, 300));
        await using (var ctx = _db.NewContext())
        {
            (await Service(ctx).PruneAsync()).Should().Be(1);
        }
        var rows = await RowsAsync();
        rows.Count(r => !r.Hourly).Should().Be(1, "the first minute is past a week");
        rows.Count(r => r.Hourly).Should().Be(2);

        _clock.Advance(TimeSpan.FromDays(85));
        await using (var ctx = _db.NewContext())
        {
            await Service(ctx).PruneAsync();
        }
        (await RowsAsync()).Should().NotContain(r => r.Hourly && r.At < _clock.GetUtcNow().UtcDateTime.AddDays(-90));
        (await RowsAsync()).Count(r => r.Hourly).Should().Be(1);
    }

    [Fact]
    public async Task The_charts_read_the_range_and_a_stopped_tier_reads_as_not_running()
    {
        var gatewayId = await GatewayAsync();
        await RecordAsync(gatewayId, Summary(4, 10, 20, 4_000, 300, tierCpu: 12));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await RecordAsync(gatewayId, Summary(4, 30, 40, 5_000, 250, running: 0));

        await using var ctx = _db.NewContext();
        var machine = await Service(ctx).GetMachineAsync(gatewayId, GatewayMetricRange.Day);
        machine.Points.Select(p => p.CpuAverage).Should().Equal(10, 30);
        machine.Drives.Should().ContainSingle().Which.Free.Should().Be(250);
        machine.LastAt.Should().NotBeNull();
        machine.ReportingOff.Should().BeFalse();

        var week = await Service(ctx).GetMachineAsync(gatewayId, GatewayMetricRange.Week);
        week.Points.Should().ContainSingle("both minutes fall in one hour");

        var tier = await Service(ctx).GetTierAsync(gatewayId, "cronus-bc01", "bc250", GatewayMetricRange.Day);
        tier.Select(p => p.Running).Should().Equal(true, false);
        tier[0].CpuAverage.Should().Be(12);
        (await Service(ctx).GetTierAsync(gatewayId, "CRONUS-BC01", "BC140", GatewayMetricRange.Day)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_tier_chart_picks_its_own_tier_from_a_computer_running_several()
    {
        var gatewayId = await GatewayAsync();
        GatewayTierMetrics Tier(string machine, string instance, double cpu) => new()
        {
            Machine = machine, Instance = instance,
            CpuAverage = cpu, CpuPeak = cpu, MemoryAverage = 1, MemoryPeak = 1, RunningSamples = 4,
        };
        await RecordAsync(gatewayId, Summary(4, 10, 20, 4_000, 300) with
        {
            Tiers = [Tier("CRONUS-BC01", "BC240", 5), Tier("CRONUS-BC01", "BC250", 7), Tier("CRONUS-BC02", "BC250", 9)],
        });
        _clock.Advance(TimeSpan.FromMinutes(1));
        await RecordAsync(gatewayId, Summary(4, 10, 20, 4_000, 300) with { Tiers = [Tier("CRONUS-BC02", "BC250", 3)] });

        await using var ctx = _db.NewContext();
        (await Service(ctx).GetTierAsync(gatewayId, "cronus-bc01", "Bc250", GatewayMetricRange.Day))
            .Should().ContainSingle().Which.CpuAverage.Should().Be(7);
        (await Service(ctx).GetTierAsync(gatewayId, "CRONUS-BC02", "BC250", GatewayMetricRange.Day))
            .Select(p => p.CpuAverage).Should().Equal(9, 3);
    }

    [Fact]
    public async Task The_gateway_page_knows_when_customer_IT_turned_readings_off()
    {
        var gatewayId = await GatewayAsync();
        await using (var ctx = _db.NewContext())
        {
            await ctx.Gateways.Where(g => g.Id == gatewayId).ExecuteUpdateAsync(s =>
                s.SetProperty(g => g.EffectivePolicyJson, "{\"state\":\"valid\",\"reportMetrics\":false}"));
        }

        await using var read = _db.NewContext();
        (await Service(read).GetMachineAsync(gatewayId, GatewayMetricRange.Day)).ReportingOff.Should().BeTrue();
    }
}
