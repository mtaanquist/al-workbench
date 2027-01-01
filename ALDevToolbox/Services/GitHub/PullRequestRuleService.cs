using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>One check on pull requests, as an admin enters it and the worker reads it.</summary>
/// <param name="Kind">What is checked.</param>
/// <param name="BaseBranch">The branch a pull request goes into for the check to apply.</param>
/// <param name="OtherBranch">The second branch the check names, e.g. the one whose commits are kept out.</param>
public sealed record PullRequestRuleInput(PullRequestRuleKind Kind, string BaseBranch, string OtherBranch)
{
    /// <summary>The rule in words, for the settings page and the log.</summary>
    public string Describe() => Kind switch
    {
        PullRequestRuleKind.NoCommitsFromBranch => $"Pull requests into {BaseBranch} must not contain commits from {OtherBranch}",
        _ => Kind.ToString(),
    };
}

/// <summary>A rule a pull request fails: the check's title and its summary, in GitHub's Markdown.</summary>
public sealed record PullRequestRuleViolation(PullRequestRuleInput Rule, string Title, string Summary);

/// <summary>
/// The checks an organisation runs on pull requests before the workbench builds them
/// (Administration → Repositories). A pull request that fails one gets its check on
/// GitHub completed as failed, with the reason, and is not built; a ruleset that
/// requires the check then keeps it from being merged. See
/// <c>.design/github-integration-phase2.md</c>, "Pull request checks".
/// </summary>
public sealed class PullRequestRuleService
{
    /// <summary>Most rules one organisation may keep.</summary>
    public const int MaxRules = 20;

    /// <summary>The field key validation errors come back under.</summary>
    public const string RulesField = "pullRequestRules";

    /// <summary>Most offending commits a failed check lists by name.</summary>
    internal const int ListedCommits = 10;

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly GitHubAppClient _github;
    private readonly ILogger<PullRequestRuleService> _logger;

    public PullRequestRuleService(
        AppDbContext db, IOrganizationContext orgContext, GitHubAppClient github, ILogger<PullRequestRuleService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _github = github;
        _logger = logger;
    }

    /// <summary>The current organisation's rules, oldest first. Empty when none is in scope.</summary>
    public async Task<List<PullRequestRuleInput>> ListAsync(CancellationToken ct = default)
    {
        if (_orgContext.CurrentOrganizationId is null) return [];
        var rows = await _db.PullRequestRules.AsNoTracking()
            .OrderBy(r => r.Id)
            .Select(r => new { r.Kind, r.BaseBranch, r.OtherBranch })
            .ToListAsync(ct);
        return rows.Select(r => new PullRequestRuleInput(r.Kind, r.BaseBranch, r.OtherBranch)).ToList();
    }

    /// <summary>
    /// Replaces the current organisation's rules with <paramref name="rules"/>, keeping
    /// the ones that are unchanged. Needs an authenticated request.
    /// </summary>
    /// <exception cref="PlanValidationException">A branch name is not one git accepts, a rule names one branch twice, or there are too many.</exception>
    public async Task SaveAsync(IReadOnlyList<PullRequestRuleInput> rules, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var orgId = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; service mutation called outside an authenticated request.");

        var wanted = rules
            .Select(r => r with { BaseBranch = r.BaseBranch.Trim(), OtherBranch = r.OtherBranch.Trim() })
            .Distinct()
            .ToList();
        if (Validate(wanted) is { } error)
        {
            throw new PlanValidationException(new Dictionary<string, string> { [RulesField] = error });
        }

        var existing = await _db.PullRequestRules.OrderBy(r => r.Id).ToListAsync(ct);
        var stale = existing.Where(e => !wanted.Contains(new PullRequestRuleInput(e.Kind, e.BaseBranch, e.OtherBranch))).ToList();
        var added = wanted.Where(w => !existing.Any(e => new PullRequestRuleInput(e.Kind, e.BaseBranch, e.OtherBranch) == w)).ToList();
        if (stale.Count == 0 && added.Count == 0) return;

        _db.PullRequestRules.RemoveRange(stale);
        var now = DateTime.UtcNow;
        _db.PullRequestRules.AddRange(added.Select(a => new PullRequestRule
        {
            OrganizationId = orgId,
            Kind = a.Kind,
            BaseBranch = a.BaseBranch,
            OtherBranch = a.OtherBranch,
            CreatedAt = now,
        }));
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation(
            "Org {OrgId} set its pull request checks: {Rules}.",
            orgId, wanted.Count == 0 ? "none" : string.Join("; ", wanted.Select(w => w.Describe())));
    }

    private static string? Validate(List<PullRequestRuleInput> rules)
    {
        if (rules.Count > MaxRules) return $"Keep at most {MaxRules} checks.";
        return rules.Select(ValidateRule).FirstOrDefault(e => e is not null);
    }

