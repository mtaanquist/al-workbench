using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Account;
using ALDevToolbox.Services.GitHub;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// One credential a manual build or a discovery may clone with, and where it
/// came from - so a log line can say which one worked without saying what it was.
/// </summary>
/// <param name="Secret">The token, carried into git's <c>http.extraHeader</c> and nowhere else.</param>
/// <param name="Source">Words for the log: "the connected GitHub account" or "the stored build token".</param>
public sealed record CloneCredential(string Secret, string Source);

/// <summary>
/// What an automatic build clones one repository with.
/// </summary>
/// <param name="Credentials">The credentials to try, best first; empty when there is nothing to clone with.</param>
/// <param name="Checked">
/// What GitHub said about the person who turned the build on, when the repository is
/// one the GitHub App covers; null when the person's own credentials are used instead.
/// </param>
/// <param name="Refusal">Why the repository is left out, when GitHub said no or gave no answer.</param>
public sealed record AutomatedClone(
    IReadOnlyList<CloneCredential> Credentials, GitHubLinkedPermission? Checked, string? Refusal);

/// <summary>
/// The credentials the acting user can clone a solution repository with, in
/// the order they should be tried.
///
/// <para><strong>The connected GitHub account comes first.</strong> Connecting
/// it on the Account page leaves the workbench holding a user-to-server token
/// from the GitHub App, refreshed on its own, that acts as the person with the
/// person's own access - the same "clone what I can see" semantics a personal
/// access token has, with nothing to create or renew. So a GitHub clone tries
/// it first, and the stored build token is what remains for the repositories
/// that token cannot reach: the App is installed on the organisation the
/// workbench connected, and a customer's own organisation may not have it.
/// Which is why the caller tries each in turn rather than picking one here -
/// only the clone knows whether a token reaches the repository.</para>
///
/// <para>Azure DevOps has no App, so it is the stored token or nothing. A
/// pull-request build never comes here: it has no user, and clones as the
/// installation (see <see cref="ProjectBuildOptions.InstallationToken"/>). A
/// build a pipeline starts on its own asks <see cref="ResolveForAutomationAsync"/>,
/// which puts the installation first.</para>
///
/// <para>Lifted out of <see cref="ProjectBuildService"/> because both the build
/// clone and the discovery clone ask the same question, and because the answer
/// is worth a test on its own without standing up a compiler. See
/// <c>.design/github-integration.md</c>, "#624 Solution repositories".</para>
/// </summary>
public sealed class CloneCredentialResolver
{
    /// <summary>What the log calls the App token, and what a build log says was used.</summary>
    public const string ConnectedAccountSource = "the connected GitHub account";

    /// <summary>What a build log says an automatic build cloned with.</summary>
    public const string GitHubAppSource = "the AL Workbench GitHub App";

    /// <summary>Why an automatic build leaves a repository out when the person who turned it on can no longer open it.</summary>
    public const string NoAccessRefusal =
        "Left out of this build because the person who turned this automatic build on can no longer open this repository on GitHub.";

    /// <summary>Why an automatic build leaves a repository out when GitHub could not be asked about that person.</summary>
    public const string UnansweredRefusal =
        "Left out of this build because GitHub did not say whether the person who turned this automatic build on can still open this repository. The next build asks again.";

    /// <summary>Why an automatic build clones nothing when the GitHub App was uninstalled or suspended.</summary>
    public const string AppNotInstalledRefusal =
        "Left out of this build because the AL Workbench GitHub App is no longer installed for this organisation, or is suspended there.";

    /// <summary>What the log calls the personal access token.</summary>
    public const string BuildTokenSource = "the stored build token";

    private readonly UserRepositoryTokenService _repoTokens;
    private readonly GitHubAccessService _gitHubAccess;
    private readonly IOrganizationContext _orgContext;
    private readonly ILogger<CloneCredentialResolver> _logger;

    public CloneCredentialResolver(
        UserRepositoryTokenService repoTokens,
        GitHubAccessService gitHubAccess,
        IOrganizationContext orgContext,
        ILogger<CloneCredentialResolver> logger)
    {
        _repoTokens = repoTokens;
        _gitHubAccess = gitHubAccess;
        _orgContext = orgContext;
        _logger = logger;
    }

