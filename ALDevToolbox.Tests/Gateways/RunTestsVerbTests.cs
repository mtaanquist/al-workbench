using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core;
using ALWorkbench.Gateway.Core.Policy;
using ALWorkbench.Gateway.Core.PowerShell;
using ALWorkbench.Gateway.Core.TestRuns;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.Gateways;

/// <summary>
/// The gateway's test host (#1027): the <c>[test_host]</c> section, the <c>run-tests</c>
/// command's parameters, reading test apps, choosing the test framework apps, reading what
/// <c>al runtests</c> prints, and the run itself against a fake Docker. See
/// <c>.design/test-pipelines.md</c>, "The run-tests command".
/// </summary>
public sealed class RunTestsVerbTests : IDisposable
{
    private const string ArtifactUrl = "https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/onprem/29.1.40000.0/dk";
    private static readonly Guid LibraryAssert = Guid.Parse("dd0be2ea-f733-4d65-bb34-a28f4624fb14");
    private static readonly Guid TestRunner = Guid.Parse("23de40a6-dfe8-4f80-80db-d70f83ce8caf");
    private static readonly Guid BaseApp = Guid.Parse("437dbf0e-84ff-417a-965d-ed2bb9650972");

    private readonly ScratchFolder _scratch = new();
    private readonly FakeGatewayClock _clock = new();
    private readonly ListLogger _log = new();

    public void Dispose() => _scratch.Dispose();

    // ------------------------------------------------------------------ policy

    [Fact]
    public void A_bare_test_host_section_takes_the_defaults_and_needs_no_service_tier()
    {
        var result = GatewayPolicyParser.Parse("[test_host]\n", "CRONUS-TEST01");

        result.Errors.Should().BeEmpty();
        var host = result.Policy!.TestHost!;
        host.Containers.Should().Be(1);
        host.Image.Should().Be(PolicyTestHost.DefaultImage);
        host.Memory.Should().Be("8G");
        host.Isolation.Should().Be("process");
        host.ArtifactCache.Should().Be(@"C:\bcartifacts.cache");
        result.Policy.Instances.Should().BeEmpty();
        result.Policy.ToReport(GatewayPolicyStates.Valid, []).TestHost.Should().BeEquivalentTo(new GatewayPolicyTestHost { Containers = 1, Image = PolicyTestHost.DefaultImage, Memory = "8G" });
    }

    [Fact]
    public void The_test_host_settings_are_read_as_written()
    {
        var policy = GatewayPolicyParser.Parse("""
            [test_host]
            containers = 3
            image = "mcr.microsoft.com/businesscentral:ltsc2025"
            memory = "12g"
            isolation = "hyperv"
            artifact_cache = 'D:\bc\cache\'
            """, "CRONUS-TEST01").Policy!;

        policy.TestHost.Should().Be(new PolicyTestHost(3, "mcr.microsoft.com/businesscentral:ltsc2025", "12G", "hyperv", @"D:\bc\cache"));
    }

    [Theory]
    [InlineData("containers = 0", "containers must be a whole number from 1 to 8")]
    [InlineData("containers = 9", "containers must be a whole number from 1 to 8")]
    [InlineData("containers = \"2\"", "containers must be a whole number")]
    [InlineData("image = \"--privileged\"", "image must be a Docker image name")]
    [InlineData("memory = \"lots\"", "memory must be a size")]
    [InlineData("isolation = \"none\"", "isolation must be")]
    [InlineData("artifact_cache = \"cache\"", "artifact_cache must be a folder on this computer")]
    [InlineData("gpu = true", "'gpu' is not a setting of [test_host]")]
    public void A_wrong_test_host_setting_is_a_mistake_with_its_line(string line, string message)
    {
        var result = GatewayPolicyParser.Parse("[test_host]\n" + line + "\n", "CRONUS-TEST01");

        result.Policy.Should().BeNull();
        result.Errors.Should().ContainSingle().Which.Should().StartWith("Line 2:").And.Contain(message);
    }

