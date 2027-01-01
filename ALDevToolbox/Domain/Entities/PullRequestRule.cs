using ALDevToolbox.Domain.ValueObjects;

namespace ALDevToolbox.Domain.Entities;

/// <summary>
/// One check an organisation runs on pull requests before the workbench builds them
/// (Administration → Repositories). Applies to every repository a solution tracks; a
/// repository without the branches a rule names passes it. See
/// <c>Services.GitHub.PullRequestRuleService</c>.
/// </summary>
public class PullRequestRule
{
    public int Id { get; set; }

    /// <summary>Owning organisation. EF query filter scopes reads to it.</summary>
    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    /// <summary>What the rule checks.</summary>
    public PullRequestRuleKind Kind { get; set; }

    /// <summary>
    /// The branch a pull request goes into for the rule to apply, e.g. <c>main</c>, or null
    /// for each repository's default branch.
    /// </summary>
    public string? BaseBranch { get; set; }

    /// <summary>
    /// The second branch the rule names, e.g. <c>test</c> for
    /// <see cref="PullRequestRuleKind.NoCommitsFromBranch"/>. Null for kinds that name none.
    /// </summary>
    public string? OtherBranch { get; set; }

    /// <summary>False when an admin switched the rule off without removing it.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>When the rule was added (UTC).</summary>
    public DateTime CreatedAt { get; set; }
}