    /// <summary>
    /// The credentials to try for <paramref name="provider"/>, best first, and
    /// empty when the acting user has nothing that could reach it. Never
    /// throws: a connected account that cannot be read right now (GitHub down
    /// during a refresh, a key ring that no longer decrypts it) is a warning
    /// and a fall-through to the build token, because the token that used to
    /// be the only route must keep working when the newer one is unwell.
    /// </summary>
    public async Task<IReadOnlyList<CloneCredential>> ResolveAsync(
        RepositoryProvider provider, CancellationToken ct = default)
    {
        var credentials = new List<CloneCredential>(2);

        if (provider == RepositoryProvider.GitHub && _orgContext.CurrentUserId is { } userId)
        {
            try
            {
                var linked = await _gitHubAccess.ResolveUserTokenAsync(userId, ct);
                if (!string.IsNullOrEmpty(linked))
                {
                    credentials.Add(new CloneCredential(linked, ConnectedAccountSource));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Could not use the connected GitHub account of user {UserId} for a clone; falling back to the build token.",
                    userId);
            }
        }

        var pat = await _repoTokens.ResolveTokenAsync(provider, ct);
        if (!string.IsNullOrEmpty(pat))
        {
            credentials.Add(new CloneCredential(pat, BuildTokenSource));
        }

        return credentials;
    }

    /// <summary>
    /// The credentials for a build the pipeline starts on its own (on push, or the
    /// nightly preview check), for one repository, on the standing of the person in
    /// scope: the one who turned that on (#1990).
    ///
    /// <para>A repository of the connected GitHub organisation is cloned with the
    /// GitHub App's installation token, after GitHub has said that person's linked
    /// account can still read it - asked with the installation token, so their own
    /// token expiring changes nothing. When GitHub says they cannot, or could not be
    /// asked, nothing is cloned and <see cref="AutomatedClone.Refusal"/> says why;
    /// the answer is never replaced by trying their other credentials.</para>
    ///
    /// <para>Everything else - a repository outside the installation, Azure DevOps, a
    /// person who never connected a GitHub account and builds with a token - is
    /// <see cref="ResolveAsync"/>, as for a build by hand.</para>
    /// </summary>
    public async Task<AutomatedClone> ResolveForAutomationAsync(
        RepositoryProvider provider, string url, CancellationToken ct = default)
    {
        if (provider == RepositoryProvider.GitHub
            && _orgContext.CurrentUserId is { } userId
            && DependencyDriftService.ToFullName(url) is { } fullName)
        {
            var access = await _gitHubAccess.TryGetLinkedPermissionAsync(userId, fullName, ct);
            switch (access.Permission)
            {
                case GitHubLinkedPermission.Read or GitHubLinkedPermission.Write:
                    return new AutomatedClone([new CloneCredential(access.InstallationToken!, GitHubAppSource)], access.Permission, null);
                case GitHubLinkedPermission.None:
                    return new AutomatedClone([], access.Permission, NoAccessRefusal);
                case GitHubLinkedPermission.Unknown:
                    return new AutomatedClone([], access.Permission, UnansweredRefusal);
                case GitHubLinkedPermission.AppNotInstalled:
                    return new AutomatedClone([], access.Permission, AppNotInstalledRefusal);
            }
        }
        return new AutomatedClone(await ResolveAsync(provider, ct), null, null);
    }

    /// <summary>
    /// What to tell the person when <see cref="ResolveAsync"/> came back empty:
    /// what they can set up, and where. GitHub has two answers because it has
    /// two routes; Azure DevOps has one.
    /// </summary>
    public static string NothingToCloneWith(RepositoryProvider provider) => provider == RepositoryProvider.GitHub
        ? "Your GitHub account is not connected and you have no GitHub build token. Connect your GitHub account, or add a token, under Account → Repository access."
        : $"You don't have a build token for {provider.DisplayName()}. Add one under Account → Repository access.";
}
