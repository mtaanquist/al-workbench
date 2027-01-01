namespace ALDevToolbox.Domain.Entities;

/// <summary>
/// One set of workspace file changes the workbench proposed to a repository in its
/// "Update workspace files" pull request, by hand or on its own. Kept after the pull
/// request is merged or closed.
///
/// <para>This is what keeps the automatic run from opening the same pull request again
/// after someone closed it, the way <see cref="GitHubUpdatePullRequest"/> does for
/// versions. The fingerprint covers what the organisation wants in every file it expects
/// there, not what the repository has, so a change to the organisation's files is offered
/// again while an unchanged proposal is not. See
/// <c>.design/github-integration-phase2.md</c>, "Workspace files".</para>
/// </summary>
public class GitHubWorkspaceFilesOffer
{
    public int Id { get; set; }

    /// <summary>Owning organisation. EF query filter scopes reads to it.</summary>
    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    /// <summary><c>owner/name</c> in lower case.</summary>
    public string Repository { get; set; } = string.Empty;

    /// <summary>SHA-256, as lower-case hex, of each expected path and its wanted content.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>
    /// The pull request the proposal went into. Null when there was nothing the pull
    /// request would write (what differs is a file it never writes).
    /// </summary>
    public int? PullRequestNumber { get; set; }

    /// <summary>Whether the nightly run made it, rather than a person pressing the button.</summary>
    public bool IsAutomatic { get; set; }

    /// <summary>When it was first proposed (UTC).</summary>
    public DateTime OfferedAt { get; set; }
}
