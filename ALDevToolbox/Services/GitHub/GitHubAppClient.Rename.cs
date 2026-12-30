using System.Net;

namespace ALDevToolbox.Services.GitHub;

/// <summary>What <c>PATCH /repos/{owner}/{repo}</c> with a new name did.</summary>
public enum GitHubRepositoryRenameOutcome
{
    /// <summary>The repository now has the new name.</summary>
    Renamed,

    /// <summary>The owner already has a repository by that name.</summary>
    NameTaken,

    /// <summary>The person may not change the repository's settings, or cannot see it at all.</summary>
    NotPermitted,

    /// <summary>GitHub would not take the name for another reason; <see cref="GitHubRepositoryRenameResult.Message"/> says which.</summary>
    Invalid,
}

/// <summary>
/// The outcome of renaming a repository, with the repository as GitHub now has it
/// when the rename went through. The refusals are carried rather than thrown, like
/// <see cref="GitHubRepositoryCreationResult"/>, so the page can word them beside the field.
/// </summary>
public sealed record GitHubRepositoryRenameResult(
    GitHubRepositoryRenameOutcome Outcome,
    GitHubRepositorySummary? Repository,
    string? Message = null);

public sealed partial class GitHubAppClient
{
    /// <summary>
    /// The repository at <c>{owner}/{repo}</c>, following GitHub's 301 once when it
    /// has been renamed (or moved) since, or <see langword="null"/> when the
    /// credential cannot see it. This is how a rename made on GitHub is noticed: the
    /// old name still answers, pointing at the repository's id.
    ///
    /// <para>The hop is taken only to the API host, the same rule as
    /// <see cref="GetUserRepositoryAccessAsync"/>.</para>
    /// </summary>
    public async Task<GitHubRepositorySummary?> GetRepositoryFollowingMoveAsync(
        string credential, string owner, string repo, CancellationToken ct = default)
    {
        using var request = NewRequest(HttpMethod.Get, RepoPath(owner, repo), credential);
        using var response = await SendRawAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.MovedPermanently)
        {
            var location = response.Headers.Location;
            if (location is null
                || !location.IsAbsoluteUri
                || !string.Equals(location.Host, new Uri(ApiBaseUrl).Host, StringComparison.OrdinalIgnoreCase)
                || location.Scheme != Uri.UriSchemeHttps)
            {
                throw new GitHubApiException(HttpStatusCode.BadGateway,
                    "GitHub said the repository moved but not to where it could be read.");
            }
            using var moved = NewRequest(HttpMethod.Get, location.ToString(), credential);
            using var document = await SendOrNotFoundAsync(moved, ct);
            return document is null ? null : ReadRepository(document.RootElement);
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
        {
            var (message, documentationUrl) = ReadError(body);
            _logger.LogWarning(
                "GitHub refused {Method} {Path} with {Status}: {Message}",
                request.Method, request.RequestUri, (int)response.StatusCode, message);
            throw new GitHubApiException(response.StatusCode, message, documentationUrl);
        }
        using var found = ParseOrThrow(body, request.RequestUri?.ToString());
        return ReadRepository(found.RootElement);
    }

    /// <summary>
    /// Renames <c>{owner}/{repo}</c> to <paramref name="newName"/>, as the person whose
    /// token <paramref name="userToken"/> is. GitHub only lets someone with admin rights
    /// on the repository do this, and keeps the old name redirecting to the new one.
    /// A name already taken and a refusal of permission are answers the page words for
    /// the person; anything else throws.
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused for any other reason.</exception>
    public async Task<GitHubRepositoryRenameResult> RenameRepositoryAsync(
        string userToken, string owner, string repo, string newName, CancellationToken ct = default)
    {
        using var request = NewJsonRequest(HttpMethod.Patch, RepoPath(owner, repo), userToken, new { name = newName });
        using var response = await SendRawAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (response.IsSuccessStatusCode)
        {
            using var document = ParseOrThrow(body, request.RequestUri?.ToString());
            var repository = ReadRepository(document.RootElement)
                ?? throw new GitHubApiException(HttpStatusCode.BadGateway, "GitHub did not say what the repository is called now.");
            _logger.LogInformation("Renamed the repository {Owner}/{Repo} to {RepoFullName}.", owner, repo, repository.FullName);
            return new GitHubRepositoryRenameResult(GitHubRepositoryRenameOutcome.Renamed, repository);
        }

        var (message, url) = ReadError(body);
        _logger.LogWarning(
            "GitHub refused to rename {Owner}/{Repo} to {NewName} with {Status}: {Message}",
            owner, repo, newName, (int)response.StatusCode, message);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity
            && (message.Contains("already exists", StringComparison.OrdinalIgnoreCase)
                || ReadErrorDetails(body).Any(d => d.Contains("already exists", StringComparison.OrdinalIgnoreCase))))
        {
            return new GitHubRepositoryRenameResult(GitHubRepositoryRenameOutcome.NameTaken, null);
        }
        // GitHub answers 404 rather than 403 when the token's owner cannot see the
        // repository, or the app was never granted the permission: the same answer
        // to the person either way.
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return new GitHubRepositoryRenameResult(GitHubRepositoryRenameOutcome.NotPermitted, null);
        }
        // Any other 422 is about the name itself; GitHub's reason is worth showing beside the field.
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var detail = ReadErrorDetails(body).FirstOrDefault() ?? message;
            return new GitHubRepositoryRenameResult(GitHubRepositoryRenameOutcome.Invalid, null, detail);
        }

        throw new GitHubApiException(response.StatusCode, message, url);
    }
}
