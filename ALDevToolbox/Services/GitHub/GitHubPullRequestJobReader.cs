using System.Text.Json;
using System.Text.RegularExpressions;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// Turns a GitHub pull request object into a <see cref="GitHubPullRequestJob"/>, or
/// refuses it. The same object arrives in two places: as <c>pull_request</c> in a
/// webhook delivery, and as the answer to <c>GET /repos/{owner}/{repo}/pulls/{n}</c>,
/// which is what a build asked for again reads (a Re-run on GitHub, or "Build again"
/// in the workbench). Both go through here, so a build asked for again passes exactly
/// the fork and git-safety rules the delivery that opened it did.
/// See <c>.design/github-integration-phase2.md</c> (#627).
/// </summary>
internal static partial class GitHubPullRequestJobReader
{
    /// <summary>
    /// The two values of GitHub's <c>author_association</c> that mean the author
    /// is inside the organisation the repository belongs to. Everything else -
    /// <c>COLLABORATOR</c>, <c>CONTRIBUTOR</c>, <c>NONE</c>, or the field being
    /// absent - is somebody whose fork is not built.
    /// </summary>
    private static readonly HashSet<string> MemberAssociations =
        new(StringComparer.OrdinalIgnoreCase) { "MEMBER", "OWNER" };

    /// <summary>A git object name: hex, and between an abbreviated and a full SHA-1.</summary>
    [GeneratedRegex("^[0-9a-fA-F]{7,40}$")]
    private static partial Regex HeadShaRegex();

