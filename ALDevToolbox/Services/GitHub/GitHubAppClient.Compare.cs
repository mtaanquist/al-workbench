using System.Globalization;
using System.Text.Json;

namespace ALDevToolbox.Services.GitHub;

/// <summary>One commit a comparison listed: its id, the first line of its message, and its parents in order.</summary>
public sealed record GitHubComparedCommit(string Sha, string Title, IReadOnlyList<string> Parents);

/// <summary>
/// The commits on one side of a comparison that the other side lacks, as GitHub's
/// <c>compare/{base}...{head}</c> lists them.
/// </summary>
/// <param name="AheadBy">How many commits head has that base lacks.</param>
/// <param name="Commits">Those commits, oldest first, as far back as they were read.</param>
/// <param name="Complete">False when the oldest of them were not read.</param>
public sealed record GitHubComparison(int AheadBy, IReadOnlyList<GitHubComparedCommit> Commits, bool Complete);

public sealed partial class GitHubAppClient
{
    /// <summary>Most commits one comparison reads. Far more than a branch carries in ordinary work.</summary>
    internal const int ComparisonCommitLimit = 1000;

    private const int ComparisonCommitsPerPage = 100;

    /// <summary>
    /// The commits <paramref name="head"/> has that <paramref name="baseRef"/> lacks (a
    /// three-dot comparison: from their merge base), oldest first. GitHub lists them
    /// oldest first too, so past <see cref="ComparisonCommitLimit"/> the pages are read
    /// from the newest end: what is left out is the oldest history, never the tip. Null
    /// when either side is not there.
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call, e.g. the two have no history in common.</exception>
    public async Task<GitHubComparison?> CompareCommitsAsync(
        string credential, string owner, string repo, string baseRef, string head, CancellationToken ct = default)
    {
        var first = await ReadComparisonPageAsync(credential, owner, repo, baseRef, head, 1, ct);
        if (first is null) return null;
        var (aheadBy, firstPage) = first.Value;
        var pages = Math.Max(1, (aheadBy + ComparisonCommitsPerPage - 1) / ComparisonCommitsPerPage);
        if (pages == 1)
        {
            return new GitHubComparison(aheadBy, firstPage, firstPage.Count >= aheadBy);
        }

        // Newest page first, each one put in front of the pages read after it.
        var commits = new List<GitHubComparedCommit>();
        for (var page = pages; page >= 1 && commits.Count < ComparisonCommitLimit; page--)
        {
            var read = page == 1 ? firstPage : (await ReadComparisonPageAsync(credential, owner, repo, baseRef, head, page, ct))?.Commits;
            if (read is null) break;
            commits.InsertRange(0, read);
        }
        return new GitHubComparison(aheadBy, commits, commits.Count >= aheadBy);
    }

    private async Task<(int AheadBy, List<GitHubComparedCommit> Commits)?> ReadComparisonPageAsync(
        string credential, string owner, string repo, string baseRef, string head, int page, CancellationToken ct)
    {
        using var request = NewRequest(
            HttpMethod.Get,
            $"{RepoPath(owner, repo)}/compare/{EscapePath(baseRef)}...{EscapePath(head)}"
            + $"?per_page={ComparisonCommitsPerPage}&page={page.ToString(CultureInfo.InvariantCulture)}",
            credential);
        using var document = await SendOrNotFoundAsync(request, ct);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object) return null;
        var root = document.RootElement;
        var aheadBy = root.TryGetProperty("ahead_by", out var ahead) && ahead.TryGetInt32(out var count) ? count : 0;
        var commits = new List<GitHubComparedCommit>();
        if (root.TryGetProperty("commits", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (ReadComparedCommit(item) is { } commit) commits.Add(commit);
            }
        }
        return (aheadBy, commits);
    }

    private static GitHubComparedCommit? ReadComparedCommit(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("sha", out var sha) || sha.GetString() is not { Length: > 0 } id)
        {
            return null;
        }
        var message = item.TryGetProperty("commit", out var commit) && commit.ValueKind == JsonValueKind.Object
                      && commit.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? string.Empty
            : string.Empty;
        var title = message.Split('\n', 2)[0].Trim();
        var parents = new List<string>();
        if (item.TryGetProperty("parents", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var parent in list.EnumerateArray())
            {
                if (parent.ValueKind == JsonValueKind.Object
                    && parent.TryGetProperty("sha", out var p) && p.GetString() is { Length: > 0 } parentSha)
                {
                    parents.Add(parentSha);
                }
            }
        }
        return new GitHubComparedCommit(id, title, parents);
    }
}