    [Fact]
    public void Run_tests_needs_a_test_host_and_no_tier()
    {
        var command = RunTestsCommand(1);
        var request = PolicyRequest.FromCommand(command, out _)!;

        PolicyEnforcer.Check(GatewayPolicy.Empty, request, DateTimeOffset.UtcNow, TimeZoneInfo.Utc)
            .Reason.Should().Contain("not a test host");
        var host = new GatewayPolicy([], [], []) { TestHost = new PolicyTestHost(1, "img", "8G", "process", @"C:\c") };
        PolicyEnforcer.Check(host, request, DateTimeOffset.UtcNow, TimeZoneInfo.Utc).Allowed.Should().BeTrue();
        host.ReadOnly().TestHost.Should().BeNull("a file with mistakes stops test runs as it stops every other change");

        var aimed = command with { Parameters = new JsonObject { [GatewayCommandParameters.Machine] = "CRONUS-BC01", [GatewayCommandParameters.Instance] = "BC140" } };
        PolicyEnforcer.Check(host, PolicyRequest.FromCommand(aimed, out _)!, DateTimeOffset.UtcNow, TimeZoneInfo.Utc).Allowed.Should().BeFalse();
    }

    // -------------------------------------------------------------- parameters

    [Fact]
    public void Parameters_round_trip_and_match_the_files()
    {
        var command = RunTestsCommand(1);
        GatewayRunTestsParameters.FromCommand(command.Parameters, command.Files, out var problem).Should().NotBeNull();
        problem.Should().BeNull();
    }

    [Theory]
    [InlineData("https://example.com/onprem/29.1.40000.0/dk")]
    [InlineData("http://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/onprem/29.1.40000.0/dk")]
    [InlineData("https://bcartifacts-x.b02.azurefd.net.example.com/onprem/29.1.40000.0/dk")]
    [InlineData("https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/onprem/latest/dk")]
    [InlineData("https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/onprem/29.1.40000.0/dk\nlicenseFile=x")]
    [InlineData("https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/onprem/29.1.40000.0/dk?x=1")]
    public void Only_microsofts_artifact_hosts_are_started(string url)
    {
        var command = RunTestsCommand(1, url);
        GatewayRunTestsParameters.FromCommand(command.Parameters, command.Files, out var problem).Should().BeNull();
        problem.Should().Contain("artifact");
    }

    [Fact]
    public void A_file_the_parameters_do_not_mention_refuses_the_command()
    {
        var command = RunTestsCommand(1);
        var extra = command with { Files = [.. command.Files, new GatewayCommandFileMessage { Id = 99, Name = "other.app", Sha256 = "x", Size = 1 }] };
        GatewayRunTestsParameters.FromCommand(extra.Parameters, extra.Files, out var problem).Should().BeNull();
        problem.Should().Contain("does not say what to do with");

        var noTests = new GatewayRunTestsParameters
        {
            ArtifactUrl = ArtifactUrl,
            Apps = [new GatewayRunTestsApp { File = "a.app", Id = Guid.NewGuid().ToString(), Name = "A", Publisher = "CRONUS", Version = "1.0.0.0" }],
            AlToolVersion = "18.1.1",
            AlToolSha512 = "x",
        };
        GatewayRunTestsParameters.FromCommand(noTests.ToParameters(), [new GatewayCommandFileMessage { Id = 1, Name = "a.app" }], out problem).Should().BeNull();
        problem.Should().Contain("no test app");
    }

    // ---------------------------------------------------------------- test apps

    [Fact]
    public void A_test_app_says_what_it_depends_on_and_which_codeunits_are_tests()
    {
        var path = Write("tests.app", TestAppFile(Guid.NewGuid(), "CRONUS Core Tests", "1.0.0.0", [(LibraryAssert, "Library Assert")]));

        TestAppReader.Dependencies(path).Should().ContainSingle().Which.Should().Be(new AppDependency(LibraryAssert, "Library Assert", "Microsoft"));
        TestAppReader.TestCodeunits(path).Should().Equal(new TestCodeunit(60000, "CRONUS Core Tests 60000"), new TestCodeunit(60010, "CRONUS Nested Tests"));
    }

