using System.Net;
using System.Text.Json;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// What GitHub says about a pull request when deciding whether to merge it (#1938).
/// </summary>
/// <param name="IsOpen">Still open: not merged, not closed.</param>
/// <param name="HeadSha">The commit the pull request points at now.</param>
/// <param name="HeadRef">The branch it comes from.</param>
/// <param name="HeadRepositoryFullName">The repository that branch lives in; another one for a fork.</param>
/// <param name="Mergeable">
/// Whether it merges without conflicts. Null while GitHub is still working it out,
/// which it does in the background after every push to either branch.
/// </param>
/// <param name="MergeableState">GitHub's <c>mergeable_state</c>: <c>clean</c>, <c>dirty</c> (conflicts), <c>blocked</c>, <c>behind</c>, <c>unstable</c>, <c>unknown</c>.</param>
/// <param name="BaseRef">The branch it merges into.</param>
public sealed record GitHubPullRequestMergeState(
    bool IsOpen,
    string HeadSha,
    string HeadRef,
    string HeadRepositoryFullName,
    bool? Mergeable,
    string MergeableState,
    string BaseRef);

/// <summary>One check run on a commit, as far as deciding a merge needs it.</summary>
public sealed record GitHubCheckRunSummary(long Id, string Name, string Status, string? Conclusion);

/// <summary>The check runs on a commit as far as they were read, and how many GitHub says there are.</summary>
public sealed record GitHubCheckRuns(IReadOnlyList<GitHubCheckRunSummary> Runs, int TotalCount);

/// <summary>
/// The rules GitHub's rulesets apply to one branch, as far as a merge cares: every rule
/// type, and the status checks a required-checks rule names.
/// </summary>
public sealed record GitHubBranchRules(IReadOnlyList<string> RuleTypes, IReadOnlyList<string> RequiredCheckContexts);

/// <summary>Which merge buttons a repository allows, and its default branch.</summary>
public sealed record GitHubMergeMethods(bool Squash, bool MergeCommit, bool Rebase, string DefaultBranch);

/// <summary>
/// The merge half of <see cref="GitHubAppClient"/>: what the workbench reads and
/// writes to merge a pull request it opened itself once its build is green (#1938).
/// Every call carries the installation token, since the merge is the app's act and
/// not any one person's.
/// </summary>
public sealed partial class GitHubAppClient
{
    /// <summary>
    /// Pull request <paramref name="number"/> as the merge decision needs it, or null
    /// when GitHub does not show it.
    /// </summary>
    public async Task<GitHubPullRequestMergeState?> GetPullRequestMergeStateAsync(
        string credential, string owner, string repo, int number, CancellationToken ct = default)
    {
        using var request = NewRequest(HttpMethod.Get, $"{RepoPath(owner, repo)}/pulls/{number}", credential);
        using var document = await SendOrNotFoundAsync(request, ct);
        if (document is null) return null;

        var root = document.RootElement;
        var head = root.TryGetProperty("head", out var h) && h.ValueKind == JsonValueKind.Object ? h : default;
        bool? mergeable = root.TryGetProperty("mergeable", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? m.GetBoolean()
            : null;
        return new GitHubPullRequestMergeState(
            IsOpen: StringOf(root, "state") == "open"
                && !(root.TryGetProperty("merged", out var merged) && merged.ValueKind == JsonValueKind.True),
            HeadSha: head.ValueKind == JsonValueKind.Object ? StringOf(head, "sha") : string.Empty,
            HeadRef: head.ValueKind == JsonValueKind.Object ? StringOf(head, "ref") : string.Empty,
            HeadRepositoryFullName: head.ValueKind == JsonValueKind.Object
                && head.TryGetProperty("repo", out var headRepo) && headRepo.ValueKind == JsonValueKind.Object
                    ? StringOf(headRepo, "full_name")
                    : string.Empty,
            Mergeable: mergeable,
            MergeableState: StringOf(root, "mergeable_state"),
            BaseRef: root.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.Object ? StringOf(b, "ref") : string.Empty);
    }

    /// <summary>
    /// The check runs on <paramref name="sha"/>, the first hundred, with GitHub's count of
    /// them all so a caller can tell when it did not see every one.
    /// </summary>
    public async Task<GitHubCheckRuns> ListCheckRunsAsync(
        string credential, string owner, string repo, string sha, CancellationToken ct = default)
    {
        using var request = NewRequest(
            HttpMethod.Get, $"{RepoPath(owner, repo)}/commits/{Uri.EscapeDataString(sha)}/check-runs?per_page=100", credential);
        using var document = await SendAsync(request, ct);
        var runs = new List<GitHubCheckRunSummary>();
        if (document.RootElement.TryGetProperty("check_runs", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var i) && i.TryGetInt64(out var value) ? value : 0;
                var conclusion = item.TryGetProperty("conclusion", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString()
                    : null;
                runs.Add(new GitHubCheckRunSummary(id, StringOf(item, "name"), StringOf(item, "status"), conclusion));
            }
        }
        var total = document.RootElement.TryGetProperty("total_count", out var t) && t.TryGetInt32(out var count)
            ? count
            : runs.Count;
        return new GitHubCheckRuns(runs, total);
    }

    /// <summary>
    /// The combined commit status of <paramref name="sha"/> (the older status API some
    /// CI services still write), or null when nothing has reported one.
    /// </summary>
    public async Task<string?> GetCombinedStatusAsync(
        string credential, string owner, string repo, string sha, CancellationToken ct = default)
    {
        using var request = NewRequest(
            HttpMethod.Get, $"{RepoPath(owner, repo)}/commits/{Uri.EscapeDataString(sha)}/status", credential);
        using var document = await SendAsync(request, ct);
        var root = document.RootElement;
        // GitHub answers "pending" for a commit nobody reported on at all, which
        // would read as a check still running.
        var total = root.TryGetProperty("total_count", out var t) && t.TryGetInt32(out var count) ? count : 0;
        return total == 0 ? null : StringOf(root, "state");
    }

    /// <summary>
    /// The commit status contexts on <paramref name="sha"/> that reported success (the older
    /// status API), for matching a ruleset's required checks by name.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListPassedStatusContextsAsync(
        string credential, string owner, string repo, string sha, CancellationToken ct = default)
    {
        using var request = NewRequest(
            HttpMethod.Get, $"{RepoPath(owner, repo)}/commits/{Uri.EscapeDataString(sha)}/status?per_page=100", credential);
        using var document = await SendAsync(request, ct);
        var passed = new List<string>();
        if (document.RootElement.TryGetProperty("statuses", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (StringOf(item, "state") == "success") passed.Add(StringOf(item, "context"));
            }
        }
        return passed;
    }

