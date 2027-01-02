using System.Net;
using System.Security.Cryptography;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Account;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Tests.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// Which credentials a manual build clones with, and in what order: the
/// connected GitHub account before the stored build token, the token alone
/// when the account is not connected, Azure DevOps on its token only, and a
/// plain "nothing" when the person has neither. See
/// <c>.design/github-integration.md</c>, "#624 Solution repositories".
/// </summary>
public sealed class CloneCredentialResolverTests : IDisposable
{
    private const int UserId = 624;
    private const string LinkedToken = "ghu_linked";
    private const string GitHubPat = "ghp_pasted";
    private const string AzurePat = "azdo_pasted";

    private readonly TestDb _db = new();

    public CloneCredentialResolverTests()
    {
        using var ctx = _db.NewContext();
        ctx.Users.Add(new User
        {
            Id = UserId,
            OrganizationId = TestDb.DefaultOrgId,
            Email = "dev@cronus.example",
            DisplayName = "Dev Eloper",
            PasswordHash = "x",
            Role = UserRole.User,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        });
        ctx.SaveChanges();
        _db.OrgContext.CurrentUserId = UserId;
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task The_connected_github_account_comes_first_and_the_build_token_second()
    {
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        await using var ctx = _db.NewContext();

        var credentials = await NewResolver(ctx).ResolveAsync(RepositoryProvider.GitHub);

        credentials.Select(c => c.Secret).Should().Equal(LinkedToken, GitHubPat);
        credentials[0].Source.Should().Be(CloneCredentialResolver.ConnectedAccountSource);
        credentials[1].Source.Should().Be(CloneCredentialResolver.BuildTokenSource);
    }

    [Fact]
    public async Task With_no_connected_account_the_build_token_is_the_only_credential()
    {
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        await using var ctx = _db.NewContext();

        var credentials = await NewResolver(ctx).ResolveAsync(RepositoryProvider.GitHub);

        credentials.Should().ContainSingle().Which.Secret.Should().Be(GitHubPat);
    }

    [Fact]
    public async Task With_no_build_token_the_connected_account_is_enough()
    {
        // The point of the change: a person who connected their GitHub account
        // has nothing to paste.
        await LinkGitHubAsync();
        await using var ctx = _db.NewContext();

        var credentials = await NewResolver(ctx).ResolveAsync(RepositoryProvider.GitHub);

        credentials.Should().ContainSingle().Which.Secret.Should().Be(LinkedToken);
    }

    [Fact]
    public async Task Azure_devops_never_uses_the_github_account()
    {
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.AzureDevOps, AzurePat);
        await using var ctx = _db.NewContext();

        var credentials = await NewResolver(ctx).ResolveAsync(RepositoryProvider.AzureDevOps);

        credentials.Should().ContainSingle().Which.Secret.Should().Be(AzurePat);
    }

    [Fact]
    public async Task With_neither_the_answer_is_empty_and_the_message_names_both_routes()
    {
        await using var ctx = _db.NewContext();

        var credentials = await NewResolver(ctx).ResolveAsync(RepositoryProvider.GitHub);

        credentials.Should().BeEmpty();
        // Two ways out for GitHub, one for Azure DevOps, and where both are.
        CloneCredentialResolver.NothingToCloneWith(RepositoryProvider.GitHub)
            .Should().Contain("Connect").And.Contain("token").And.Contain("Repository access");
        CloneCredentialResolver.NothingToCloneWith(RepositoryProvider.AzureDevOps)
            .Should().Contain("Azure DevOps").And.Contain("Repository access").And.NotContain("Connect");
    }

