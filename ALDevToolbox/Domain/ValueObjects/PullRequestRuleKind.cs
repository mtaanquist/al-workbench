namespace ALDevToolbox.Domain.ValueObjects;

/// <summary>
/// What a <see cref="Entities.PullRequestRule"/> checks on a pull request before it is
/// built. Stored by name. A failed rule completes the pull request's check on GitHub as
/// failed, without a build. See <c>.design/github-integration-phase2.md</c>, "Pull request checks".
/// </summary>
public enum PullRequestRuleKind
{
    /// <summary>
    /// A pull request into <see cref="Entities.PullRequestRule.BaseBranch"/> must not carry
    /// commits from <see cref="Entities.PullRequestRule.OtherBranch"/>: the branch was cut
    /// from it, or it was merged in, so a squash merge would take its work along.
    /// </summary>
    NoCommitsFromBranch,
}
