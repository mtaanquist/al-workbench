namespace ALDevToolbox.Domain.Entities.ObjectExplorer;

/// <summary>
/// One run of a <see cref="OeTestPipeline"/>: a build's test apps run in a fresh Business
/// Central container on a test host. The row is the queue: a queued run waits here until a
/// test container is free, then carries the gateway command that runs it, and keeps its
/// counts, log and results once it ends. See <c>.design/test-pipelines.md</c>, "Runs".
/// </summary>
public class OeTestRun
{
    public int Id { get; set; }

    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    public int TestPipelineId { get; set; }
    public OeTestPipeline? TestPipeline { get; set; }

    /// <summary>The build whose apps are tested. Null once that build has been deleted; the run keeps its results.</summary>
    public int? ProjectBuildId { get; set; }
    public OeProjectBuild? ProjectBuild { get; set; }

    /// <summary>One of <see cref="TestRunStatus"/>.</summary>
    public string Status { get; set; } = TestRunStatus.Queued;

    /// <summary>What started it: one of <see cref="TestRunTrigger"/>. Also its place in the queue.</summary>
    public string Trigger { get; set; } = TestRunTrigger.Manual;

    /// <summary>The version the pipeline asked for when the run was queued: one of <see cref="TestPipelineVersion"/>.</summary>
    public string BcTarget { get; set; } = TestPipelineVersion.Build;

    /// <summary>The Microsoft artifact the container was started from, set when the run is sent.</summary>
    public string? ArtifactUrl { get; set; }

    /// <summary>The exact Business Central build the tests ran on, as the container reported it.</summary>
    public string? BcVersion { get; set; }

    public int? GatewayId { get; set; }
    public Gateway? Gateway { get; set; }

    public long? GatewayCommandId { get; set; }
    public GatewayCommand? GatewayCommand { get; set; }

    public int? StartedByUserId { get; set; }
    public User? StartedByUser { get; set; }

    public DateTime QueuedAt { get; set; }

    /// <summary>When the run was handed to a test host.</summary>
    public DateTime? SentAt { get; set; }

    public DateTime? FinishedAt { get; set; }

    public int Passed { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }

    /// <summary>The test host kept only the first results; the counts still cover them all.</summary>
    public bool ResultsCut { get; set; }

    /// <summary>Why the run could not finish (not a failed test: that is <see cref="Failed"/>).</summary>
    public string? FailureMessage { get; set; }

    /// <summary>The test host's log, copied from the gateway command when the run ends.</summary>
    public string? Log { get; set; }

    public ICollection<OeTestRunResult> Results { get; set; } = new List<OeTestRunResult>();
}

/// <summary>One test method's outcome in a <see cref="OeTestRun"/>.</summary>
public class OeTestRunResult
{
    public long Id { get; set; }

    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    public int TestRunId { get; set; }
    public OeTestRun? TestRun { get; set; }

    public int CodeunitId { get; set; }
    public string? CodeunitName { get; set; }

    /// <summary>The test app the codeunit is in, lower-case GUID text.</summary>
    public string? AppId { get; set; }

    public string Method { get; set; } = string.Empty;

    /// <summary>passed, failed or skipped.</summary>
    public string Status { get; set; } = string.Empty;

    public string? Message { get; set; }

    public long DurationMs { get; set; }
}

/// <summary>Where a test run is.</summary>
public static class TestRunStatus
{
    /// <summary>Waiting for a free test container.</summary>
    public const string Queued = "queued";
    /// <summary>Sent to a test host.</summary>
    public const string Running = "running";
    /// <summary>Every test passed.</summary>
    public const string Passed = "passed";
    /// <summary>The tests ran and at least one failed.</summary>
    public const string Failed = "failed";
    /// <summary>The tests could not run: the container, publishing or the host failed.</summary>
    public const string Error = "error";
    /// <summary>Called off before a test host took it.</summary>
    public const string Cancelled = "cancelled";

    public static bool IsFinal(string status) => status is Passed or Failed or Error or Cancelled;

    public static string Label(string status) => status switch
    {
        Queued => "Waiting",
        Running => "Running",
        Passed => "Passed",
        Failed => "Failed",
        Error => "Could not run",
        Cancelled => "Cancelled",
        _ => status,
    };
}

/// <summary>What started a test run. Queued runs are sent in this order.</summary>
public static class TestRunTrigger
{
    public const string Manual = "manual";
    public const string AfterBuild = "after_build";
    public const string Nightly = "nightly";

    /// <summary>The queue order: people first, then runs after a build, then nightly runs.</summary>
    public static int Priority(string trigger) => trigger switch
    {
        Manual => 0,
        AfterBuild => 1,
        _ => 2,
    };

    public static string Label(string trigger) => trigger switch
    {
        Manual => "Started by hand",
        AfterBuild => "After a build",
        Nightly => "Nightly",
        _ => trigger,
    };
}
