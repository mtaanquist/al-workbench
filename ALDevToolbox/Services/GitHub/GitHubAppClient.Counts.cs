using System.Net;
using System.Text.Json;

namespace ALDevToolbox.Services.GitHub;

public sealed partial class GitHubAppClient
{
    /// <summary>
    /// How many pull requests are open on <c>{owner}/{repo}</c>, or
    /// <see langword="null"/> when the credential cannot see the repository.
    /// For the Repositories list's open pull requests column (#1944).
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public Task<int?> CountOpenPullRequestsAsync(string credential, string owner, string repo, CancellationToken ct = default) =>
        CountAsync(credential, $"{RepoPath(owner, repo)}/pulls?state=open", ct);

    /// <summary>
    /// How many branches <c>{owner}/{repo}</c> has, or <see langword="null"/> when the
    /// credential cannot see the repository.
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public Task<int?> CountBranchesAsync(string credential, string owner, string repo, CancellationToken ct = default) =>
        CountAsync(credential, $"{RepoPath(owner, repo)}/branches?", ct);

    /// <summary>
    /// Counts a listing that answers a bare array in one call, whatever its length: asked
    /// for one item a page, GitHub's <c>Link</c> header names the last page, and its
    /// number is the count. A listing of one page or none sends no <c>Link</c> header,
    /// and the body holds the one item or nothing.
    /// </summary>
    private async Task<int?> CountAsync(string credential, string path, CancellationToken ct)
    {
        var separator = path.EndsWith('?') ? string.Empty : "&";
        using var request = NewRequest(HttpMethod.Get, $"{path}{separator}per_page=1", credential);
        using var response = await SendRawAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogDebug("GitHub has nothing at {Method} {Path}.", request.Method, request.RequestUri);
            return null;
        }
        if (!response.IsSuccessStatusCode)
        {
            var (message, documentationUrl) = ReadError(body);
            _logger.LogWarning(
                "GitHub refused {Method} {Path} with {Status}: {Message}",
                request.Method, request.RequestUri, (int)response.StatusCode, message);
            throw new GitHubApiException(response.StatusCode, message, documentationUrl);
        }

        if (response.Headers.TryGetValues("Link", out var links) && LastPage(string.Join(',', links)) is { } last)
        {
            return last;
        }
        using var document = ParseOrThrow(body, request.RequestUri?.ToString());
        return document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.GetArrayLength() : 0;
    }

    /// <summary>
    /// The <c>page</c> number of the <c>rel="last"</c> link in GitHub's <c>Link</c>
    /// header, or null when it names none (the last page itself carries no such link).
    /// </summary>
    internal static int? LastPage(string linkHeader)
    {
        foreach (var part in linkHeader.Split(','))
        {
            if (!part.Contains("rel=\"last\"", StringComparison.Ordinal)) continue;
            var open = part.IndexOf('<');
            var close = part.IndexOf('>');
            if (open < 0 || close <= open) continue;
            if (!Uri.TryCreate(part[(open + 1)..close], UriKind.Absolute, out var uri)) continue;
            foreach (var pair in uri.Query.TrimStart('?').Split('&'))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0 && pair[..eq] == "page"
                    && int.TryParse(pair[(eq + 1)..], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var page)
                    && page > 0)
                {
                    return page;
                }
            }
        }
        return null;
    }
}