    [Fact]
    public async Task A_connected_account_that_cannot_be_renewed_falls_through_to_the_build_token()
    {
        // The access token has expired and GitHub is not answering the refresh:
        // the account is unwell, the build token is not, and the clone must not
        // lose the credential that used to be its only one.
        await LinkGitHubAsync(expiresInSeconds: 1);
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        var later = new ALDevToolbox.Tests.Auth.FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(1));
        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, "login/oauth/access_token", HttpStatusCode.ServiceUnavailable);
        await using var ctx = _db.NewContext();

        var credentials = await NewResolver(ctx, api, later).ResolveAsync(RepositoryProvider.GitHub);

        credentials.Should().ContainSingle().Which.Secret.Should().Be(GitHubPat);
    }

    [Fact]
    public async Task Outside_a_user_scope_there_is_nothing_to_clone_with()
    {
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        _db.OrgContext.CurrentUserId = null;
        await using var ctx = _db.NewContext();

        var credentials = await NewResolver(ctx).ResolveAsync(RepositoryProvider.GitHub);

        credentials.Should().BeEmpty("a clone with no user has no personal credential, whatever is stored");
    }

    // --- A build the pipeline starts on its own (#1990) -----------------------

    private const string TrackedUrl = "https://github.com/cronus-dk/customer-app.git";

    private async Task ConnectOrganisationAsync()
    {
        await using var ctx = _db.NewContext();
        ctx.OrganizationSettings.Add(new OrganizationSettings
        {
            OrganizationId = TestDb.DefaultOrgId,
            GitHubInstallationId = 42,
            GitHubOrgLogin = "cronus-dk",
            GitHubConnectedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private static FakeGitHubApi InstallationApi() =>
        new FakeGitHubApi().On(HttpMethod.Post, "/app/installations/42/access_tokens",
            HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson());

    [Theory]
    [InlineData("read")]
    [InlineData("write")]
    [InlineData("admin")]
    public async Task An_automatic_build_clones_with_the_GitHub_App_when_the_person_can_read_the_repository(string permission)
    {
        await ConnectOrganisationAsync();
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        var api = InstallationApi().LinkedAccountCan(permission, "cronus-dk/customer-app");
        await using var ctx = _db.NewContext();

        var clone = await NewResolver(ctx, api).ResolveForAutomationAsync(RepositoryProvider.GitHub, TrackedUrl);

        clone.Refusal.Should().BeNull();
        var credential = clone.Credentials.Should().ContainSingle("the person's own credentials are not tried as well").Subject;
        credential.Secret.Should().Be("ghs_installation");
        credential.Source.Should().Be("the AL Workbench GitHub App", "that is what the build log says it cloned with");
    }

    [Fact]
    public async Task An_automatic_build_leaves_out_a_repository_the_person_can_no_longer_open()
    {
        await ConnectOrganisationAsync();
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        var api = InstallationApi().LinkedAccountCan("none", "cronus-dk/customer-app");
        await using var ctx = _db.NewContext();

        var clone = await NewResolver(ctx, api).ResolveForAutomationAsync(RepositoryProvider.GitHub, TrackedUrl);

        clone.Credentials.Should().BeEmpty("GitHub's no about the person is not worked round with their other credentials");
        clone.Checked.Should().Be(GitHubLinkedPermission.None);
        clone.Refusal.Should().Be(CloneCredentialResolver.NoAccessRefusal);
    }

    [Fact]
    public async Task An_automatic_build_leaves_out_a_repository_when_GitHub_cannot_be_asked_about_the_person()
    {
        await ConnectOrganisationAsync();
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        var api = InstallationApi().On(HttpMethod.Get, "/user/4711", FakeGitHubApi.Unreachable);
        await using var ctx = _db.NewContext();

        var clone = await NewResolver(ctx, api).ResolveForAutomationAsync(RepositoryProvider.GitHub, TrackedUrl);

        clone.Credentials.Should().BeEmpty();
        clone.Checked.Should().Be(GitHubLinkedPermission.Unknown);
        clone.Refusal.Should().Be(CloneCredentialResolver.UnansweredRefusal);
    }

    [Fact]
    public async Task An_automatic_build_clones_nothing_when_the_GitHub_App_is_no_longer_installed()
    {
        await ConnectOrganisationAsync();
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        var api = new FakeGitHubApi().On(HttpMethod.Post, "/app/installations/42/access_tokens",
            HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
        await using var ctx = _db.NewContext();

        var clone = await NewResolver(ctx, api).ResolveForAutomationAsync(RepositoryProvider.GitHub, TrackedUrl);

        clone.Credentials.Should().BeEmpty("the person's other credentials do not stand in for the App");
        clone.Checked.Should().Be(GitHubLinkedPermission.AppNotInstalled);
        clone.Refusal.Should().Be(CloneCredentialResolver.AppNotInstalledRefusal);
    }

    [Fact]
    public async Task An_automatic_build_of_a_repository_outside_the_installation_clones_as_the_person()
    {
        await ConnectOrganisationAsync();
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        var api = InstallationApi();
        await using var ctx = _db.NewContext();

        var clone = await NewResolver(ctx, api)
            .ResolveForAutomationAsync(RepositoryProvider.GitHub, "https://github.com/customer-org/their-app");

        clone.Checked.Should().BeNull();
        clone.Credentials.Select(c => c.Secret).Should().Equal(LinkedToken, GitHubPat);
        api.Calls.Should().BeEmpty("the installation is not asked about a repository it does not cover");
    }

    [Fact]
    public async Task An_automatic_build_for_someone_who_never_connected_GitHub_keeps_using_their_build_token()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
        await ConnectOrganisationAsync();
        await StoreTokenAsync(RepositoryProvider.GitHub, GitHubPat);
        await using var ctx = _db.NewContext();

        var clone = await NewResolver(ctx, InstallationApi()).ResolveForAutomationAsync(RepositoryProvider.GitHub, TrackedUrl);

        clone.Checked.Should().BeNull();
        clone.Credentials.Should().ContainSingle().Which.Secret.Should().Be(GitHubPat);
    }

    [Fact]
    public async Task An_automatic_build_of_an_azure_devops_repository_uses_the_stored_token()
    {
        await ConnectOrganisationAsync();
        await LinkGitHubAsync();
        await StoreTokenAsync(RepositoryProvider.AzureDevOps, AzurePat);
        await using var ctx = _db.NewContext();

        var clone = await NewResolver(ctx, InstallationApi())
            .ResolveForAutomationAsync(RepositoryProvider.AzureDevOps, "https://dev.azure.com/cronus/_git/customer-app");

        clone.Checked.Should().BeNull();
        clone.Credentials.Should().ContainSingle().Which.Secret.Should().Be(AzurePat);
    }

    // --- helpers ------------------------------------------------------------

    private CloneCredentialResolver NewResolver(AppDbContext ctx, FakeGitHubApi? api = null, TimeProvider? clock = null)
    {
        var client = _db.NewGitHubAppClient(ctx, api ?? new FakeGitHubApi(), clock);
        var access = _db.NewGitHubAccessService(ctx, client, clock);
        var tokens = new UserRepositoryTokenService(
            ctx, _db.OrgContext, NullLogger<UserRepositoryTokenService>.Instance, _db.DataProtectionProvider);
        return new CloneCredentialResolver(tokens, access, _db.OrgContext, NullLogger<CloneCredentialResolver>.Instance);
    }

    private async Task StoreTokenAsync(RepositoryProvider provider, string token)
    {
        await using var ctx = _db.NewContext();
        var tokens = new UserRepositoryTokenService(
            ctx, _db.OrgContext, NullLogger<UserRepositoryTokenService>.Instance, _db.DataProtectionProvider);
        await tokens.SaveTokenAsync(provider, token, clear: false);
    }

    /// <summary>Connects the acting user's GitHub account the way the Account page does.</summary>
    private async Task LinkGitHubAsync(int expiresInSeconds = 28800)
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));

        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, "login/oauth/access_token", HttpStatusCode.OK,
                FakeGitHubApi.TokenJson(LinkedToken, expiresIn: expiresInSeconds))
            .On(HttpMethod.Get, "/user", HttpStatusCode.OK, FakeGitHubApi.UserJson(4711, "cronus-dev"));
        await using var ctx = _db.NewContext();
        await _db.NewGitHubAccessService(ctx, _db.NewGitHubAppClient(ctx, api)).LinkAsync("the-code");
    }
}
