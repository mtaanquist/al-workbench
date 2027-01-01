namespace ALDevToolbox.Domain.ValueObjects;

/// <summary>
/// Which pull requests the workbench builds, by the branch they go into. Stored per org
/// on <see cref="Entities.OrganizationSettings.PullRequestBuildBranches"/> as its name.
/// A pull request into any other branch still gets its check run, completed as not built,
/// so a ruleset that requires the check does not wait for it forever. See
/// <c>.design/github-integration-phase2.md</c>, "Builds that change no extension".
/// </summary>
public enum PullRequestBuildBranches
{
    /// <summary>Every pull request is built, whatever branch it goes into. The default.</summary>
    All,

    /// <summary>Only pull requests into the repository's default branch are built.</summary>
    DefaultBranch,

    /// <summary>Only pull requests into one of <see cref="Entities.OrganizationSettings.PullRequestBuildBranchList"/> are built.</summary>
    Listed,
}