    /// <summary>
    /// What is wrong with one rule as typed, or null when nothing is. The page asks before
    /// it adds the rule to its list; <see cref="SaveAsync"/> asks again.
    /// </summary>
    public static string? ValidateRule(PullRequestRuleInput rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!Enum.IsDefined(rule.Kind)) return "Choose what to check.";
        var (into, other) = (rule.BaseBranch.Trim(), rule.OtherBranch.Trim());
        if (into.Length == 0 || other.Length == 0) return "Name both branches, e.g. main and test.";
        foreach (var branch in new[] { into, other })
        {
            if (!GitBranchName.IsValid(branch)) return $"\"{branch}\" is not a branch name. Branch names have no spaces, e.g. main.";
        }
        return string.Equals(into, other, StringComparison.Ordinal)
            ? $"Name two different branches, e.g. main and test, not {into} twice."
            : null;
    }

    /// <summary>
    /// The first of the current organisation's rules that pull request head
    /// <paramref name="headSha"/>, going into <paramref name="baseRef"/>, fails; null when
    /// it passes them all. A rule GitHub cannot answer for is passed and logged: the
    /// check is a guard against a mistake, and a GitHub outage must not stop every build.
    /// </summary>
    public async Task<PullRequestRuleViolation?> FindViolationAsync(
        long installationId, string repositoryFullName, string baseRef, string headSha, string headRef, CancellationToken ct = default)
    {
        var rules = (await ListAsync(ct))
            .Where(r => string.Equals(r.BaseBranch, baseRef, StringComparison.Ordinal))
            .ToList();
        if (rules.Count == 0 || repositoryFullName.Split('/') is not [var owner, var repo]) return null;

        foreach (var rule in rules)
        {
            try
            {
                var token = await _github.GetInstallationTokenAsync(installationId, ct);
                var violation = rule.Kind switch
                {
                    PullRequestRuleKind.NoCommitsFromBranch => await FindCommitsFromBranchAsync(token, owner, repo, rule, headSha, headRef, ct),
                    _ => null,
                };
                if (violation is not null) return violation;
            }
            catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
            {
                _logger.LogWarning(ex,
                    "Could not check \"{Rule}\" on {Repository}@{HeadSha}; passing it.", rule.Describe(), repositoryFullName, headSha);
            }
        }
        return null;
    }

    /// <summary>
    /// Whether the head carries commits that reached <see cref="PullRequestRuleInput.OtherBranch"/>
    /// directly: those on its first-parent line that the base lacks. That line is the
    /// branch's own history - commits made on it, pushes to it, and the merges that
    /// brought work in - so a branch cut from it, or with it merged in, always carries
    /// one. A feature branch that was itself merged into it sits off that line, behind
    /// its merge commit, so opening a second pull request for the same branch into the
    /// base passes. (A feature branch fast-forwarded into it cannot be told apart.)
    /// </summary>
    private async Task<PullRequestRuleViolation?> FindCommitsFromBranchAsync(
        string token, string owner, string repo, PullRequestRuleInput rule, string headSha, string headRef, CancellationToken ct)
    {
        var onOther = await _github.CompareCommitsAsync(token, owner, repo, rule.BaseBranch, rule.OtherBranch, ct);
        // No such branch in this repository, or nothing on it the base lacks.
        if (onOther is null || onOther.AheadBy == 0) return null;
        var tip = await _github.GetBranchHeadShaAsync(token, owner, repo, rule.OtherBranch, ct);
        if (tip is null) return null;

        var parents = onOther.Commits.ToDictionary(c => c.Sha, c => c.Parents, StringComparer.Ordinal);
        var line = new HashSet<string>(StringComparer.Ordinal);
        for (var sha = tip; sha is not null && parents.TryGetValue(sha, out var ps) && line.Add(sha);)
        {
            sha = ps.Count > 0 ? ps[0] : null;
        }

        var onHead = await _github.CompareCommitsAsync(token, owner, repo, rule.BaseBranch, headSha, ct);
        if (onHead is null) return null;
        var offending = onHead.Commits.Where(c => line.Contains(c.Sha)).ToList();
        if (offending.Count == 0) return null;

        return new PullRequestRuleViolation(
            rule,
            $"Contains commits from {rule.OtherBranch}",
            CommitsFromBranchSummary(rule, offending, headRef));
    }

    private static string CommitsFromBranchSummary(PullRequestRuleInput rule, List<GitHubComparedCommit> offending, string headRef)
    {
        var lines = new List<string>
        {
            $"This branch has {offending.Count} commit{(offending.Count == 1 ? "" : "s")} from `{rule.OtherBranch}`, "
            + $"so merging it into `{rule.BaseBranch}` would take {(offending.Count == 1 ? "it" : "them")} along. "
            + $"This usually means the branch was created from `{rule.OtherBranch}` instead of `{rule.BaseBranch}`, "
            + $"or `{rule.OtherBranch}` was merged into it.",
            "",
            $"Commits from `{rule.OtherBranch}`:",
        };
        // Newest first: the one nearest the branch point is the one people recognise.
        lines.AddRange(offending.AsEnumerable().Reverse().Take(ListedCommits)
            .Select(c => $"- `{c.Sha[..Math.Min(7, c.Sha.Length)]}` {c.Title}"));
        if (offending.Count > ListedCommits)
        {
            lines.Add($"- and {offending.Count - ListedCommits} more");
        }
        lines.AddRange(
        [
            "",
            $"To fix it, start a new branch from `{rule.BaseBranch}`, copy only your own commits onto it, "
            + "and push it over this branch. The check runs again on the push.",
            "",
            "```",
            "git fetch origin",
            $"git switch -c fixed origin/{rule.BaseBranch}",
            "git cherry-pick <your commits, oldest first>",
            $"git push --force-with-lease origin fixed:{(headRef.Length > 0 ? headRef : "<this branch>")}",
            "```",
            "",
            "An admin can change these checks in AL Workbench, under Administration \u2192 Repositories.",
        ]);
        return string.Join('\n', lines);
    }
}