    [Fact]
    public void The_test_framework_apps_are_published_after_what_they_depend_on()
    {
        var ours = Guid.NewGuid();
        var assert = new ArtifactApp(LibraryAssert, "Library Assert", "Microsoft", new Version(29, 1, 0, 0), @"C:\Applications\TestFramework\Assert.app", [TestRunner]);
        var runner = new ArtifactApp(TestRunner, "Test Runner", "Microsoft", new Version(29, 1, 0, 0), @"C:\Applications\TestFramework\Runner.app", [BaseApp]);
        var older = runner with { Version = new Version(29, 0, 0, 0), Path = "old" };

        var plan = TestFrameworkPlanner.Plan(
            [(ours, [new AppDependency(LibraryAssert, "Library Assert", "Microsoft"), new AppDependency(BaseApp, "Base Application", "Microsoft")])],
            new HashSet<Guid> { BaseApp },
            [assert, older, runner]);

        plan.Missing.Should().BeEmpty();
        plan.Publish.Select(a => a.Path).Should().Equal(@"C:\Applications\TestFramework\Runner.app", @"C:\Applications\TestFramework\Assert.app");
    }

    [Fact]
    public void A_dependency_nobody_provides_is_named()
    {
        var unknown = Guid.NewGuid();
        var plan = TestFrameworkPlanner.Plan([(Guid.NewGuid(), [new AppDependency(unknown, "CRONUS Shared", "CRONUS")])], new HashSet<Guid>(), []);

        plan.Missing.Should().ContainSingle().Which.Name.Should().Be("CRONUS Shared");
    }

    // ----------------------------------------------------------- runner output

    [Fact]
    public void The_runners_json_is_read_whatever_its_casing_and_status_form()
    {
        const string output = """
            Connecting to http://172.20.0.5:7049/BC ...
            {"Success":false,"Passed":1,"Failed":1,"Skipped":1,"Total":3,"Results":[
              {"CodeunitId":60000,"MethodName":"PostsInvoice","Status":0,"Output":null,"DurationMs":120},
              {"codeunitId":60000,"methodName":"RejectsBlankCustomer","status":"Failed","output":"Assert.AreEqual failed.","durationMs":45},
              {"codeunitId":60010,"methodName":"Later","status":2,"durationMs":0}]}
            """;

        var summary = AlTestOutput.Read(output)!;

        summary.Results.Select(r => (r.CodeunitId, r.Method, r.Status)).Should().Equal(
            (60000, "PostsInvoice", GatewayTestStatuses.Passed),
            (60000, "RejectsBlankCustomer", GatewayTestStatuses.Failed),
            (60010, "Later", GatewayTestStatuses.Skipped));
        summary.Results[1].Message.Should().Be("Assert.AreEqual failed.");
        AlTestOutput.Read("Could not connect.").Should().BeNull();
    }

    // --------------------------------------------------------------- the run

