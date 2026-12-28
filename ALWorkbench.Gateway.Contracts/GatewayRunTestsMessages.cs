using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ALWorkbench.Gateway.Contracts;

/// <summary>
/// The parameters of a <c>run-tests</c> command: which Business Central to start, which
/// apps to publish in it and in what order, and which AL tool runs the tests. The apps
/// and the licence are the command's files. See <c>.design/test-pipelines.md</c>,
/// "The run-tests command".
/// </summary>
public sealed record GatewayRunTestsParameters
{
    /// <summary>The name of the object in <see cref="GatewayCommandMessage.Parameters"/>; the whole record travels under it.</summary>
    public const string Parameter = "runTests";

    /// <summary>
    /// The Business Central artifact the container starts from, e.g.
    /// <c>https://bcartifacts.../onprem/29.1.12345.0/dk</c>. Only Microsoft's artifact hosts
    /// are taken (<see cref="GatewayRunTestsLimits.IsArtifactUrl"/>).
    /// </summary>
    [JsonPropertyName("artifactUrl")]
    public string ArtifactUrl { get; init; } = string.Empty;

    /// <summary>
    /// The apps to publish, in the order to publish them: each one after everything it
    /// depends on. The build's own extensions first, then its test apps. Microsoft's test
    /// framework apps are not listed: the gateway takes them from the container's artifact.
    /// </summary>
    [JsonPropertyName("apps")]
    public IReadOnlyList<GatewayRunTestsApp> Apps { get; init; } = [];

    /// <summary>The command file that is the licence to import, or null to run on the container's own demo licence.</summary>
    [JsonPropertyName("licenceFile")]
    public string? LicenceFile { get; init; }

    /// <summary>
    /// The version of Microsoft's AL development tools package (NuGet
    /// <c>Microsoft.Dynamics.BusinessCentral.Development.Tools</c>) whose <c>al runtests</c>
    /// runs the tests.
    /// </summary>
    [JsonPropertyName("alToolVersion")]
    public string AlToolVersion { get; init; } = string.Empty;

    /// <summary>
    /// The package's SHA-512 as nuget.org publishes it (base64). The gateway downloads the
    /// package from nuget.org and refuses it unless the hash matches.
    /// </summary>
    [JsonPropertyName("alToolSha512")]
    public string AlToolSha512 { get; init; } = string.Empty;

    /// <summary>How long the whole run may take, container start included, before it is stopped and counted as failed.</summary>
    [JsonPropertyName("timeoutMinutes")]
    public int TimeoutMinutes { get; init; } = GatewayRunTestsLimits.DefaultTimeoutMinutes;

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The command's parameters object.</summary>
    public JsonObject ToParameters() => new() { [Parameter] = JsonSerializer.SerializeToNode(this, Options) };

    /// <summary>
    /// Reads the parameters out of a command, or says why it cannot. Everything is checked
    /// here, before a file is downloaded: a malformed command never reaches Docker.
    /// </summary>
    public static GatewayRunTestsParameters? FromCommand(JsonObject? parameters, IReadOnlyList<GatewayCommandFileMessage> files, out string? problem)
    {
        problem = null;
        GatewayRunTestsParameters? read;
        try
        {
            read = parameters?[Parameter] is JsonObject node ? node.Deserialize<GatewayRunTestsParameters>(Options) : null;
        }
        catch (JsonException)
        {
            read = null;
        }
        if (read is null)
        {
            problem = "The command does not say what to test.";
            return null;
        }
        problem = read.Problem(files);
        return problem is null ? read : null;
    }

