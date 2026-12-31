using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core;
using ALWorkbench.Gateway.Core.Policy;
using ALWorkbench.Gateway.Core.Settings;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.Gateways;

/// <summary>
/// The <c>change-server-setting</c> verb (#1796) against the fake Business Central: the order
/// (change, restart if asked, read again), the value checked against what AL Workbench showed,
/// and what the settings file and secrets stop before anything runs. See
/// <c>.design/on-prem-gateway.md</c>, "Changing server settings, as built".
/// </summary>
public sealed class ChangeServerSettingVerbTests
{
    private readonly FakeBusinessCentral _server = new();
    private readonly List<string> _progress = [];

    private static string Policy(string allow = """["inventory", "server_settings", "service_control"]""", string settings = """["SqlCommandTimeout"]""") => $"""
        [[instance]]
        machine = "CRONUS-BC01"
        name = "BC250"
        environment = "test"
        allow = {allow}
        change_settings = {settings}

        [[instance]]
        machine = "CRONUS-BC02"
        name = "BC250"
        environment = "test"
        allow = {allow}
        change_settings = {settings}

        [[machine]]
        name = "CRONUS-BC02"
        method = "service-manager"
        """;

    private TextPolicy _policy = new(Policy());

    private Task<GatewayCommandOutcome> ChangeAsync(string key = "SqlCommandTimeout", string expected = "00:30:00", string value = "01:00:00",
        bool restart = false, string machine = "CRONUS-BC01")
    {
        var command = new GatewayCommandMessage
        {
            Id = 1796,
            Verb = GatewayVerb.ChangeServerSetting,
            Parameters = new GatewayServerSettingParameters
            {
                Machine = machine, Instance = "BC250", Key = key, Expected = expected, Value = value, Restart = restart,
            }.ToParameters(),
            SecondsLeft = 900,
        };
        var verb = new ChangeServerSettingVerb(_policy, _server.Runner(), new FixedTierLocator(@"C:\Program Files\Microsoft Dynamics 365 Business Central\250\Service"),
            "CRONUS-BC01", _server.Restarts("CRONUS-BC01"));
        return verb.ExecuteAsync(new GatewayCommandContext(command, new Dictionary<long, string>(), _progress.Add, RefreshAsync), CancellationToken.None);
    }

    private Task<string?> RefreshAsync(TierRef tier, CancellationToken ct)
    {
        _server.Timeline.Add($"refresh {tier}");
        return Task.FromResult<string?>(null);
    }

    private static GatewayServerSettingResult Result(GatewayCommandOutcome outcome) =>
        GatewayServerSettingResult.FromJson(outcome.Result) ?? throw new InvalidOperationException("No change-server-setting result.");

    [Fact]
    public async Task It_changes_the_setting_then_reads_the_tier_again_without_a_restart()
    {
        var outcome = await ChangeAsync();

        outcome.Succeeded.Should().BeTrue(outcome.FailureMessage);
        _server.Timeline.Should().Equal("set SqlCommandTimeout 01:00:00", "refresh CRONUS-BC01 / BC250");
        var result = Result(outcome);
        result.Changed.Should().BeTrue();
        result.Before.Should().Be("00:30:00");
        result.After.Should().Be("01:00:00");
        result.Restart.Should().BeNull();
    }

    [Fact]
    public async Task Asked_to_restart_it_changes_then_restarts_the_tier_then_reads_it_again()
    {
        var outcome = await ChangeAsync(restart: true);

        outcome.Succeeded.Should().BeTrue(outcome.FailureMessage);
        _server.Timeline.Should().Equal(
            "set SqlCommandTimeout 01:00:00",
            "stop CRONUS-BC01 / BC250 local",
            "start CRONUS-BC01 / BC250 local",
            "refresh CRONUS-BC01 / BC250");
        Result(outcome).Restart!.Done.Should().BeTrue();
    }

    [Fact]
    public async Task A_value_changed_since_AL_Workbench_read_it_is_left_alone()
    {
        _server.Settings["SqlCommandTimeout"] = "00:45:00";

        var outcome = await ChangeAsync(restart: true);

        outcome.Succeeded.Should().BeFalse();
        outcome.FailureMessage.Should().Be("SqlCommandTimeout has been changed on the service tier since AL Workbench last read it, so nothing was changed. Look at the value again, then try again.");
        _server.Settings["SqlCommandTimeout"].Should().Be("00:45:00");
        _server.Timeline.Should().Equal("refresh CRONUS-BC01 / BC250");
        var result = Result(outcome);
        result.Conflict.Should().BeTrue();
        result.Before.Should().Be("00:45:00");
    }

