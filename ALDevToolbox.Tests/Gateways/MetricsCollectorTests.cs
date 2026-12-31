using ALWorkbench.Gateway.Core;
using ALWorkbench.Gateway.Core.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Gateways;

/// <summary>
/// The gateway's machine readings (#1809): what it sums between heartbeats, which tiers it
/// asks about, and that turning it off or a failing reading never stops anything.
/// </summary>
public sealed class MetricsCollectorTests
{
    private const string Policy = """
        [[instance]]
        machine = "CRONUS-BC01"
        name = "BC250"
        environment = "production"
        allow = ["inventory"]

        [[instance]]
        machine = "CRONUS-BC02"
        name = "BC250"
        environment = "test"
        allow = ["restart"]

        [[machine]]
        name = "CRONUS-BC02"
        method = "service-manager"
        """;

    private sealed class ScriptedSampler : IMachineSampler
    {
        public Queue<Func<MachineSample?>> Next { get; } = new();
        public List<IReadOnlyList<string>> Asked { get; } = [];

        public MachineSample? Sample(IReadOnlyList<string> instances)
        {
            Asked.Add(instances);
            return Next.Dequeue()();
        }
    }

    private static MachineSample Reading(double cpu, long memory, long free, params TierSample[] tiers) =>
        new(cpu, memory, 16_000, [new DriveSample(@"C:\", free, 500_000)], tiers);

    private static MetricsCollector Collector(ScriptedSampler sampler, TextPolicy policy, ILogger? logger = null) =>
        new(sampler, policy, new FakeGatewayClock(), "CRONUS-BC01", logger ?? NullLogger.Instance);

    [Fact]
    public void A_heartbeat_takes_the_average_and_peak_since_the_last_and_starts_again()
    {
        var sampler = new ScriptedSampler();
        sampler.Next.Enqueue(() => Reading(10, 4_000, 300_000, new TierSample("BC250", 5, 1_000)));
        sampler.Next.Enqueue(() => Reading(30, 6_000, 200_000));
        sampler.Next.Enqueue(() => Reading(50, 8_000, 250_000, new TierSample("BC250", 15, 3_000)));
        var collector = Collector(sampler, new TextPolicy(Policy));

        collector.Tick();
        collector.Tick();
        collector.Tick();
        var summary = collector.Take();

        summary.Should().NotBeNull();
        summary!.Samples.Should().Be(3);
        summary.CpuAverage.Should().Be(30);
        summary.CpuPeak.Should().Be(50);
        summary.MemoryUsedAverage.Should().Be(6_000);
        summary.MemoryUsedPeak.Should().Be(8_000);
        summary.MemoryTotal.Should().Be(16_000);
        summary.Drives.Should().ContainSingle().Which.Free.Should().Be(200_000, "the least free space seen");
        var tier = summary.Tiers.Should().ContainSingle().Subject;
        tier.Machine.Should().Be("CRONUS-BC01");
        tier.RunningSamples.Should().Be(2, "it was stopped for one of the three");
        tier.CpuAverage.Should().Be(10);
        tier.MemoryPeak.Should().Be(3_000);

        collector.Take().Should().BeNull("the next heartbeat starts a new summary");
    }

    [Fact]
    public void Only_the_tiers_on_this_computer_that_the_file_lists_are_sampled_and_a_stopped_one_is_still_listed()
    {
        var sampler = new ScriptedSampler();
        sampler.Next.Enqueue(() => Reading(10, 4_000, 300_000));
        var collector = Collector(sampler, new TextPolicy(Policy));

        collector.Tick();

        sampler.Asked.Single().Should().Equal("BC250");
        var tier = collector.Take()!.Tiers.Should().ContainSingle().Subject;
        tier.RunningSamples.Should().Be(0);
    }

    [Fact]
    public void Nothing_is_sampled_or_sent_while_reporting_is_turned_off()
    {
        var sampler = new ScriptedSampler();
        var collector = Collector(sampler, new TextPolicy(Policy + "\n[gateway]\nreport_metrics = false\n"));

        collector.Tick();

        sampler.Asked.Should().BeEmpty();
        collector.Take().Should().BeNull();
    }

    [Fact]
    public void A_first_reading_with_nothing_to_compare_against_is_skipped()
    {
        var sampler = new ScriptedSampler();
        sampler.Next.Enqueue(() => null);
        var collector = Collector(sampler, new TextPolicy(Policy));

        collector.Tick();

        collector.Take().Should().BeNull();
    }

    [Fact]
    public void A_reading_that_fails_is_logged_once_and_skipped()
    {
        var sampler = new ScriptedSampler();
        sampler.Next.Enqueue(() => throw new InvalidOperationException("counter unavailable"));
        sampler.Next.Enqueue(() => throw new InvalidOperationException("counter unavailable"));
        sampler.Next.Enqueue(() => Reading(20, 4_000, 300_000));
        var logger = new ListLogger();
        var collector = Collector(sampler, new TextPolicy(Policy), logger);

        collector.Tick();
        collector.Tick();
        collector.Tick();

        logger.Messages(GatewayLog.MetricsFailedId).Should().ContainSingle().Which.Should().Contain("counter unavailable");
        collector.Take()!.Samples.Should().Be(1);
    }
}