    private string? Problem(IReadOnlyList<GatewayCommandFileMessage> files)
    {
        if (!GatewayRunTestsLimits.IsArtifactUrl(ArtifactUrl))
        {
            return "The command's Business Central artifact is not on Microsoft's artifact servers, so the gateway does not start it.";
        }
        if (Apps.Count == 0 || Apps.Count > GatewayRunTestsLimits.MaxApps)
        {
            return $"The command lists {Apps.Count} apps; a test run publishes from 1 to {GatewayRunTestsLimits.MaxApps}.";
        }
        if (!Apps.Any(a => a.IsTest))
        {
            return "The command lists no test app, so there is nothing to run.";
        }
        var names = files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var app in Apps)
        {
            if (string.IsNullOrWhiteSpace(app.File) || !names.Contains(app.File) || !named.Add(app.File))
            {
                return "The command's list of apps does not match its files one to one.";
            }
            if (!Guid.TryParse(app.Id, out _) || string.IsNullOrWhiteSpace(app.Name) || !Version.TryParse(app.Version, out _))
            {
                return $"The app {app.File} is listed without a valid id, name and version.";
            }
        }
        if (LicenceFile is not null)
        {
            if (!names.Contains(LicenceFile) || named.Contains(LicenceFile))
            {
                return "The command names a licence that is not one of its files.";
            }
            if (GatewayLicenceFormats.FormatOf(LicenceFile) is null)
            {
                return $"{LicenceFile} is not a licence file.";
            }
        }
        if (files.Count != Apps.Count + (LicenceFile is null ? 0 : 1))
        {
            return "The command carries files it does not say what to do with.";
        }
        if (!GatewayRunTestsLimits.IsSafeVersion(AlToolVersion) || string.IsNullOrWhiteSpace(AlToolSha512))
        {
            return "The command does not say which AL tool to run the tests with.";
        }
        if (TimeoutMinutes < 1 || TimeoutMinutes > GatewayRunTestsLimits.MaxTimeoutMinutes)
        {
            return $"A test run may take from 1 to {GatewayRunTestsLimits.MaxTimeoutMinutes} minutes.";
        }
        return null;
    }
}

/// <summary>One app a <c>run-tests</c> command publishes.</summary>
public sealed record GatewayRunTestsApp
{
    /// <summary>The command file that holds the app.</summary>
    [JsonPropertyName("file")]
    public string File { get; init; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("publisher")]
    public string Publisher { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    /// <summary>True for a test app, whose test codeunits are run once everything is published.</summary>
    [JsonPropertyName("isTest")]
    public bool IsTest { get; init; }
}

/// <summary>Limits a <c>run-tests</c> command is held to on both sides.</summary>
public static class GatewayRunTestsLimits
{
    public const int MaxApps = 100;

    public const int DefaultTimeoutMinutes = 90;

    public const int MaxTimeoutMinutes = 360;

    /// <summary>The most results one run reports; a run with more says so and reports the failures first.</summary>
    public const int MaxResults = 20_000;

    /// <summary>The longest message kept for one test.</summary>
    public const int MaxMessageLength = 4000;

    /// <summary>The hosts Microsoft publishes Business Central artifacts on.</summary>
    public static readonly IReadOnlyList<string> ArtifactHostSuffixes =
        [".azurefd.net", ".blob.core.windows.net", ".azureedge.net"];

    /// <summary>An https URL on one of Microsoft's artifact hosts whose path names a <c>bcartifacts</c> or <c>bcinsider</c> store.</summary>
    public static bool IsArtifactUrl(string? url) =>
        // Only plain URL characters: the URL goes into the container's settings file one per line.
        url is not null && url.Length <= 500 && url.All(c => c > ' ' && c < 127)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && uri.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Host.StartsWith("bcartifacts", StringComparison.OrdinalIgnoreCase) || uri.Host.StartsWith("bcinsider", StringComparison.OrdinalIgnoreCase))
        && ArtifactHostSuffixes.Any(s => uri.Host.EndsWith(s, StringComparison.OrdinalIgnoreCase))
        && uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is [_, var version, _] && System.Version.TryParse(version, out _);

    /// <summary>A NuGet version: digits and dots, optionally a pre-release label of letters, digits, dots and dashes.</summary>
    public static bool IsSafeVersion(string? version) =>
        !string.IsNullOrEmpty(version) && version.Length <= 64
        && System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+(\.\d+){1,3}(-[0-9A-Za-z.-]+)?$");
}

