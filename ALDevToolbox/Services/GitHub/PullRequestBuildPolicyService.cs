using ALDevToolbox.Data;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>An organisation's choice of which pull requests the workbench builds.</summary>
/// <param name="Branches">Every pull request, those into the default branch, or those into <paramref name="ListedBranches"/>.</param>
/// <param name="ListedBranches">The branches built when <paramref name="Branches"/> is <see cref="PullRequestBuildBranches.Listed"/>.</param>
public sealed record PullRequestBuildSettings(PullRequestBuildBranches Branches, IReadOnlyList<string> ListedBranches)
{
    /// <summary>What an organisation that never chose gets: every pull request is built.</summary>
    public static PullRequestBuildSettings Default { get; } = new(PullRequestBuildBranches.All, []);

    /// <summary>
    /// Whether a pull request into <paramref name="baseBranch"/> is built. A delivery that
    /// did not name the default branch is built under <see cref="PullRequestBuildBranches.DefaultBranch"/>:
    /// building one too many is cheaper than leaving one unbuilt.
    /// </summary>
    public bool Builds(string baseBranch, string defaultBranch) => Branches switch
    {
        PullRequestBuildBranches.All => true,
        PullRequestBuildBranches.DefaultBranch =>
            defaultBranch.Length == 0 || string.Equals(baseBranch, defaultBranch, StringComparison.Ordinal),
        PullRequestBuildBranches.Listed => ListedBranches.Contains(baseBranch, StringComparer.Ordinal),
        _ => true,
    };
}

/// <summary>
/// Reads and saves which pull requests the organisation builds, by the branch they go
/// into (Administration → Repositories). The pull-request worker asks
/// <see cref="PullRequestBuildSettings.Builds"/> before it queues a build.
/// </summary>
public sealed class PullRequestBuildPolicyService
{
    /// <summary>Most branches one organisation may list. Far more than anybody keeps long-lived.</summary>
    public const int MaxListedBranches = 50;

    /// <summary>The field key validation errors come back under.</summary>
    public const string BranchListField = "pullRequestBuildBranchList";

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ILogger<PullRequestBuildPolicyService> _logger;

    public PullRequestBuildPolicyService(AppDbContext db, IOrganizationContext orgContext, ILogger<PullRequestBuildPolicyService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _logger = logger;
    }

    /// <summary>The current organisation's choice, or <see cref="PullRequestBuildSettings.Default"/> when none is in scope or saved.</summary>
    public async Task<PullRequestBuildSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        var orgId = _orgContext.CurrentOrganizationId;
        if (orgId is null) return PullRequestBuildSettings.Default;
        var row = await _db.OrganizationSettings.AsNoTracking()
            .Where(s => s.OrganizationId == orgId.Value)
            .Select(s => new { s.PullRequestBuildBranches, s.PullRequestBuildBranchList })
            .FirstOrDefaultAsync(ct);
        return row is null
            ? PullRequestBuildSettings.Default
            : new PullRequestBuildSettings(row.PullRequestBuildBranches, row.PullRequestBuildBranchList);
    }

    /// <summary>
    /// Splits what an admin typed into branch names: separated by commas, trimmed, empty
    /// entries dropped, each name once in the order first typed.
    /// </summary>
    public static List<string> ParseBranchList(string? text) =>
        (text ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Saves the current organisation's choice. <see cref="PullRequestBuildBranches.Listed"/>
    /// needs at least one branch, and every listed name must be one git accepts; the list
    /// is kept under the other two choices. Needs an authenticated request.
    /// </summary>
    /// <exception cref="PlanValidationException">The list is empty, too long, or names something that is not a branch.</exception>
    public async Task SaveSettingsAsync(PullRequestBuildSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var orgId = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; service mutation called outside an authenticated request.");

        var branches = settings.ListedBranches.Distinct(StringComparer.Ordinal).ToList();
        var invalid = branches.Where(b => !GitBranchName.IsValid(b)).ToList();
        string? error = null;
        if (!Enum.IsDefined(settings.Branches))
            error = "Choose which pull requests to build.";
        else if (invalid.Count > 0)
            error = $"\"{invalid[0]}\" is not a branch name. Branch names have no spaces; separate them with commas, e.g. main, release.";
        else if (branches.Count > MaxListedBranches)
            error = $"List at most {MaxListedBranches} branches.";
        else if (settings.Branches == PullRequestBuildBranches.Listed && branches.Count == 0)
            error = "Name at least one branch, e.g. main, release.";
        if (error is not null)
        {
            throw new PlanValidationException(new Dictionary<string, string> { [BranchListField] = error });
        }

        var row = await _db.OrganizationSettings.FirstOrDefaultAsync(s => s.OrganizationId == orgId, ct);
        if (row is null)
        {
            row = new Domain.Entities.OrganizationSettings { OrganizationId = orgId };
            _db.OrganizationSettings.Add(row);
        }
        if (row.PullRequestBuildBranches == settings.Branches && row.PullRequestBuildBranchList.SequenceEqual(branches, StringComparer.Ordinal))
        {
            return;
        }
        row.PullRequestBuildBranches = settings.Branches;
        row.PullRequestBuildBranchList = branches;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation(
            "Org {OrgId} set pull request builds to {Branches} (listed: {ListedBranches}).",
            orgId, settings.Branches, string.Join(", ", branches));
    }
}