    /// <summary>
    /// Reads <paramref name="pullRequest"/> on <paramref name="repository"/> into a
    /// build job, or null when it is missing something the build needs, comes from a
    /// fork that is not built, or names a commit or branch git could not be asked for.
    /// Every refusal is logged here.
    /// </summary>
    /// <param name="repository">The repository the pull request is on: the delivery's <c>repository</c>, or the REST answer's <c>base.repo</c>.</param>
    /// <param name="isOpened">Whether the pull request was just opened or reopened, which changes the open count on the Repositories list (#1944).</param>
    /// <param name="isRetarget">Whether it was moved onto another base branch.</param>
    public static GitHubPullRequestJob? Read(
        long installationId, JsonElement repository, JsonElement pullRequest, string deliveryId, ILogger log,
        bool isOpened, bool isRetarget)
    {
        var fullName = Text(repository, "full_name");
        var cloneUrl = Text(repository, "clone_url");
        var number = pullRequest.TryGetProperty("number", out var n) && n.TryGetInt32(out var numberValue)
            ? numberValue : 0;
        var head = pullRequest.TryGetProperty("head", out var h) ? h : default;
        var baseRef = pullRequest.TryGetProperty("base", out var b) ? Text(b, "ref") : null;
        var headSha = head.ValueKind == JsonValueKind.Object ? Text(head, "sha") : null;
        var headRef = head.ValueKind == JsonValueKind.Object ? Text(head, "ref") : null;

        if (fullName is null || cloneUrl is null || headSha is null || headRef is null || number <= 0)
        {
            log.LogWarning("A pull_request delivery ({DeliveryId}) was missing fields the build needs.", deliveryId);
            return null;
        }

        // A pull request whose head lives in another repository is a fork
        // pull request. Building one blindly would clone and compile a
        // stranger's code on the customer's own installation token, on a
        // machine holding that organisation's symbols - anybody on GitHub can
        // open such a pull request. So a fork is built only when GitHub says
        // its author is a member or owner of the organisation *and* the fork
        // is that person's own; the worker then asks GitHub the membership
        // question again with the installation token before anything is
        // cloned. See .design/github-integration-phase2.md (#627).
        var headRepository = head.ValueKind == JsonValueKind.Object
            && head.TryGetProperty("repo", out var repoElement)
                ? repoElement : default;
        var headFullName = Text(headRepository, "full_name");
        var headOwner = headRepository.ValueKind == JsonValueKind.Object
            && headRepository.TryGetProperty("owner", out var ownerElement)
                ? Text(ownerElement, "login") : null;
        var authorLogin = pullRequest.TryGetProperty("user", out var userElement)
            ? Text(userElement, "login") : null;
        var association = Text(pullRequest, "author_association");

        var isMemberFork = false;
        if (headFullName is null)
        {
            log.LogWarning(
                "A pull_request delivery ({DeliveryId}) named no head repository; not built.", deliveryId);
            return null;
        }

        if (!string.Equals(headFullName, fullName, StringComparison.OrdinalIgnoreCase))
        {
            // GitHub's own verdict on who the author is to the repository.
            // MEMBER and OWNER are the two that mean "inside the
            // organisation"; CONTRIBUTOR, COLLABORATOR, FIRST_TIME_CONTRIBUTOR
            // and NONE are not, and a missing field is read as NONE.
            if (!MemberAssociations.Contains(association ?? string.Empty))
            {
                log.LogInformation(
                    "A pull request on {Repository} ({DeliveryId}) comes from a fork ({HeadRepository}) opened by somebody who is not a member of the organisation; not built.",
                    fullName, deliveryId, headFullName);
                return null;
            }

            // The fork has to be the author's own. A fork's owner can hand
            // push rights to anyone, so a member opening a pull request from
            // a third party's fork is still somebody else's code arriving
            // under a member's name.
            if (authorLogin is null
                || headOwner is null
                || !string.Equals(headOwner, authorLogin, StringComparison.OrdinalIgnoreCase))
            {
                log.LogInformation(
                    "A pull request on {Repository} ({DeliveryId}) comes from a fork owned by {ForkOwner}, not by its author {Author}; not built.",
                    fullName, deliveryId, headOwner ?? "unknown", authorLogin ?? "unknown");
                return null;
            }

            isMemberFork = true;
            log.LogInformation(
                "A pull request on {Repository} ({DeliveryId}) comes from the author's own fork and GitHub reports {Author} as a member of the organisation; the build worker confirms that with GitHub before cloning.",
                fullName, deliveryId, authorLogin);
        }

        // The SHA and the branch name go on a git command line, so they are
        // checked against what git can name before they get there rather than
        // trusted because GitHub sent them.
        if (!HeadShaRegex().IsMatch(headSha) || !IsSafeRef(headRef))
        {
            log.LogWarning(
                "A pull_request delivery ({DeliveryId}) named a commit or branch git could not be asked for.",
                deliveryId);
            return null;
        }

        return new GitHubPullRequestJob(
            InstallationId: installationId,
            RepositoryFullName: fullName,
            CloneUrl: cloneUrl,
            PullRequestNumber: number,
            HeadSha: headSha,
            HeadRef: headRef,
            BaseRef: baseRef ?? string.Empty,
            DeliveryId: deliveryId,
            DefaultBranch: Text(repository, "default_branch") ?? string.Empty,
            AuthorLogin: authorLogin ?? string.Empty,
            IsMemberFork: isMemberFork,
            // Moves forward with every push to the pull request, so the queue can
            // tell which of two deliveries is newer whichever arrived first (#1120).
            UpdatedAt: Text(pullRequest, "updated_at") is { } updated
                       && DateTimeOffset.TryParse(updated, System.Globalization.CultureInfo.InvariantCulture,
                           System.Globalization.DateTimeStyles.None, out var updatedAt)
                ? updatedAt
                : null,
            IsOpened: isOpened,
            IsRetarget: isRetarget);
    }

    /// <summary>
    /// Whether <paramref name="headRef"/> is a branch name safe to hand to git.
    /// Deliberately narrower than git's own rules: anything outside
    /// <c>A-Z a-z 0-9 . _ / -</c>, and any name starting with a dash (which git
    /// would read as an option), is refused rather than escaped.
    /// </summary>
    private static bool IsSafeRef(string headRef) =>
        headRef.Length > 0
        && headRef[0] != '-'
        && headRef.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '-');

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
