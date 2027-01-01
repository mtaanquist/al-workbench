using System.Text.Json;

namespace ALDevToolbox.Services.GitHub;

public sealed partial class GitHubAppClient
{
    /// <summary>
    /// The most files GitHub lists for one pull request. A pull request that changes
    /// more is listed only this far, so a caller cannot tell what the rest were.
    /// </summary>
    internal const int PullRequestFileListLimit = 3000;

    private const int PullRequestFilesPerPage = 100;

    /// <summary>
    /// Every path pull request <paramref name="number"/> adds, changes, removes or renames,
    /// with a rename counted under both its old and its new name. Null when the list
    /// cannot be complete (GitHub stops at <see cref="PullRequestFileListLimit"/> files) or
    /// the pull request is not there.
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public async Task<IReadOnlyList<string>?> ListPullRequestFilesAsync(
        string credential, string owner, string repo, int number, CancellationToken ct = default)
    {
        var paths = new List<string>();
        var listed = 0;
        for (var page = 1; listed < PullRequestFileListLimit; page++)
        {
            using var request = NewRequest(
                HttpMethod.Get,
                $"{RepoPath(owner, repo)}/pulls/{number}/files?per_page={PullRequestFilesPerPage}&page={page}",
                credential);
            using var document = await SendOrNotFoundAsync(request, ct);
            if (document is null || document.RootElement.ValueKind != JsonValueKind.Array) return null;

            var count = 0;
            foreach (var file in document.RootElement.EnumerateArray())
            {
                count++;
                if (file.ValueKind != JsonValueKind.Object) return null;
                if (file.TryGetProperty("filename", out var name) && name.GetString() is { Length: > 0 } path)
                {
                    paths.Add(path);
                }
                else
                {
                    return null;
                }
                if (file.TryGetProperty("previous_filename", out var previous) && previous.GetString() is { Length: > 0 } old)
                {
                    paths.Add(old);
                }
            }
            listed += count;
            if (count < PullRequestFilesPerPage) return paths;
        }
        // Exactly at the limit is indistinguishable from past it.
        return null;
    }
}
