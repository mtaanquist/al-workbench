using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>One check on pull requests, as an admin enters it and the worker reads it.</summary>
/// <param name="Kind">What is checked.</param>
/// <param name="BaseBranch">
/// The branch a pull request goes into for the check to apply, or null for each
/// repository's default branch.
/// </param>
/// <param name="OtherBranch">The second branch the check names, e.g. the one whose commits are kept out; null for kinds that name none.</param>
/// <param name="Enabled">False when switched off but kept.</param>
public sealed record PullRequestRuleInput(PullRequestRuleKind Kind, string? BaseBranch, string? OtherBranch, bool Enabled = true)
{
    /// <summary>The branch the rule is about, in words: its name, or "the default branch".</summary>
    public string BaseLabel => BaseBranch ?? "the default branch";

    /// <summary>What identifies the rule, whether or not it is switched on.</summary>
    public (PullRequestRuleKind Kind, string? BaseBranch, string? OtherBranch) Key => (Kind, BaseBranch, OtherBranch);

    /// <summary>The rule in words, for the page and the log.</summary>
    public string Describe() => Kind switch
    {
        PullRequestRuleKind.NoCommitsFromBranch => $"Block pull requests into {BaseLabel} that contain commits from {OtherBranch}",
        PullRequestRuleKind.NoCompilerWarnings => $"Fail pull requests into {BaseLabel} that have compiler warnings",
        PullRequestRuleKind.NotNewerThanProduction => $"Fail pull requests into {BaseLabel} that need a newer Business Central than production",
        _ => Kind.ToString(),
    };

