namespace ALDevToolbox.Domain.Entities;

/// <summary>
/// The commit the workbench last pushed to one of its own pull-request branches
/// (<c>aldt/bump-bc-*</c>, <c>aldt/workspace-files</c>), so it can tell its own work from
/// commits somebody else pushed to the same branch (#1938). Merging its own pull requests
/// goes through the GitHub App, which a ruleset may let past required reviews; this is what
/// keeps that to commits the workbench wrote itself.
/// </summary>
public class GitHubWorkbenchBranchHead
{
    public int Id { get; set; }

    /// <summary>Owning organisation. EF query filter scopes reads to it.</summary>
    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    /// <summary><c>owner/name</c> in lower case.</summary>
    public string Repository { get; set; } = string.Empty;

    /// <summary>The branch, as GitHub spells it.</summary>
    public string Branch { get; set; } = string.Empty;

    /// <summary>The pull request the branch is the head of.</summary>
    public int PullRequestNumber { get; set; }

    /// <summary>The commit the workbench pushed.</summary>
    public string HeadSha { get; set; } = string.Empty;

    /// <summary>
    /// True when every commit on the branch is the workbench's: it was created from the
    /// default branch, and each later push built on the commit recorded here before. False
    /// once the workbench has built on a commit it did not write.
    /// </summary>
    public bool Trusted { get; set; }

    /// <summary>When the workbench last pushed (UTC).</summary>
    public DateTime UpdatedAt { get; set; }
}