    [Fact]
    public async Task A_run_starts_a_container_publishes_runs_the_tests_and_removes_it()
    {
        var docker = new FakeDocker();
        var runner = new FakeRunner();
        var verb = Verb(docker, runner);
        var context = Context(RunTestsCommand(42));

        var outcome = await verb.ExecuteAsync(context, CancellationToken.None);

        outcome.FailureMessage.Should().BeNull();
        outcome.Succeeded.Should().BeTrue();
        var result = GatewayRunTestsResult.FromJson(outcome.Result)!;
        result.Step.Should().Be(GatewayTestRunSteps.Done);
        result.BcVersion.Should().Be("29.1.40000.0");
        (result.Passed, result.Failed, result.Skipped).Should().Be((1, 1, 0));
        result.Results[0].Status.Should().Be(GatewayTestStatuses.Failed, "failures come first");
        result.Results[0].CodeunitName.Should().Be("CRONUS Core Tests 60000");
        result.ContainerRemoved.Should().BeTrue();

        var spec = docker.Started.Should().ContainSingle().Subject;
        spec.Name.Should().Be("awb-test-42");
        spec.Labels.Should().Contain(TestRunLabels.Command, "42").And.ContainKey(TestRunLabels.TestRun);
        spec.Mounts.Select(m => m.ContainerPath).Should().Equal(TestContainerScripts.SharedFolder, @"C:\dl");
        docker.EnvironmentLines.Should().Contain($"artifactUrl={ArtifactUrl}").And.Contain(@"licenseFile=C:\run\my\licence.bclicense")
            .And.Contain(l => l.StartsWith("password=Aa1!", StringComparison.Ordinal));
        File.Exists(spec.EnvironmentFile).Should().BeFalse("the file with the password is gone once Docker has read it");
        docker.Removed.Should().Equal("container-1");

        docker.PublishList!.Select(a => a.GetProperty("name").GetString()).Should().Equal("Library Assert", "CRONUS Core", "CRONUS Core Tests");
        docker.PublishList!.Skip(1).Select(a => a.GetProperty("path").GetString()).Should().Equal(new[] { @"C:\run\my\apps\app-0.app", @"C:\run\my\apps\app-1.app" },
            "the apps are copied under names of the gateway's own, never the command's");
        Path.GetDirectoryName(spec.EnvironmentFile).Should().NotBe(spec.Mounts[0].HostPath, "the file with the password is not in the folder the container sees");
        runner.Groups.Should().Equal(60000, 60010);
        runner.Server!.Address.Should().Be("172.20.0.5");
        runner.Server.Password.Should().StartWith("Aa1!");
        context.Lines.Should().Contain(l => l.Contains("Tests finished", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_container_that_stops_while_starting_fails_the_run_and_is_removed()
    {
        var docker = new FakeDocker { StopsWhileStarting = true };
        var outcome = await Verb(docker, new FakeRunner()).ExecuteAsync(Context(RunTestsCommand(43)), CancellationToken.None);

        outcome.Succeeded.Should().BeFalse();
        outcome.FailureMessage.Should().Contain("stopped while Business Central was starting").And.Contain("licence not valid");
        GatewayRunTestsResult.FromJson(outcome.Result)!.Step.Should().Be(GatewayTestRunSteps.StartContainer);
        docker.Removed.Should().Equal("container-1");
    }

    [Fact]
    public async Task A_container_whose_start_failed_is_still_removed_by_its_name()
    {
        var docker = new FakeDocker { StartFails = true };
        var outcome = await Verb(docker, new FakeRunner()).ExecuteAsync(Context(RunTestsCommand(45)), CancellationToken.None);

        outcome.Succeeded.Should().BeFalse();
        docker.Removed.Should().Equal("awb-test-45");
    }

    [Fact]
    public async Task An_app_that_does_not_publish_is_named()
    {
        var docker = new FakeDocker { PublishAnswer = """{"ok":false,"app":"CRONUS Core","message":"Table 50100 conflicts."}""" };
        var outcome = await Verb(docker, new FakeRunner()).ExecuteAsync(Context(RunTestsCommand(44)), CancellationToken.None);

        outcome.FailureMessage.Should().Be("CRONUS Core could not be published: Table 50100 conflicts.");
        GatewayRunTestsResult.FromJson(outcome.Result)!.Step.Should().Be(GatewayTestRunSteps.PublishApps);
        docker.Removed.Should().ContainSingle();
    }

    [Fact]
    public async Task A_run_waits_for_a_free_container_on_a_one_container_host()
    {
        var docker = new FakeDocker();
        var release = new TaskCompletionSource();
        var runner = new FakeRunner { Gate = release.Task };
        var verb = Verb(docker, runner);

        var first = verb.ExecuteAsync(Context(RunTestsCommand(50)), CancellationToken.None);
        var secondContext = Context(RunTestsCommand(51));
        var second = verb.ExecuteAsync(secondContext, CancellationToken.None);
        // Wait for both: the waiting line can come before the first run has reached docker run.
        await WaitUntil(() => secondContext.Lines.Any(l => l.Contains("Waiting for a free test container", StringComparison.Ordinal))
            && docker.Started.Count > 0);

        docker.Started.Should().ContainSingle("the second run waits while the first holds the only container");
        release.SetResult();
        (await first).Succeeded.Should().BeTrue();
        (await second).Succeeded.Should().BeTrue();
        docker.Started.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_clean_up_removes_test_containers_no_run_owns()
    {
        var docker = new FakeDocker();
        docker.Leftovers.Add(new LabelledContainer("abc", "awb-test-7", 7));
        docker.Leftovers.Add(new LabelledContainer("def", "awb-test-x", null));

        (await Verb(docker, new FakeRunner()).CleanUpAsync(CancellationToken.None)).Should().Be(2);
        docker.Removed.Should().Equal("abc", "def");

        var notHost = new RunTestsVerb(new AllowEveryCommandPolicy(), docker, new FakeAlTools(), new FakeRunner(), _clock, _log, _scratch.Path);
        (await notHost.CleanUpAsync(CancellationToken.None)).Should().Be(0, "a gateway that is not a test host leaves Docker alone");
    }

    [Fact]
    public async Task Docker_is_called_with_each_argument_on_its_own()
    {
        var processes = new RecordingProcesses();
        var host = new DockerContainerHost(processes);

        await host.StartAsync(new ContainerSpec("awb-test-1", "mcr.microsoft.com/businesscentral:ltsc2022", "process", "8G",
            new Dictionary<string, string> { [TestRunLabels.TestRun] = "1" }, @"C:\work\test-1.env", [new ContainerMount(@"C:\work\test-1", @"C:\run\my")]), CancellationToken.None);

        processes.Specs.Should().ContainSingle().Which.Arguments.Should().Equal(
            "run", "--detach", "--name", "awb-test-1", "--isolation", "process", "--memory", "8G", "--env-file", @"C:\work\test-1.env",
            "--label", "alworkbench.test-run=1", "--volume", @"C:\work\test-1:C:\run\my", "mcr.microsoft.com/businesscentral:ltsc2022");
    }

    [Fact]
    public async Task The_al_tool_is_used_only_when_its_hash_matches_and_is_unpacked_once()
    {
        var package = AppFiles.Zip(
            ("tools/net9.0/any/altool.dll", "old"),
            ("tools/net10.0/any/altool.dll", "new"),
            ("tools/net10.0/any/sub/helper.dll", "helper"),
            ("readme.md", "x"));
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(package));
        var handler = new NuGet(package);
        var source = new NuGetAlToolSource(new HttpClient(handler), Path.Combine(_scratch.Path, "altool"));

        var wrong = () => source.EnsureAsync("18.1.43.24897", "d3Jvbmc=", _ => { }, CancellationToken.None);
        (await wrong.Should().ThrowAsync<AlToolException>()).Which.Message.Should().Contain("does not match");

        var entry = await source.EnsureAsync("18.1.43.24897", hash, _ => { }, CancellationToken.None);
        File.ReadAllText(entry).Should().Be("new", "the newest framework folder is the one used");
        File.Exists(Path.Combine(Path.GetDirectoryName(entry)!, "sub", "helper.dll")).Should().BeTrue();
        (await source.EnsureAsync("18.1.43.24897", hash, _ => { }, CancellationToken.None)).Should().Be(entry);
        handler.Calls.Should().Be(2, "an unpacked version is not downloaded again");
        handler.LastUrl.Should().Be("https://api.nuget.org/v3-flatcontainer/microsoft.dynamics.businesscentral.development.tools/18.1.43.24897/microsoft.dynamics.businesscentral.development.tools.18.1.43.24897.nupkg");

        var unsafeVersion = () => source.EnsureAsync("../18.1", hash, _ => { }, CancellationToken.None);
        await unsafeVersion.Should().ThrowAsync<AlToolException>();
    }

    private sealed class NuGet(byte[] package) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public string? LastUrl { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUrl = request.RequestUri!.ToString();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(package) });
        }
    }

