namespace ALDevToolbox.Domain.Entities.ObjectExplorer;

/// <summary>
/// A test app a <see cref="OeProjectBuild"/> compiled (#1020, #1021): the <c>.app</c> a
/// test run publishes beside the build's own extensions. Kept apart from
/// <see cref="OeProjectBuildArtifact"/> on purpose: every reader of that table delivers,
/// releases, resolves or lists what it holds as shipped code, and a test app must reach
/// none of them. See <c>.design/object-explorer-project-builds.md</c>, "Test apps".
/// </summary>
public class OeProjectBuildTestApp
{
    public int Id { get; set; }

    /// <summary>Owning organisation (denormalised from the build). EF query filter scopes reads to it.</summary>
    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    public int ProjectBuildId { get; set; }
    public OeProjectBuild? ProjectBuild { get; set; }

    /// <summary>The compiled file name, e.g. <c>CRONUS_My Extension Tests_1.2.3.0.app</c>.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>The test app's app id, lower-case GUID text, from its manifest.</summary>
    public string? AppId { get; set; }

    /// <summary>The test app's app.json <c>name</c>.</summary>
    public string AppName { get; set; } = string.Empty;

    /// <summary>The test app's app.json <c>version</c>.</summary>
    public string AppVersion { get; set; } = string.Empty;

    /// <summary>Size of <see cref="Content"/> in bytes, so listings don't read the blob.</summary>
    public long SizeBytes { get; set; }

    /// <summary>The compiled <c>.app</c> bytes.</summary>
    public byte[] Content { get; set; } = Array.Empty<byte>();

    public DateTime CreatedAt { get; set; }
}
