using System.Text.Json;
using ALDevToolbox.Services.Gateways;
using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core.Policy;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.Gateways;

/// <summary>
/// The settings builder (#1782): what it writes is read by the gateway's own parser as
/// meaning what the form said, a reported file comes back through the form unchanged in
/// meaning, and the form refuses what the gateway would refuse. The app does not reference
/// the parser, so these tests are what keeps the two in step.
/// </summary>
public sealed class GatewaySettingsBuilderTests
{
    private const string Local = "CRONUS-BC01";

    private static GatewayPolicy Parse(string toml)
    {
        var result = GatewayPolicyParser.Parse(toml, Local);
        result.Errors.Should().BeEmpty();
        return result.Policy!;
    }

    private static string Json(GatewayPolicyReport report) => JsonSerializer.Serialize(report);

    private static GatewayPolicyReport Report(string toml) => Parse(toml).ToReport(GatewayPolicyStates.Valid, []);

    private static GatewayInstanceRow Row(string machine, string name, string? server = "CRONUS-SQL", string? database = "BC140") => new(
        1, machine, name, "production", "Running", "25.0", "Running", server, null, database, false,
        1, 10, 0, true, null, null, DateTime.UtcNow, DateTime.UtcNow, null, null, new Dictionary<string, string>());

    [Fact]
    public void A_reported_file_comes_back_through_the_form_meaning_the_same()
    {
        var report = Report(GatewayPolicyParserTests.DesignExample);

        var draft = GatewaySettingsBuilder.FromReport(Local, report, []);
        GatewaySettingsBuilder.Validate(draft).Should().BeEmpty();
        var written = GatewaySettingsBuilder.Write(draft);

        Json(Report(written)).Should().Be(Json(report));
        written.Should().NotContain("[defaults", "each tier says what it may do itself");
    }

    [Fact]
    public void Defaults_from_a_hand_written_file_are_written_out_on_each_tier()
    {
        var report = Report("""
            [defaults.test]
            allow = ["inventory", "restart"]
            change_hours = "22:00-05:00"

            [[instance]]
            machine = "CRONUS-BC01"
            name = "BC250"
            environment = "test"
            """);

        var written = GatewaySettingsBuilder.Write(GatewaySettingsBuilder.FromReport(Local, report, []));

        written.Should().Contain("allow = [\"inventory\", \"restart\"]").And.Contain("change_hours = \"22:00-05:00\"");
        Json(Report(written)).Should().Be(Json(report));
    }

    [Fact]
    public void Each_preset_writes_exactly_its_permissions()
    {
        foreach (var preset in GatewaySettingsBuilder.Presets)
        {
            var draft = GatewaySettingsBuilder.FromReport(Local, null, [Row(Local, "BC250")]);
            GatewaySettingsBuilder.Apply(draft.Tiers[0], preset);

            var tier = Parse(GatewaySettingsBuilder.Write(draft)).Instances.Single();

            tier.Allow.Select(p => PolicyWords.Permissions[p]).Should().BeEquivalentTo(preset.Allow, preset.Label);
            GatewaySettingsBuilder.PresetOf(draft.Tiers[0]).Should().Be(preset);
        }
    }

    [Fact]
    public void No_preset_grants_session_users_server_settings_or_scripts()
    {
        GatewaySettingsBuilder.Presets.SelectMany(p => p.Allow)
            .Should().NotContain(["session_users", "server_settings", "scripts"]);
    }