    // ---------------------------------------------------------------- helpers

    private RunTestsVerb Verb(FakeDocker docker, FakeRunner runner)
    {
        var policy = new AllowEveryCommandPolicy
        {
            InForce = new GatewayPolicy([], [], []) { TestHost = new PolicyTestHost(1, PolicyTestHost.DefaultImage, "8G", "process", Path.Combine(_scratch.Path, "cache")) },
        };
        return new RunTestsVerb(policy, docker, new FakeAlTools(), runner, _clock, _log, _scratch.Path,
            new TestRunTimings { PollInterval = TimeSpan.FromMilliseconds(1) });
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        condition().Should().BeTrue();
    }

    private string Write(string name, byte[] content)
    {
        var path = Path.Combine(_scratch.Path, Guid.NewGuid().ToString("N") + "-" + name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static readonly Guid CoreId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid CoreTestsId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class RecordingContext
    {
        public ConcurrentQueue<string> Lines { get; } = new();
    }

    private sealed record VerbContext(GatewayCommandContext Context, ConcurrentQueue<string> Lines)
    {
        public static implicit operator GatewayCommandContext(VerbContext c) => c.Context;
    }

    private VerbContext Context(GatewayCommandMessage command)
    {
        var files = new Dictionary<long, string>
        {
            [1] = Write("core.app", AppFiles.Build(CoreId, "CRONUS Core", "CRONUS", "1.0.0.0")),
            [2] = Write("tests.app", TestAppFile(CoreTestsId, "CRONUS Core Tests", "1.0.0.0", [(LibraryAssert, "Library Assert"), (CoreId, "CRONUS Core")])),
            [3] = Write("licence.bclicense", "licence"u8.ToArray()),
        };
        var lines = new ConcurrentQueue<string>();
        return new VerbContext(new GatewayCommandContext(command, files, lines.Enqueue), lines);
    }

    private static GatewayCommandMessage RunTestsCommand(long id, string artifactUrl = ArtifactUrl) => new()
    {
        Id = id,
        Verb = GatewayVerb.RunTests,
        SecondsLeft = 600,
        Parameters = new GatewayRunTestsParameters
        {
            ArtifactUrl = artifactUrl,
            Apps =
            [
                new GatewayRunTestsApp { File = "CRONUS_Core_1.0.0.0.app", Id = CoreId.ToString(), Name = "CRONUS Core", Publisher = "CRONUS", Version = "1.0.0.0" },
                new GatewayRunTestsApp { File = "CRONUS_Core Tests_1.0.0.0.app", Id = CoreTestsId.ToString(), Name = "CRONUS Core Tests", Publisher = "CRONUS", Version = "1.0.0.0", IsTest = true },
            ],
            LicenceFile = "CRONUS.bclicense",
            AlToolVersion = "18.1.43.24897",
            AlToolSha512 = "aGFzaA==",
        }.ToParameters(),
        Files =
        [
            new GatewayCommandFileMessage { Id = 1, Name = "CRONUS_Core_1.0.0.0.app", Sha256 = "a", Size = 1 },
            new GatewayCommandFileMessage { Id = 2, Name = "CRONUS_Core Tests_1.0.0.0.app", Sha256 = "b", Size = 1 },
            new GatewayCommandFileMessage { Id = 3, Name = "CRONUS.bclicense", Sha256 = "c", Size = 1 },
        ],
    };

    /// <summary>A test app with two test codeunits (one inside a namespace) and one ordinary codeunit.</summary>
    private static byte[] TestAppFile(Guid id, string name, string version, (Guid Id, string Name)[] dependencies)
    {
        var dependencyXml = string.Concat(dependencies.Select(d => $"""<Dependency Id="{d.Id}" Name="{d.Name}" Publisher="{(d.Name.StartsWith("CRONUS", StringComparison.Ordinal) ? "CRONUS" : "Microsoft")}" MinVersion="1.0.0.0" />"""));
        var manifest = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/navx/2015/manifest">
              <App Id="{id}" Name="{name}" Publisher="CRONUS" Brief="" Description="" Version="{version}" CompatibilityId="0.0.0.0" Platform="29.0.0.0" Application="29.0.0.0" Runtime="16.0" Target="OnPrem" ShowMyCode="False" />
              <Dependencies>{dependencyXml}</Dependencies>
            </Package>
            """;
        var symbols = "\uFEFF" + JsonSerializer.Serialize(new
        {
            Codeunits = new object[]
            {
                new { Id = 60000, Name = name + " 60000", Properties = new[] { new { Name = "Subtype", Value = "Test" } } },
                new { Id = 60001, Name = "Helper", Properties = Array.Empty<object>() },
            },
            Namespaces = new object[]
            {
                new { Name = "CRONUS", Codeunits = new object[] { new { Id = 60010, Name = "CRONUS Nested Tests", Properties = new[] { new { Name = "Subtype", Value = "Test" } } } } },
            },
        });
        return AppFiles.Wrap(AppFiles.Zip(("NavxManifest.xml", manifest), ("SymbolReference.json", symbols)));
    }

    private sealed class FakeAlTools : IAlToolSource
    {
        public Task<string> EnsureAsync(string version, string sha512, Action<string> progress, CancellationToken ct) => Task.FromResult("/tools/altool.dll");
    }

    private sealed class FakeRunner : IAlTestRunner
    {
        public Task Gate { get; init; } = Task.CompletedTask;

        public AlTestServer? Server { get; private set; }

        public List<int> Groups { get; } = [];

        public async Task<ProcessOutcome> RunAsync(string altool, AlTestServer server, string testGroups, TimeSpan timeout, Action<string> progress, CancellationToken ct)
        {
            await Gate;
            Server = server;
            using var groups = JsonDocument.Parse(await File.ReadAllTextAsync(testGroups, ct));
            Groups.AddRange(groups.RootElement.EnumerateArray().Select(g => g.GetProperty("codeunitId").GetInt32()));
            return new ProcessOutcome(1, """
                {"success":false,"passed":1,"failed":1,"skipped":0,"total":2,"results":[
                  {"codeunitId":60000,"methodName":"PostsInvoice","status":"Passed","durationMs":120},
                  {"codeunitId":60000,"methodName":"RejectsBlankCustomer","status":"Failed","output":"Assert.AreEqual failed.","durationMs":45}]}
                """, string.Empty, false);
        }
    }

    private sealed class FakeDocker : IContainerHost
    {
        private int _count;

        public ConcurrentQueue<ContainerSpec> StartedQueue { get; } = new();

        public IReadOnlyList<ContainerSpec> Started => StartedQueue.ToList();

        public List<string> EnvironmentLines { get; } = [];

        public ConcurrentQueue<string> RemovedQueue { get; } = new();

        public IReadOnlyList<string> Removed => RemovedQueue.ToList();

        public List<LabelledContainer> Leftovers { get; } = [];

        public bool StopsWhileStarting { get; init; }

        public string PublishAnswer { get; init; } = """{"ok":true,"published":["Library Assert","CRONUS Core","CRONUS Core Tests"]}""";

        public JsonElement[]? PublishList { get; private set; }

        private readonly ConcurrentDictionary<string, string> _shared = new();

        public bool StartFails { get; init; }

        public Task<string> StartAsync(ContainerSpec spec, CancellationToken ct)
        {
            if (StartFails) throw new ContainerException("docker run timed out.");
            StartedQueue.Enqueue(spec);
            lock (EnvironmentLines) EnvironmentLines.AddRange(File.ReadAllLines(spec.EnvironmentFile));
            var id = "container-" + Interlocked.Increment(ref _count);
            _shared[id] = spec.Mounts[0].HostPath;
            return Task.FromResult(id);
        }

        public Task<ContainerState> StateAsync(string container, CancellationToken ct) =>
            Task.FromResult(new ContainerState(true, !StopsWhileStarting, StopsWhileStarting ? 1 : 0));

        public Task<ContainerLogs> LogsAsync(string container, CancellationToken ct) =>
            Task.FromResult(StopsWhileStarting
                ? new ContainerLogs("Starting...\n", "licence not valid\n")
                : new ContainerLogs("Starting...\nReady for connections!\n", string.Empty));

        public Task<string?> AddressAsync(string container, CancellationToken ct) => Task.FromResult<string?>("172.20.0.5");

        public Task<ProcessOutcome> ExecAsync(string container, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken ct)
        {
            var script = command[^1];
            if (script.EndsWith(TestContainerScripts.InspectFile, StringComparison.Ordinal))
            {
                var inspect = new
                {
                    ok = true,
                    instance = "BC",
                    version = "29.1.40000.0",
                    published = new[] { BaseApp.ToString() },
                    artifactApps = new[]
                    {
                        new { id = LibraryAssert.ToString(), name = "Library Assert", publisher = "Microsoft", version = "29.1.40000.0", path = @"C:\Applications\TestFramework\Assert.app", dependencies = new[] { BaseApp.ToString() } },
                    },
                };
                return Task.FromResult(new ProcessOutcome(0, "Loading...\n" + TestContainerScripts.ResultMarker + JsonSerializer.Serialize(inspect) + "\n", string.Empty, false));
            }
            var list = File.ReadAllText(Path.Combine(_shared[container], TestContainerScripts.PublishListFile));
            PublishList = JsonDocument.Parse(list).RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
            return Task.FromResult(new ProcessOutcome(0, TestContainerScripts.ResultMarker + PublishAnswer + "\n", string.Empty, false));
        }

        public Task<bool> RemoveAsync(string container, CancellationToken ct)
        {
            RemovedQueue.Enqueue(container);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<LabelledContainer>> ListAsync(string label, CancellationToken ct) => Task.FromResult<IReadOnlyList<LabelledContainer>>(Leftovers);
    }

    private sealed class RecordingProcesses : IProcessRunner
    {
        public List<ProcessSpec> Specs { get; } = [];

        public Task<ProcessOutcome> RunAsync(ProcessSpec spec, CancellationToken ct)
        {
            Specs.Add(spec);
            return Task.FromResult(new ProcessOutcome(0, "abc123\n", string.Empty, false));
        }
    }
}
