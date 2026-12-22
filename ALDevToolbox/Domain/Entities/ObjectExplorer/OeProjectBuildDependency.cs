namespace ALDevToolbox.Domain.Entities.ObjectExplorer;

/// <summary>
/// An extension a <see cref="OeProjectBuild"/> compiled against that another solution in
/// the organisation builds: the link <see cref="Services.ObjectExplorer.Projects.BuildArtifactSymbolResolver"/>
/// makes when it copies that solution's retained <c>.app</c> into the build's symbols.
/// Recorded so a delivery can install the shared extension the customer's apps were
/// compiled against, and so a repository can show which shared extensions it uses.
/// Only links to other solutions are kept; a solution's own earlier builds are not a
/// dependency on anything shared. See <c>.design/object-explorer-project-builds.md</c>,
/// "Resolve symbols".
/// </summary>
public class OeProjectBuildDependency
{
    public int Id { get; set; }

    /// <summary>Owning organisation (denormalised from the build). EF query filter scopes reads to it.</summary>
    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    public int ProjectBuildId { get; set; }
    public OeProjectBuild? ProjectBuild { get; set; }

    /// <summary>The shared extension's app id, lower-case GUID text.</summary>
    public string AppId { get; set; } = string.Empty;

    /// <summary>The shared extension's name, as its app.json had it.</summary>
    public string AppName { get; set; } = string.Empty;

    /// <summary>The version this build compiled against.</summary>
    public string AppVersion { get; set; } = string.Empty;

    /// <summary>
    /// The retained <c>.app</c> the build copied. Null once that row is gone: a rerun of the
    /// source build replaces its artifact rows under new ids, and deleting it removes them.
    /// A reader then looks the app up by <see cref="SourceBuildId"/> and <see cref="AppId"/>.
    /// </summary>
    public int? SourceArtifactId { get; set; }
    public OeProjectBuildArtifact? SourceArtifact { get; set; }

    /// <summary>The solution that built it. Null only if that solution's row is removed outright.</summary>
    public int? SourceProjectId { get; set; }
    public OeProject? SourceProject { get; set; }

    /// <summary>The build of <see cref="SourceProjectId"/> that produced it. No foreign key: kept as history when that build is deleted.</summary>
    public int SourceBuildId { get; set; }

    public DateTime CreatedAt { get; set; }
}
