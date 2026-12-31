using System.Text.Json;

namespace ALDevToolbox.Services.GitHub;

public sealed partial class GitHubAppClient
{
    /// <summary>How many pages of a hundred a count reads before it stops.</summary>
    private const int MaxCountPages = 10;

    /// <summary>The most a count reports: ten pages of a hundred.</summary>
    public const int MaxCount = MaxCountPages * 100;

    /// <summary>
    /// How many pull requests are open on <c>{owner}/{repo}</c>, up to <see cref="MaxCount"/>,
    /// or <see langword="null"/> when the credential cannot see the repository.
    /// For the Repositories list's open pull requests column (#1944).
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public Task<int?> CountOpenPullRequestsAsync(string credential, string owner, string repo, CancellationToken ct = default) =>
        CountAsync(credential, $"{RepoPath(owner, repo)}/pulls?state=open", ct);

    /// <summary>
    /// How many branches <c>{owner}/{repo}</c> has, up to <see cref="MaxCount"/>, or
    /// <see langword="null"/> when the credential cannot see the repository.
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public Task<int?> CountBranchesAsync(string credential, string owner, string repo, CancellationToken ct = default) =>
        CountAsync(credential, $"{RepoPath(owner, repo)}/branches?", ct);

    /// <summary>
    /// Pages through a listing that answers a bare array, counting its items. The
    /// listings counted here are short for any repository a team works in, so paging
    /// costs one call in practice and a capped few at worst.
    /// </summary>
    private async Task<int?> CountAsync(string credential, string path, CancellationToken ct)
    {
        var separator = path.EndsWith('?') ? string.Empty : "&";
        var count = 0;
        for (var page = 1; page <= MaxCountPages; page++)
        {
            using var request = NewRequest(HttpMethod.Get, $"{path}{separator}per_page=100&page={page}", credential);
            using var document = await SendOrNotFoundAsync(request, ct);
            if (document is null) return page == 1 ? null : count;
            if (document.RootElement.ValueKind != JsonValueKind.Array) break;
            var returned = document.RootElement.GetArrayLength();
            count += returned;
            if (returned < 100) break;
        }
        return count;
    }
}