/// <summary>The values of <see cref="GatewayTestResult.Status"/>.</summary>
public static class GatewayTestStatuses
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Skipped = "skipped";

    public static readonly IReadOnlyList<string> All = [Passed, Failed, Skipped];
}

/// <summary>One test method's outcome.</summary>
public sealed record GatewayTestResult
{
    [JsonPropertyName("codeunitId")]
    public int CodeunitId { get; init; }

    /// <summary>The codeunit's name from the test app, when the gateway could read it.</summary>
    [JsonPropertyName("codeunitName")]
    public string? CodeunitName { get; init; }

    /// <summary>The test app the codeunit is in.</summary>
    [JsonPropertyName("appId")]
    public string? AppId { get; init; }

    [JsonPropertyName("method")]
    public string Method { get; init; } = string.Empty;

    /// <summary>One of <see cref="GatewayTestStatuses"/>.</summary>
    [JsonPropertyName("status")]
    public string Status { get; init; } = GatewayTestStatuses.Failed;

    /// <summary>What the test said when it failed (the error and call stack), cut to <see cref="GatewayRunTestsLimits.MaxMessageLength"/>.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; init; }
}

/// <summary>
/// What a <c>run-tests</c> reports in <see cref="GatewayCommandResultRequest.Result"/>. The
/// command succeeds when the tests ran, whether or not they passed; it fails when they could
/// not be run, and then says how far it got.
/// </summary>
public sealed record GatewayRunTestsResult
{
    public const int CurrentSchema = 1;

    [JsonPropertyName("schema")]
    public int Schema { get; init; } = CurrentSchema;

    /// <summary>The Business Central version the container ran, as it reported it.</summary>
    [JsonPropertyName("bcVersion")]
    public string? BcVersion { get; init; }

    /// <summary>The last step reached: one of <see cref="GatewayTestRunSteps"/>.</summary>
    [JsonPropertyName("step")]
    public string Step { get; init; } = GatewayTestRunSteps.Prepare;

    [JsonPropertyName("passed")]
    public int Passed { get; init; }

    [JsonPropertyName("failed")]
    public int Failed { get; init; }

    [JsonPropertyName("skipped")]
    public int Skipped { get; init; }

    /// <summary>One entry per test method, failures first; at most <see cref="GatewayRunTestsLimits.MaxResults"/>.</summary>
    [JsonPropertyName("results")]
    public IReadOnlyList<GatewayTestResult> Results { get; init; } = [];

    /// <summary>True when there were more results than were sent.</summary>
    [JsonPropertyName("resultsCut")]
    public bool ResultsCut { get; init; }

    /// <summary>Seconds from <c>docker run</c> until the server was ready.</summary>
    [JsonPropertyName("startSeconds")]
    public int? StartSeconds { get; init; }

    /// <summary>Seconds the tests themselves took.</summary>
    [JsonPropertyName("testSeconds")]
    public int? TestSeconds { get; init; }

    /// <summary>False when the container could not be removed afterwards; the hourly clean-up tries again.</summary>
    [JsonPropertyName("containerRemoved")]
    public bool ContainerRemoved { get; init; } = true;

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public JsonObject ToJson() => JsonSerializer.SerializeToNode(this, Options)!.AsObject();

    /// <summary>Reads a result back; null when it is not one.</summary>
    public static GatewayRunTestsResult? FromJson(JsonObject? result)
    {
        if (result is null) return null;
        try
        {
            return result.Deserialize<GatewayRunTestsResult>(Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The steps of a test run, in order, as <see cref="GatewayRunTestsResult.Step"/> names them.</summary>
public static class GatewayTestRunSteps
{
    public const string Prepare = "prepare";
    public const string StartContainer = "start-container";
    public const string PublishApps = "publish-apps";
    public const string RunTests = "run-tests";
    public const string Done = "done";
}
