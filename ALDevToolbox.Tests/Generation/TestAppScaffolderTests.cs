using System.Text.Json.Nodes;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Generation;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.Generation;

/// <summary>
/// Laying out test apps for a repository that already has extensions (#1888): which
/// extensions get one, where, with which ids, and what its app.json says.
/// </summary>
public sealed class TestAppScaffolderTests
{
    private const string CoreId = "11111111-1111-1111-1111-111111111111";
    private const string WarehouseId = "22222222-2222-2222-2222-222222222222";
    private const string LibraryAssert = "dd0be2ea-f733-4d65-bb34-a28f4624fb14";

    private static string App(string id, string name, int from, int to, string deps = "", string extra = "") => $$"""
        {
          // comments and trailing commas are allowed in app.json
          "id": "{{id}}",
          "name": "{{name}}",
          "publisher": "CRONUS",
          "version": "1.0.0.0",
          "brief": "The shipped product",
          "logo": "logo.png",
          "application": "26.0.0.0",
          "platform": "26.0.0.0",
          "runtime": "15.0",
          {{extra}}
          "idRanges": [ { "from": {{from}}, "to": {{to}} } ],
          "dependencies": [ {{deps}} ],
        }
        """;

    private static string Dep(string id, string name) =>
        $$"""{ "id": "{{id}}", "name": "{{name}}", "publisher": "CRONUS", "version": "1.0.0.0" }""";

    private static IReadOnlyList<TestAppProposal> Propose(
        IReadOnlyList<RepositoryManifest> manifests, IEnumerable<string>? extraPaths = null,
        IEnumerable<(int, int)>? reserved = null) =>
        TestAppScaffolder.Propose(
            manifests,
            [.. manifests.Select(m => m.Path), .. extraPaths ?? []],
            NamingStyle.PascalCase,
            reserved ?? []);

    [Fact]
    public void Each_extension_gets_a_test_app_beside_it_with_ids_from_the_test_range()
    {
        var proposals = Propose(
        [
            new("Core/app.json", App(CoreId, "CRONUS Core", 50000, 50999)),
            new("src/Warehouse/app.json", App(WarehouseId, "CRONUS Warehouse", 51000, 51999, Dep(CoreId, "CRONUS Core"))),
        ]);

        proposals.Should().HaveCount(2);
        proposals[0].Should().Be(new TestAppProposal("Core", "CRONUS Core", "CoreTests", "CRONUS Core Tests", 60000, 60999, null));
        proposals[1].TestFolder.Should().Be("src/WarehouseTests", "the test app sits beside its extension, however deep");
        proposals[1].IdRangeFrom.Should().Be(61000);
    }

    [Fact]
    public void An_extension_with_a_test_app_already_is_left_alone_and_its_ids_stay_taken()
    {
        var proposals = Propose(
        [
            new("Core/app.json", App(CoreId, "CRONUS Core", 50000, 50999)),
            new("Warehouse/app.json", App(WarehouseId, "CRONUS Warehouse", 51000, 51999)),
            new("Tests/Warehouse/app.json", App(Guid.NewGuid().ToString(), "Warehouse Tests", 60000, 60999,
                Dep(WarehouseId, "CRONUS Warehouse") + "," + Dep(LibraryAssert, "Library Assert"))),
        ]);

        proposals.Should().HaveCount(2, "a test app is not an extension to test");
        proposals.Single(p => p.ExtensionFolder == "Warehouse").SkipReason.Should().Contain("Warehouse Tests");
        proposals.Single(p => p.ExtensionFolder == "Core").IdRangeFrom.Should().Be(61000);
    }

    [Fact]
    public void Extensions_that_cannot_get_a_test_app_say_why()
    {
        var proposals = Propose(
            [
                new("app.json", App(CoreId, "At Root", 50000, 50999)),
                new("Clash/app.json", App(Guid.NewGuid().ToString(), "Clash", 52000, 52999)),
                new("Broken/app.json", "{ not json"),
            ],
            extraPaths: ["ClashTests/README.md"]);

        proposals.Should().OnlyContain(p => p.IsSkipped);
        proposals.Single(p => p.ExtensionFolder == "").SkipReason.Should().Contain("root of the repository");
        proposals.Single(p => p.ExtensionFolder == "Clash").SkipReason.Should().Contain("ClashTests");
        proposals.Single(p => p.ExtensionFolder == "Broken").SkipReason.Should().Contain("isn't valid JSON");
    }

    [Fact]
    public void Reserved_ranges_are_stepped_over_and_a_full_range_is_refused()
    {
        var proposals = Propose(
            [new("Core/app.json", App(CoreId, "CRONUS Core", 50000, 50999))],
            reserved: [(60000, 60999)]);
        proposals[0].IdRangeFrom.Should().Be(61000);

        var full = Propose(
            [new("Core/app.json", App(CoreId, "CRONUS Core", 50000, 50999))],
            reserved: [(60000, 69999)]);
        full[0].SkipReason.Should().Contain("no free object IDs");
    }

    [Fact]
    public void Ids_an_extension_declares_in_the_test_range_are_stepped_around_and_a_blanket_range_is_flagged()
    {
        var proposals = Propose(
        [
            new("Core/app.json", App(CoreId, "CRONUS Core", 50000, 99999)),
            new("Sixty/app.json", App(WarehouseId, "Sixty", 60000, 60099)),
        ]);

        var core = proposals.Single(p => p.ExtensionFolder == "Core");
        core.IsSkipped.Should().BeFalse("declaring 50000-99999 rarely means every id in it is used");
        core.CoversTestRange.Should().BeTrue();
        core.IdRangeFrom.Should().Be(61000, "60000-60099 is Sixty's, and Sixty's own test app could not take it either");
        proposals.Single(p => p.ExtensionFolder == "Sixty").CoversTestRange.Should().BeFalse();
    }

    [Fact]
    public void The_test_apps_app_json_is_the_extensions_own_with_a_new_identity_and_the_test_libraries()
    {
        var source = App(WarehouseId, "CRONUS Warehouse", 51000, 51999,
            Dep(CoreId, "CRONUS Core"), extra: "\"features\": [\"NoImplicitWith\"],");
        var proposal = new TestAppProposal("Warehouse", "CRONUS Warehouse", "WarehouseTests", "CRONUS Warehouse Tests", 61000, 61999, null);
        var id = Guid.NewGuid();

        var app = JsonNode.Parse(TestAppScaffolder.BuildAppJson(source, proposal, id))!.AsObject();

        app["id"]!.ToString().Should().Be(id.ToString());
        app["name"]!.ToString().Should().Be("CRONUS Warehouse Tests");
        app["runtime"]!.ToString().Should().Be("15.0");
        app["features"]!.AsArray().Should().HaveCount(1, "it compiles under the same rules as its extension");
        app.ContainsKey("brief").Should().BeFalse("what describes the product to a customer does not describe its tests");
        app.ContainsKey("logo").Should().BeFalse("a logo inside the extension's folder is out of the test app's reach");
        app["idRanges"]!.ToJsonString().Should().Be("[{\"from\":61000,\"to\":61999}]");
        app["dependencies"]!.AsArray().Select(d => d!["id"]!.ToString()).Should().Equal(
            WarehouseId, CoreId, LibraryAssert, "e7320ebb-08b3-4406-b1ec-b4927d3e280b");
        app["dependencies"]![2]!["version"]!.ToString().Should().Be("26.0.0.0");
    }
}