    [Fact]
    public void Without_a_report_every_reported_tier_starts_read_only()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null, [Row(Local, "BC250"), Row(Local, "BC260")]);

        draft.Tiers.Select(t => t.Instance).Should().Equal("BC250", "BC260");
        var policy = Parse(GatewaySettingsBuilder.Write(draft));
        policy.Instances.Should().AllSatisfy(i => i.Allow.Should().Equal(PolicyPermission.Inventory));
    }

    [Fact]
    public void A_tier_on_another_computer_gets_a_machine_section_and_one_here_does_not()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null, [Row(Local, "BC250")]);
        draft.Tiers.Add(new GatewaySettingsTier { Machine = "CRONUS-BC02", Instance = "BC250" });
        draft.Tiers.Add(new GatewaySettingsTier { Machine = "localhost", Instance = "BC260" });
        GatewaySettingsBuilder.SyncMachines(draft);

        draft.Machines.Select(m => m.Name).Should().Equal("CRONUS-BC02");
        var policy = Parse(GatewaySettingsBuilder.Write(draft));
        policy.Machines.Should().ContainSingle(m => m.Name == "CRONUS-BC02");

        draft.Tiers.RemoveAt(1);
        GatewaySettingsBuilder.SyncMachines(draft);
        draft.Machines.Should().BeEmpty();
    }

    [Fact]
    public void A_suggested_database_groups_the_tiers_that_share_it()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null,
            [Row(Local, "BC250", "CRONUS-SQL", "BC250"), Row(Local, "BC250NAS", "cronus-sql.cronus.local", "BC250"), Row(Local, "BC260", "CRONUS-SQL", "BC260")]);
        draft.Tiers[1].Allow.Add("publish");

        var database = GatewaySettingsBuilder.SuggestDatabase(draft, draft.Tiers[0])!;
        draft.Databases.Add(database);

        database.PublishOn.Should().Be(draft.Tiers[1].Id, "the first tier that may publish publishes");
        database.Restart.Should().BeEquivalentTo([draft.Tiers[0].Id]);
        var written = Parse(GatewaySettingsBuilder.Write(draft)).Databases.Single();
        written.PublishOn.Instance.Should().Be("BC250NAS");
        written.Restart.Select(t => t.Instance).Should().Equal("BC250NAS", "BC250");
    }

    [Fact]
    public void Text_with_quotes_backslashes_and_other_scripts_survives_the_file()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null, [Row(Local, "BC250")]);
        draft.Tiers[0].Allow.Add("publish");
        draft.Tiers[0].Publishers = "CRONUS \"Partner\" A\\S\nCRONUS Æblegård 🍎";
        draft.Tiers[0].Tenants = "default\ncronus-dk";
        draft.Databases.Add(new GatewaySettingsDatabase
        {
            Name = "CRONUS-SQL/BC250",
            PublishOn = draft.Tiers[0].Id,
            Before = @"C:\Scripts\O'Brien\before.ps1",
            After = @"C:\ALWorkbench\after.ps1",
        });
        GatewaySettingsBuilder.Validate(draft).Should().BeEmpty();

        var written = GatewaySettingsBuilder.Write(draft);
        var policy = Parse(written);

        written.Should().MatchRegex(@"^[\x00-\x7F]*$", "the file is opened in Notepad");
        policy.Instances[0].Publishers.Should().Equal("CRONUS \"Partner\" A\\S", "CRONUS Æblegård 🍎");
        policy.Instances[0].Tenants.Should().Equal("default", "cronus-dk");
        policy.Databases[0].Before.Should().Be(@"C:\Scripts\O'Brien\before.ps1");
        policy.Databases[0].After.Should().Be(@"C:\ALWorkbench\after.ps1");
    }

    [Fact]
    public void The_form_refuses_what_the_gateway_would()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null, [Row(Local, "BC250"), Row(Local, "BC260")]);
        draft.Tiers.Add(new GatewaySettingsTier { Machine = "localhost", Instance = "bc250" });
        draft.Tiers[0].ChangeFrom = "20:00";
        draft.Tiers[1].ChangeFrom = "24:00";
        draft.Tiers[1].ChangeTo = "06:00";
        draft.Tiers[0].Tenants = " ";
        var first = draft.Tiers[0].Id;
        draft.Databases.Add(new GatewaySettingsDatabase { Name = "SQL/BC", PublishOn = first, Restart = [first], Before = @"\\share\before.ps1" });
        draft.Databases.Add(new GatewaySettingsDatabase { Name = "sql/bc", PublishOn = "nowhere/bc", Restart = [first], LicenceTarget = "Everywhere" });

        var errors = GatewaySettingsBuilder.Validate(draft);

        errors.Keys.Should().BeEquivalentTo(
            "tiers[0].changeHours", "tiers[0].tenants", "tiers[1].changeHours", "tiers[2].instance",
            "databases[0].before", "databases[1].name", "databases[1].publishOn", "databases[1].restart", "databases[1].licenceTarget");
        errors["tiers[2].instance"].Should().Contain("listed twice");
        errors["databases[1].restart"].Should().Contain("belongs to one database");
    }

    [Fact]
    public void Changeable_settings_round_trip_and_are_checked_as_the_gateway_checks_them()
    {
        var report = Report("""
            [[instance]]
            machine = "CRONUS-BC01"
            name = "BC250"
            allow = ["inventory", "server_settings"]
            change_settings = ["SqlCommandTimeout", "EnableTaskScheduler"]
            """);

        var draft = GatewaySettingsBuilder.FromReport(Local, report, []);
        draft.Tiers[0].ChangeSettings.Should().Be("SqlCommandTimeout\nEnableTaskScheduler");
        Json(Report(GatewaySettingsBuilder.Write(draft))).Should().Be(Json(report));

        draft.Tiers[0].ChangeSettings = "DatabasePassword";
        GatewaySettingsBuilder.Validate(draft)["tiers[0].changeSettings"].Should().Be("DatabasePassword holds a secret, and AL Workbench never changes secrets.");
        draft.Tiers[0].ChangeSettings = "Sql Command Timeout";
        GatewaySettingsBuilder.Validate(draft)["tiers[0].changeSettings"].Should().Contain("is not a setting's name");

        // Without server_settings the list is not written, so the file never asks for what the gateway refuses.
        draft.Tiers[0].Allow.Remove(GatewaySettingsBuilder.ServerSettings);
        GatewaySettingsBuilder.Validate(draft).Should().BeEmpty();
        GatewaySettingsBuilder.Write(draft).Should().NotContain("change_settings");
    }

    [Fact]
    public void An_empty_form_asks_for_a_tier()
    {
        GatewaySettingsBuilder.Validate(new GatewaySettingsDraft { GatewayMachine = Local })
            .Should().ContainKey("file");
    }

    [Fact]
    public void A_licence_or_script_the_gateway_could_not_use_is_pointed_out()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null, [Row(Local, "BC250")]);
        GatewaySettingsBuilder.Apply(draft.Tiers[0], GatewaySettingsBuilder.Presets.Single(p => p.Key == "extensions"));
        GatewaySettingsBuilder.Notes(draft).Should().ContainSingle().Which.Should().Contain("isn't in any database");

        var key = draft.Tiers[0].Id;
        draft.Databases.Add(new GatewaySettingsDatabase { Name = "SQL/BC250", PublishOn = key, Before = @"C:\ALWorkbench\before.ps1" });
        GatewaySettingsBuilder.Notes(draft).Should().HaveCount(2)
            .And.Contain(n => n.Contains("no place to import licences"))
            .And.Contain(n => n.Contains("may not run them"));

        draft.Databases[0].LicenceTarget = "NavDatabase";
        draft.Tiers[0].Allow.Add("scripts");
        GatewaySettingsBuilder.Notes(draft).Should().BeEmpty();
    }

    [Fact]
    public void Publishing_on_another_computer_is_pointed_out()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null, []);
        draft.Tiers.Add(new GatewaySettingsTier { Machine = "CRONUS-BC02", Instance = "BC250", Allow = ["inventory", "publish"] });
        GatewaySettingsBuilder.SyncMachines(draft);

        GatewaySettingsBuilder.Notes(draft).Should().ContainSingle()
            .Which.Should().StartWith("BC250 on CRONUS-BC02 may publish apps");
    }

    [Fact]
    public void A_database_keeps_its_tier_when_the_tier_is_renamed()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null, []);
        var tier = new GatewaySettingsTier { Machine = Local };
        draft.Tiers.Add(tier);
        draft.Databases.Add(new GatewaySettingsDatabase { Name = "SQL/BC250", PublishOn = tier.Id, LicenceTarget = "NavDatabase" });
        tier.Instance = "BC250";

        GatewaySettingsBuilder.Validate(draft).Should().BeEmpty();
        Parse(GatewaySettingsBuilder.Write(draft)).Databases.Single().PublishOn.Instance.Should().Be("BC250");
    }

    [Fact]
    public void Change_hours_take_only_ascii_digits()
    {
        var draft = GatewaySettingsBuilder.FromReport(Local, null, [Row(Local, "BC250")]);
        draft.Tiers[0].ChangeFrom = "0\u0661:00";
        draft.Tiers[0].ChangeTo = "06:00";

        GatewaySettingsBuilder.Validate(draft).Should().ContainKey("tiers[0].changeHours");
        GatewayPolicyParser.Parse("[[instance]]\nmachine = \"CRONUS-BC01\"\nname = \"BC250\"\nchange_hours = \"0\u0661:00-06:00\"\n", Local)
            .Errors.Should().ContainSingle(e => e.Contains("change_hours"), "the gateway reports it rather than throwing");
    }
}
