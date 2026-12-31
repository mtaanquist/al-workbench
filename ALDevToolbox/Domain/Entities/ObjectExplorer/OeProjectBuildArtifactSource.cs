namespace ALDevToolbox.Domain.Entities.ObjectExplorer;

/// <summary>
/// The source a shared extension's build compiled one of its apps from: that app's folder
/// in the repository, at the commit the build checked out, kept as a zip so New Workspace
/// can copy it into a customer's repository without asking GitHub (#1921). Kept only for
/// builds of a <see cref="ProjectKind.SharedExtension"/> solution, which are the only ones
/// New Workspace offers. See <c>.design/shared-extensions.md</c>, "Copying them into a new
/// workspace".
/// </summary>
public class OeProjectBuildArtifactSource
{
    public int Id { get; set; }

    /// <summary>Owning organisation (denormalised from the build). EF query filter scopes reads to it.</summary>
    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    /// <summary>The <c>.app</c> this is the source of. One row per artifact; deleted with it.</summary>
    public int ArtifactId { get; set; }
    public OeProjectBuildArtifact? Artifact { get; set; }

    /// <summary>
    /// The app's folder inside its repository, with forward slashes, e.g. <c>MarkdownEditor</c>.
    /// Empty when app.json sits at the repository root.
    /// </summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>The repository's clone URL, as the build had it.</summary>
    public string RepositoryUrl { get; set; } = string.Empty;

    /// <summary>The commit the build checked out. Empty when it could not be read.</summary>
    public string CommitSha { get; set; } = string.Empty;

    /// <summary>
    /// The folder's files as a zip, paths relative to the folder. Build output and symbol
    /// packages are left out; see <see cref="Services.ObjectExplorer.Projects.SharedExtensionSource"/>.
    /// </summary>
    public byte[] Content { get; set; } = Array.Empty<byte>();

    public DateTime CreatedAt { get; set; }
}