    /// <summary>Whether a pull request into <paramref name="baseRef"/> is checked, given the repository's default branch.</summary>
    public bool AppliesTo(string baseRef, string defaultBranch) =>
        Enabled && baseRef.Length > 0 && string.Equals(BaseBranch ?? defaultBranch, baseRef, StringComparison.Ordinal);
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
        AppDbContext db,
        IOrganizationContext orgContext,
        GitHubAppClient github,
        ILogger<PullRequestRuleService> logger)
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
            .Select(r => new { r.Kind, r.BaseBranch, r.OtherBranch, r.Enabled })
            .ToListAsync(ct);
        return rows.Select(r => new PullRequestRuleInput(r.Kind, r.BaseBranch, r.OtherBranch, r.Enabled)).ToList();
    }

    /// <summary>
    /// Replaces the current organisation's rules with <paramref name="rules"/>, keeping
    /// the ones that are unchanged. Needs an authenticated request.
    /// </summary>
    /// <exception cref="PlanValidationException">See <see cref="ValidateRules"/>.</exception>
    public async Task SaveAsync(IReadOnlyList<PullRequestRuleInput> rules, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var orgId = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; service mutation called outside an authenticated request.");

        var wanted = Normalise(rules);
        if (ValidateRules(wanted) is { } error)
        {
            throw new PlanValidationException(new Dictionary<string, string> { [RulesField] = error });
        }

        var existing = await _db.PullRequestRules.OrderBy(r => r.Id).ToListAsync(ct);
        var wantedByKey = wanted.ToDictionary(w => w.Key);
        var stale = existing.Where(e => !wantedByKey.ContainsKey((e.Kind, e.BaseBranch, e.OtherBranch))).ToList();
        var toggled = existing
            .Where(e => wantedByKey.TryGetValue((e.Kind, e.BaseBranch, e.OtherBranch), out var w) && w.Enabled != e.Enabled)
            .ToList();
        var added = wanted.Where(w => !existing.Any(e => (e.Kind, e.BaseBranch, e.OtherBranch) == w.Key)).ToList();
        if (stale.Count == 0 && toggled.Count == 0 && added.Count == 0) return;

        _db.PullRequestRules.RemoveRange(stale);
        foreach (var row in toggled) row.Enabled = !row.Enabled;
        var now = DateTime.UtcNow;
        _db.PullRequestRules.AddRange(added.Select(a => new PullRequestRule
        {
            OrganizationId = orgId,
            Kind = a.Kind,
            BaseBranch = a.BaseBranch,
            OtherBranch = a.OtherBranch,
            Enabled = a.Enabled,
            CreatedAt = now,
        }));
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation(
            "Org {OrgId} set its pull request checks: {Rules}.",
            orgId, wanted.Count == 0 ? "none" : string.Join("; ", wanted.Select(w => w.Describe() + (w.Enabled ? "" : " (off)"))));
    }

    /// <summary>
    /// Each rule trimmed, a blank base read as the default branch, a second branch kept only
    /// where the kind names one, and each rule once (the last one typed wins its switch).
    /// </summary>
    private static List<PullRequestRuleInput> Normalise(IEnumerable<PullRequestRuleInput> rules) =>
        rules.Select(r => r with
            {
                BaseBranch = string.IsNullOrWhiteSpace(r.BaseBranch) ? null : r.BaseBranch.Trim(),
                OtherBranch = r.Kind.NeedsOtherBranch() ? (r.OtherBranch ?? string.Empty).Trim() : null,
            })
            .GroupBy(r => r.Key)
            .Select(g => g.Last())
            .ToList();

    /// <summary>
    /// What is wrong with a whole set of rules, or null when nothing is: too many, or one
    /// of them (see <see cref="ValidateRule"/>). The page asks before it saves anything.
    /// </summary>
    public static string? ValidateRules(IReadOnlyList<PullRequestRuleInput> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var normalised = Normalise(rules);
        if (normalised.Count > MaxRules) return $"Keep at most {MaxRules} checks.";
        return normalised.Select(ValidateRule).FirstOrDefault(e => e is not null);
    }

    /// <summary>
    /// What is wrong with one rule as typed, or null when nothing is: a branch name git
    /// would not accept, a missing branch, or one branch named twice. A null base is each
    /// repository's default branch.
    /// </summary>
    public static string? ValidateRule(PullRequestRuleInput rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!Enum.IsDefined(rule.Kind)) return "Choose what to check.";
        var into = rule.BaseBranch?.Trim();
        if (into is { Length: 0 }) return "Name the branch pull requests go into, e.g. main, or choose the default branch.";
        if (into is not null && !GitBranchName.IsValid(into)) return $"\"{into}\" is not a branch name. Branch names have no spaces, e.g. main.";
        if (!rule.Kind.NeedsOtherBranch()) return null;

        var other = (rule.OtherBranch ?? string.Empty).Trim();
        if (other.Length == 0) return "Name the branch whose commits to block, e.g. test.";
        if (!GitBranchName.IsValid(other)) return $"\"{other}\" is not a branch name. Branch names have no spaces, e.g. test.";
        return string.Equals(into, other, StringComparison.Ordinal)
            ? $"Name two different branches, e.g. main and test, not {into} twice."
            : null;
    }

    /// <summary>
    /// The first of <paramref name="rules"/> that pull request head <paramref name="headSha"/>
    /// (branch <paramref name="headRef"/>), going into <paramref name="baseRef"/>, fails;
    /// null when it passes them all. A rule GitHub cannot answer for is passed and logged:
    /// the check is a guard against a mistake, and a GitHub outage must not stop every build.
    /// </summary>
    public async Task<PullRequestRuleViolation?> FindViolationAsync(
        IReadOnlyList<PullRequestRuleInput> rules,
        long installationId, string repositoryFullName, string baseRef, string defaultBranch,
        string headSha, string headRef, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var applying = rules.Where(r => r.Kind.RunsBeforeBuild() && r.AppliesTo(baseRef, defaultBranch)).ToList();
        if (applying.Count == 0 || repositoryFullName.Split('/') is not [var owner, var repo]) return null;

        foreach (var rule in applying)
        {
            try
            {
                var token = await _github.GetInstallationTokenAsync(installationId, ct);
                var violation = rule.Kind switch
                {
                    PullRequestRuleKind.NoCommitsFromBranch =>
                        await FindCommitsFromBranchAsync(token, owner, repo, rule, rule.OtherBranch!, baseRef, headSha, headRef, ct),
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
    ///
    /// <para>Both comparisons keep their newest commits when they are too long to read
    /// whole, so a line cut short is missing only its oldest part. A branch cut from
    /// that far back is missed; the log says when the line was cut short.</para>
    /// </summary>
    private async Task<PullRequestRuleViolation?> FindCommitsFromBranchAsync(
        string token, string owner, string repo, PullRequestRuleInput rule, string other, string baseRef,
        string headSha, string headRef, CancellationToken ct)
    {
        // The tip first, then the comparison at that commit, so a push to the branch
        // in between cannot leave the tip outside what was compared.
        var tip = await _github.GetBranchHeadShaAsync(token, owner, repo, other, ct);
        if (tip is null) return null;
        // The base pinned to a commit too: the comparisons read several pages each, and a
        // base that moved between them would shift the pages under the reader.
        var baseSha = await _github.GetBranchHeadShaAsync(token, owner, repo, baseRef, ct);
        if (baseSha is null) return null;
        var onOther = await _github.CompareCommitsAsync(token, owner, repo, baseSha, tip, ct);
        if (onOther is null || onOther.AheadBy == 0) return null;

        var parents = onOther.Commits.ToDictionary(c => c.Sha, c => c.Parents, StringComparer.Ordinal);
        var line = new HashSet<string>(StringComparer.Ordinal);
        for (var sha = tip; sha is not null && parents.TryGetValue(sha, out var ps) && line.Add(sha);)
        {
            sha = ps.Count > 0 ? ps[0] : null;
        }
        if (!onOther.Complete)
        {
            _logger.LogInformation(
                "{Branch} on {Owner}/{Repo} is {AheadBy} commits ahead of {Base}; checking against its newest {Read}.",
                other, owner, repo, onOther.AheadBy, baseRef, onOther.Commits.Count);
        }

        var onHead = await _github.CompareCommitsAsync(token, owner, repo, baseSha, headSha, ct);
        if (onHead is null) return null;
        var offending = onHead.Commits.Where(c => line.Contains(c.Sha)).ToList();
        if (offending.Count == 0) return null;

        return new PullRequestRuleViolation(
            rule,
            $"Contains commits from {other}",
            CommitsFromBranchSummary(other, baseRef, offending, headRef));
    }

    /// <summary>
    /// The first of the organisation's after-build rules that a finished, error-free pull
    /// request build fails; null when it passes them all, when there are none, or when
    /// the branch it goes into cannot be read. Called as the build's check is completed.
    /// </summary>
    /// <param name="warnings">Compiler warnings in the repository under review.</param>
    /// <param name="bcVersion">The Business Central version the build compiled against, Major.Minor.</param>
    public async Task<PullRequestRuleViolation?> FindBuildViolationAsync(
        long installationId, string repositoryFullName, int pullRequestNumber, int projectId,
        int warnings, string? bcVersion, CancellationToken ct = default)
    {
        var rules = (await ListAsync(ct)).Where(r => r.Enabled && !r.Kind.RunsBeforeBuild()).ToList();
        if (rules.Count == 0 || repositoryFullName.Split('/') is not [var owner, var repo]) return null;

        string baseRef, defaultBranch = string.Empty;
        try
        {
            var token = await _github.GetInstallationTokenAsync(installationId, ct);
            var pullRequest = await _github.GetPullRequestHeadAsync(token, owner, repo, pullRequestNumber, ct);
            if (pullRequest is not { BaseRef.Length: > 0 }) return null;
            baseRef = pullRequest.BaseRef;
            if (rules.Any(r => r.BaseBranch is null))
            {
                defaultBranch = (await _github.GetMergeMethodsAsync(token, owner, repo, ct)).DefaultBranch;
            }
        }
        catch (Exception ex) when (ex is GitHubApiException or GitHubAppNotConfiguredException or HttpRequestException)
        {
            _logger.LogWarning(ex,
                "Could not read where {Repository}#{Number} goes; its after-build checks are passed.", repositoryFullName, pullRequestNumber);
            return null;
        }

        foreach (var rule in rules.Where(r => r.AppliesTo(baseRef, defaultBranch)))
        {
            var violation = rule.Kind switch
            {
                PullRequestRuleKind.NoCompilerWarnings when warnings > 0 => new PullRequestRuleViolation(
                    rule,
                    warnings == 1 ? "1 compiler warning" : $"{warnings} compiler warnings",
                    $"Your organisation treats compiler warnings as errors in pull requests into `{baseRef}`. "
                    + "Every warning in this repository counts, not only those in the changed files; "
                    + "they are listed below and in the build in AL Workbench. Fix them, then push again."),
                PullRequestRuleKind.NotNewerThanProduction => await FindNewerThanProductionAsync(rule, projectId, bcVersion, ct),
                _ => null,
            };
            if (violation is not null) return violation;
        }
        return null;
    }

    /// <summary>
    /// Whether the build compiled against a newer Business Central than the solution's
    /// production environment runs: the environment the Repositories list measures it
    /// against (production, else a sandbox, else a version set by hand on an on-premises
    /// solution). A solution with none, or a build with no version, passes.
    /// </summary>
    private async Task<PullRequestRuleViolation?> FindNewerThanProductionAsync(
        PullRequestRuleInput rule, int projectId, string? bcVersion, CancellationToken ct)
    {
        if (MajorMinor(bcVersion) is not { } built) return null;
        var yardsticks = await DependencyDriftService.YardstickEnvironmentsAsync(_db, [projectId], ct);
        if (!yardsticks.TryGetValue(projectId, out var environment) || MajorMinor(environment.Version) is not { } running) return null;
        if (built <= running) return null;

        var where = environment.SetByHand
            ? "the version set on the solution"
            : $"{environment.Name} ({environment.Type.ToLowerInvariant()})";
        return new PullRequestRuleViolation(
            rule,
            $"Needs Business Central {built.Major}.{built.Minor}, newer than {running.Major}.{running.Minor}",
            $"This pull request builds against Business Central {built.Major}.{built.Minor}, newer than {where} runs "
            + $"({running.Major}.{running.Minor}). Merged, it would give apps that cannot be installed there until the "
            + "environment is updated. Lower `application` (and `platform`) in app.json, or update the environment first.");
    }

    private static Version? MajorMinor(string? version)
    {
        var segments = (version ?? string.Empty).Trim().Split('.');
        return segments.Length >= 2 && int.TryParse(segments[0], out var major) && int.TryParse(segments[1], out var minor)
            ? new Version(major, minor)
            : null;
    }

    private static string CommitsFromBranchSummary(
        string other, string baseRef, List<GitHubComparedCommit> offending, string headRef)
    {
        var lines = new List<string>
        {
            $"This branch has {offending.Count} commit{(offending.Count == 1 ? "" : "s")} from `{other}`, "
            + $"so merging it into `{baseRef}` would take {(offending.Count == 1 ? "it" : "them")} along. "
            + $"This usually means the branch was created from `{other}` instead of `{baseRef}`, "
            + $"or `{other}` was merged into it.",
            "",
            $"Commits from `{other}`:",
        };
        // Newest first: the one nearest the branch point is the one people recognise.
        lines.AddRange(offending.AsEnumerable().Reverse().Take(ListedCommits)
            .Select(c => $"- `{c.Sha[..Math.Min(7, c.Sha.Length)]}` {c.Title.Replace('`', '\'')}"));
        if (offending.Count > ListedCommits)
        {
            lines.Add($"- and {offending.Count - ListedCommits} more");
        }
        lines.AddRange(
        [
            "",
            $"To fix it, start a new branch from `{baseRef}`, copy only your own commits onto it, "
            + "and push it over this branch. The check runs again on the push.",
            "",
            // A tilde fence: git refuses "~" in a branch name, so no name can close it.
            "~~~",
            "git fetch origin",
            $"git switch -c fixed origin/{baseRef}",
            "git cherry-pick <your commits, oldest first>",
            $"git push --force-with-lease origin fixed:{(headRef.Length > 0 ? headRef : "<this branch>")}",
            "~~~",
            "",
            "An admin can change these checks in AL Workbench, under Administration \u2192 Repositories.",
        ]);
        return string.Join('\n', lines);
    }
}
