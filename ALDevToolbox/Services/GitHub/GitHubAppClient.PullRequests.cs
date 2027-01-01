using System.Globalization;
using System.Text.Json;

namespace ALDevToolbox.Services.GitHub;

/// <summary>An open pull request as the Repositories list's "Build again" dialog lists it.</summary>
public sealed record GitHubOpenPullRequest(
    int Number,
    string Title,
    string AuthorLogin,
    string HeadSha,
    string HtmlUrl,
    DateTimeOffset? UpdatedAt);

public sealed partial class GitHubAppClient
{
    /// <summary>How many open pull requests <see cref="ListOpenPullRequestsAsync"/> reads: one page, newest first.</summary>
    internal const int OpenPullRequestListLimit = 50;

    /// <summary>
    /// Pull request <paramref name="number"/> as GitHub answers it, in the same shape as
    /// the <c>pull_request</c> object of a webhook delivery, with the repository it is on
    /// under <c>base.repo</c>. Null when there is no such pull request for this
    /// credential. The caller disposes the document.
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public async Task<JsonDocument?> GetPullRequestDocumentAsync(
        string credential, string owner, string repo, int number, CancellationToken ct = default)
    {
        using var request = NewRequest(
            HttpMethod.Get, $"{RepoPath(owner, repo)}/pulls/{number.ToString(CultureInfo.InvariantCulture)}", credential);
        return await SendOrNotFoundAsync(request, ct);
    }

    /// <summary>
    /// The repository's open pull requests, most recently updated first, up to
    /// <see cref="OpenPullRequestListLimit"/>. Empty when the repository is not there
    /// for this credential.
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public async Task<IReadOnlyList<GitHubOpenPullRequest>> ListOpenPullRequestsAsync(
        string credential, string owner, string repo, CancellationToken ct = default)
    {
        using var request = NewRequest(
            HttpMethod.Get,
            $"{RepoPath(owner, repo)}/pulls?state=open&sort=updated&direction=desc&per_page={OpenPullRequestListLimit}",
            credential);
        using var document = await SendOrNotFoundAsync(request, ct);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Array) return [];

        var pulls = new List<GitHubOpenPullRequest>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var number = item.TryGetProperty("number", out var n) && n.TryGetInt32(out var value) ? value : 0;
            var headSha = item.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object
                ? String(head, "sha") : null;
            if (number <= 0 || headSha is null) continue;
            var author = item.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object
                ? String(user, "login") : null;
            var updated = String(item, "updated_at") is { } stamp
                          && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                ? at : (DateTimeOffset?)null;
            pulls.Add(new GitHubOpenPullRequest(
                number, String(item, "title") ?? string.Empty, author ?? string.Empty, headSha,
                String(item, "html_url") ?? string.Empty, updated));
        }
        return pulls;

        static string? String(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
