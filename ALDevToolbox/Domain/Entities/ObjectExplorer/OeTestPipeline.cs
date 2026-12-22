namespace ALDevToolbox.Domain.Entities.ObjectExplorer;

/// <summary>
/// A test pipeline: runs the test apps a build pipeline compiles, in a fresh Business
/// Central container on the test host. Its own pipeline kind, beside build and
/// deployment pipelines, because a run takes minutes on another machine, may target
/// another version, and wants its own history. See <c>.design/test-pipelines.md</c>.
/// </summary>
public class OeTestPipeline
{
    public int Id { get; set; }

    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    public int ProjectId { get; set; }
    public OeProject? Project { get; set; }

    /// <summary>The build pipeline whose builds are tested. It must compile test apps.</summary>
    public int BuildPipelineId { get; set; }
    public OePipeline? BuildPipeline { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Which Business Central version the tests run on: one of <see cref="TestPipelineVersion"/>.</summary>
    public string BcVersion { get; set; } = TestPipelineVersion.Build;

    /// <summary>When a run starts: one of <see cref="TestPipelineTrigger"/>.</summary>
    public string RunsWhen { get; set; } = TestPipelineTrigger.AfterBuild;

    public int? CreatedByUserId { get; set; }
    public User? CreatedByUser { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>Set while the pipeline starts no runs. Its settings and history stay.</summary>
    public DateTime? DisabledAt { get; set; }

    /// <summary>Set when archived: hidden from lists and always disabled.</summary>
    public DateTime? ArchivedAt { get; set; }
}

/// <summary>The Business Central version a test pipeline runs its tests on.</summary>
public static class TestPipelineVersion
{
    /// <summary>The version the build compiled against.</summary>
    public const string Build = "build";
    /// <summary>The next minor version Microsoft has published for the build's country.</summary>
    public const string NextMinor = "next_minor";
    /// <summary>The next major version Microsoft has published for the build's country.</summary>
    public const string NextMajor = "next_major";

    public static readonly IReadOnlyList<string> All = [Build, NextMinor, NextMajor];

    public static string Describe(string value) => value switch
    {
        Build => "The build's own version",
        NextMinor => "The next minor version",
        NextMajor => "The next major version",
        _ => value,
    };
}

/// <summary>When a test pipeline starts a run.</summary>
public static class TestPipelineTrigger
{
    /// <summary>After each successful build of its build pipeline.</summary>
    public const string AfterBuild = "after_build";
    /// <summary>Once a night, on the latest successful build.</summary>
    public const string Nightly = "nightly";
    /// <summary>Only when someone starts one.</summary>
    public const string Manual = "manual";

    public static readonly IReadOnlyList<string> All = [AfterBuild, Nightly, Manual];

    public static string Describe(string value) => value switch
    {
        AfterBuild => "After every successful build",
        Nightly => "Every night, on the latest successful build",
        Manual => "Only when started by hand",
        _ => value,
    };
}