    /// <summary>
    /// The ruleset rules that apply to <paramref name="branch"/>, from every active ruleset
    /// on the repository and its organisation. Classic branch protection is not included:
    /// GitHub only shows that to a token that may administer the repository.
    /// </summary>
    public async Task<GitHubBranchRules> GetBranchRulesAsync(
        string credential, string owner, string repo, string branch, CancellationToken ct = default)
    {
        using var request = NewRequest(
            HttpMethod.Get, $"{RepoPath(owner, repo)}/rules/branches/{EscapePath(branch)}?per_page=100", credential);
        using var document = await SendAsync(request, ct);
        var types = new List<string>();
        var contexts = new List<string>();
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var rule in document.RootElement.EnumerateArray())
            {
                var type = StringOf(rule, "type");
                types.Add(type);
                if (type == "required_status_checks"
                    && rule.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                    && parameters.TryGetProperty("required_status_checks", out var checks) && checks.ValueKind == JsonValueKind.Array)
                {
                    contexts.AddRange(checks.EnumerateArray().Select(c => StringOf(c, "context")).Where(c => c.Length > 0));
                }
            }
        }
        return new GitHubBranchRules(types, contexts);
    }

    /// <summary>Which merge methods the repository allows, and its default branch.</summary>
    public async Task<GitHubMergeMethods> GetMergeMethodsAsync(
        string credential, string owner, string repo, CancellationToken ct = default)
    {
        using var request = NewRequest(HttpMethod.Get, RepoPath(owner, repo), credential);
        using var document = await SendAsync(request, ct);
        var root = document.RootElement;
        // Absent means allowed: GitHub only omits these for a token that cannot see
        // the repository's settings, and every repository allows at least one.
        static bool Allowed(JsonElement root, string name) =>
            !root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.False;
        return new GitHubMergeMethods(
            Allowed(root, "allow_squash_merge"), Allowed(root, "allow_merge_commit"), Allowed(root, "allow_rebase_merge"),
            StringOf(root, "default_branch"));
    }

    /// <summary>
    /// Merges pull request <paramref name="number"/>, but only while its head is still
    /// <paramref name="sha"/>: a commit pushed after the build is never merged unbuilt.
    /// Returns null when it merged, or GitHub's reason when it refused for one of the
    /// ordinary reasons (405: it cannot be merged; 409: the head moved; 422: the method is
    /// not allowed). Anything else throws.
    /// </summary>
    public async Task<string?> MergePullRequestAsync(
        string credential, string owner, string repo, int number, string sha, string mergeMethod, CancellationToken ct = default)
    {
        using var request = NewJsonRequest(
            HttpMethod.Put, $"{RepoPath(owner, repo)}/pulls/{number}/merge", credential,
            new { sha, merge_method = mergeMethod });
        try
        {
            using var _ = await SendAsync(request, ct);
        }
        catch (GitHubApiException ex) when (ex.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            return ex.Message;
        }
        _logger.LogInformation(
            "Merged pull request #{PullRequestNumber} on {Owner}/{Repo} at {HeadSha} ({MergeMethod}).",
            number, owner, repo, sha, mergeMethod);
        return null;
    }

    /// <summary>
    /// Deletes branch <paramref name="branch"/>. Used to tidy away the workbench's own
    /// branch once its pull request is merged, so the next update starts on the plain name
    /// again rather than stepping to <c>-2</c>, <c>-3</c>... (#1938). A branch that is
    /// already gone (the repository deletes merged branches itself) is not an error: GitHub
    /// answers 422 "Reference does not exist" for that, or 404.
    /// </summary>
    public async Task DeleteBranchAsync(
        string credential, string owner, string repo, string branch, CancellationToken ct = default)
    {
        using var request = NewRequest(
            HttpMethod.Delete, $"{RepoPath(owner, repo)}/git/refs/heads/{EscapePath(branch)}", credential);
        using var response = await SendRawAsync(request, ct);
        if (response.IsSuccessStatusCode
            || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            _logger.LogInformation("Deleted branch {Branch} on {Owner}/{Repo}.", branch, owner, repo);
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        var (message, url) = ReadError(body);
        throw new GitHubApiException(response.StatusCode, message, url);
    }

    private static string StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