    [Fact]
    public async Task A_failed_change_restarts_nothing()
    {
        _server.SettingError = "The value is not valid for SqlCommandTimeout.";

        var outcome = await ChangeAsync(restart: true);

        outcome.FailureMessage.Should().Be("Business Central did not change SqlCommandTimeout: The value is not valid for SqlCommandTimeout. Nothing was restarted.");
        _server.Timeline.Should().BeEmpty();
    }

    [Fact]
    public async Task A_key_the_settings_file_does_not_list_is_refused_before_anything_runs()
    {
        var outcome = await ChangeAsync(key: "EnableTaskScheduler");

        outcome.FailureMessage.Should().Be("Not allowed by the customer's gateway settings: CRONUS-BC01 / BC250 does not list EnableTaskScheduler under change_settings. Nothing was changed.");
        _server.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_restart_needs_service_control()
    {
        _policy = new TextPolicy(Policy(allow: """["inventory", "server_settings"]"""));

        var outcome = await ChangeAsync(restart: true);

        outcome.FailureMessage.Should().Be("Not allowed by the customer's gateway settings: CRONUS-BC01 / BC250 does not allow 'service_control'. Nothing was changed.");
        _server.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_value_that_carries_a_secret_is_never_sent_to_the_tier()
    {
        var outcome = await ChangeAsync(value: "Server=sql;Password=hunter2");

        outcome.FailureMessage.Should().Be("The value looks like it holds a password or a key, and AL Workbench never sends secrets to a service tier. Nothing was changed.");
        _server.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_tier_on_another_computer_is_refused()
    {
        var outcome = await ChangeAsync(machine: "CRONUS-BC02");

        outcome.FailureMessage.Should().StartWith("CRONUS-BC02 / BC250 is on another computer.");
        _server.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_key_spelled_in_another_case_is_refused_and_names_the_tier_spelling()
    {
        var outcome = await ChangeAsync(key: "sqlcommandtimeout");

        outcome.Succeeded.Should().BeFalse();
        outcome.FailureMessage.Should().Contain("spells this setting SqlCommandTimeout");
        _server.Timeline.Should().BeEmpty("nothing is written for a key the tier spells otherwise");
    }

    [Fact]
    public async Task A_value_that_moved_to_a_secret_is_withheld_from_the_conflict_answer()
    {
        _server.Settings["SqlCommandTimeout"] = "Server=sql;Password=hunter2";

        var outcome = await ChangeAsync();

        outcome.Succeeded.Should().BeFalse();
        var result = Result(outcome);
        result.Conflict.Should().BeTrue();
        result.Before.Should().BeNull("a value that reads as a secret never leaves the customer's server");
        outcome.Result!.ToJsonString().Should().NotContain("hunter2");
    }

    [Fact]
    public async Task A_value_stored_with_spaces_around_it_matches_what_AL_Workbench_showed()
    {
        _server.Settings["SqlCommandTimeout"] = "00:30:00 ";

        var outcome = await ChangeAsync();

        outcome.Succeeded.Should().BeTrue(outcome.FailureMessage);
        Result(outcome).Before.Should().Be("00:30:00");
    }

    [Fact]
    public async Task The_answer_carries_the_value_read_back_not_the_one_asked_for()
    {
        _server.ReadBack = "1:00:00";

        var outcome = await ChangeAsync();

        Result(outcome).After.Should().Be("1:00:00");
    }

    [Theory]
    [InlineData(" 01:00:00", "must not start or end with a space")]
    [InlineData("01:00:00 ", "must not start or end with a space")]
    public void A_value_with_a_space_at_either_end_is_refused(string value, string expected) =>
        GatewayServerSettingParameters.Problem("SqlCommandTimeout", value).Should().Contain(expected);

    [Fact]
    public void A_value_as_long_as_the_inventory_cap_is_refused_so_it_can_be_changed_again()
    {
        var max = GatewayServerSettingParameters.MaxValueChars;
        GatewayServerSettingParameters.Problem("SqlCommandTimeout", new string('1', max - 1)).Should().BeNull();
        GatewayServerSettingParameters.Problem("SqlCommandTimeout", new string('1', max)).Should().Contain("shorter than");
    }
}
