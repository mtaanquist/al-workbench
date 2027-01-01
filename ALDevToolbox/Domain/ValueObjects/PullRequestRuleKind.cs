namespace ALDevToolbox.Domain.ValueObjects;

/// <summary>
/// What a <see cref="Entities.PullRequestRule"/> checks on a pull request. Stored by
/// name. A failed rule completes the pull request's check on GitHub as failed. See
/// <c>.design/github-integration-phase2.md</c>, "Pull request checks".
/// </summary>
public enum PullRequestRuleKind
{
    /// <summary>
    /// Before the build: a pull request must not carry commits from
    /// <see cref="Entities.PullRequestRule.OtherBranch"/> (the branch was cut from it, or
    /// it was merged in), since a squash merge would take its work along. Failing it
    /// means no build.
    /// </summary>
    NoCommitsFromBranch,

    /// <summary>After the build: the compiler reported no warnings in the repository under review.</summary>
    NoCompilerWarnings,

    /// <summary>
    /// After the build: the Business Central version it compiled against is not newer than
    /// the one the solution's production environment runs, so what merges can be installed there.
    /// </summary>
    NotNewerThanProduction,
}

/// <summary>What the rule kinds need and when they run.</summary>
public static class PullRequestRuleKinds
{
    /// <summary>True for a kind that names a second branch (<see cref="Entities.PullRequestRule.OtherBranch"/>).</summary>
    public static bool NeedsOtherBranch(this PullRequestRuleKind kind) => kind == PullRequestRuleKind.NoCommitsFromBranch;

    /// <summary>True for a kind decided before the build, from the commits alone; the rest read the build.</summary>
    public static bool RunsBeforeBuild(this PullRequestRuleKind kind) => kind == PullRequestRuleKind.NoCommitsFromBranch;
}
