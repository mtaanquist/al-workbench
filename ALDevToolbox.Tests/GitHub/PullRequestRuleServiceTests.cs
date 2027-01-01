using System.Net;
using System.Text.Json;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// The checks an organisation runs on pull requests before they are built: saving
/// them, and telling a branch cut from <c>test</c> from one cut from <c>main</c>.
/// </summary>
public sealed class PullRequestRuleServiceTests : IDisposable
{
    private const long Installation = 4242;
    private const string Repo = "/repos/cronus-dk/customer-app";

    private static readonly PullRequestRuleInput MainNotFromTest =
        new(PullRequestRuleKind.NoCommitsFromBranch, "main", "test");

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    // --- Saving ----------------------------------------------------------------

    [Fact]
    public async Task Saved_rules_read_back_in_order_and_unchanged_ones_are_kept()
    {
        var release = new PullRequestRuleInput(PullRequestRuleKind.NoCommitsFromBranch, "release", "test");
        await SaveAsync([MainNotFromTest, release]);
        int keptId;
        await using (var ctx = _db.NewContext())
        {
            keptId = await ctx.PullRequestRules.Where(r => r.BaseBranch == "main").Select(r => r.Id).SingleAsync();
        }

        await SaveAsync([MainNotFromTest with { BaseBranch = " main " }]);

        (await ListAsync()).Should().Equal(MainNotFromTest);
        await using var check = _db.NewContext();
        (await check.PullRequestRules.Select(r => r.Id).SingleAsync()).Should().Be(keptId, "an unchanged rule is not rewritten");
    }

    [Fact]
    public async Task Saving_an_empty_list_removes_every_rule()
    {
        await SaveAsync([MainNotFromTest]);

        await SaveAsync([]);

        (await ListAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("main", "main", "two different branches")]
    [InlineData("main", "", "both branches")]
    [InlineData("main", "my test", "not a branch name")]
    [InlineData("main..x", "test", "not a branch name")]
    public async Task A_rule_that_is_not_two_real_branches_is_refused(string into, string from, string message)
    {
        var act = () => SaveAsync([new PullRequestRuleInput(PullRequestRuleKind.NoCommitsFromBranch, into, from)]);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey(PullRequestRuleService.RulesField)
            .WhoseValue.Should().Contain(message);
        (await ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task More_rules_than_the_limit_are_refused()
    {
        var rules = Enumerable.Range(0, PullRequestRuleService.MaxRules + 1)
            .Select(i => new PullRequestRuleInput(PullRequestRuleKind.NoCommitsFromBranch, $"release-{i}", "test"))
            .ToList();

        var act = () => SaveAsync(rules);

        await act.Should().ThrowAsync<PlanValidationException>();
    }

    [Fact]
    public async Task Another_organisations_rules_are_not_read()
    {
        await SaveAsync([MainNotFromTest]);
        int otherOrg;
        await using (var seed = _db.NewContext())
        {
            var org = new Organization { Name = "Other " + Guid.NewGuid().ToString("N")[..8], CreatedAt = DateTime.UtcNow };
            seed.Organizations.Add(org);
            await seed.SaveChangesAsync();
            otherOrg = org.Id;
        }

        await using var ctx = _db.NewContext(new TestOrganizationContext { CurrentOrganizationId = otherOrg });
        var service = new PullRequestRuleService(
            ctx, new TestOrganizationContext { CurrentOrganizationId = otherOrg },
            _db.NewGitHubAppClient(ctx, new FakeGitHubApi()), NullLogger<PullRequestRuleService>.Instance);

        (await service.ListAsync()).Should().BeEmpty();
    }

    // --- Commits from another branch -------------------------------------------
    //
    // main: M1. A feature branch F (F1, F2) was cut from main and merged into test with
    // a merge commit T2, after a commit T1 made straight on test. test's own line is
    // T2, T1; F1 and F2 sit off it, behind the merge.

    [Fact]
    public async Task A_branch_cut_from_test_fails_and_names_the_commits_it_carries()
    {
        await ArrangeAsync();
        var api = Graph(head: "B1", Commit("T1", "Fix posting on test", "M1"), Commit("F1", "Start VAT", "M1"),
            Commit("F2", "Finish VAT", "F1"), Commit("T2", "Merge feature/vat into test", "T1", "F2"), Commit("B1", "My feature", "T2"));

        var violation = await FindAsync(api, "B1");

        violation.Should().NotBeNull();
        violation!.Title.Should().Be("Contains commits from test");
        violation.Summary.Should().Contain("2 commits from `test`")
            .And.Contain("`T2` Merge feature/vat into test").And.Contain("`T1` Fix posting on test")
            .And.NotContain("My feature")
            .And.Contain("git push --force-with-lease origin fixed:feature/new");
    }

    [Fact]
    public async Task A_feature_branch_already_merged_into_test_passes()
    {
        await ArrangeAsync();
        var api = Graph(head: "F2", Commit("F1", "Start VAT", "M1"), Commit("F2", "Finish VAT", "F1"));

        (await FindAsync(api, "F2")).Should().BeNull("its commits reached test through a merge, not on test itself");
    }

    [Fact]
    public async Task A_branch_cut_from_main_passes()
    {
        await ArrangeAsync();
        var api = Graph(head: "X1", Commit("X1", "Unrelated fix", "M1"));

        (await FindAsync(api, "X1")).Should().BeNull();
    }

    [Fact]
    public async Task A_branch_with_test_merged_into_it_fails()
    {
        await ArrangeAsync();
        var api = Graph(head: "X2", Commit("X1", "My work", "M1"), Commit("T1", "Fix posting on test", "M1"),
            Commit("F1", "Start VAT", "M1"), Commit("F2", "Finish VAT", "F1"), Commit("T2", "Merge feature/vat into test", "T1", "F2"),
            Commit("X2", "Merge test into my branch", "X1", "T2"));

        (await FindAsync(api, "X2")).Should().NotBeNull();
    }

    [Fact]
    public async Task A_repository_without_the_branch_passes()
    {
        await ArrangeAsync();
        var api = TokenApi().On(HttpMethod.Get, $"{Repo}/compare/main...test", HttpStatusCode.NotFound, "{}");

        (await FindAsync(api, "B1")).Should().BeNull();
    }

    [Fact]
    public async Task A_check_GitHub_cannot_answer_passes()
    {
        await ArrangeAsync();
        var api = TokenApi().On(HttpMethod.Get, $"{Repo}/compare/main...test", HttpStatusCode.InternalServerError, "{}");

        (await FindAsync(api, "B1")).Should().BeNull("a GitHub outage must not stop every build");
    }

    [Fact]
    public async Task A_pull_request_into_another_branch_asks_GitHub_nothing()
    {
        await ArrangeAsync();
        var api = new FakeGitHubApi();

        (await FindAsync(api, "B1", baseRef: "test")).Should().BeNull();
        api.Calls.Should().BeEmpty();
    }

    // --- Helpers ---------------------------------------------------------------

    private async Task ArrangeAsync()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));
        await SaveAsync([MainNotFromTest]);
    }

    private static object Commit(string sha, string message, params string[] parents) => new
    {
        sha,
        commit = new { message = message + "\n\nBody text." },
        parents = parents.Select(p => new { sha = p }),
    };

    private static string Comparison(IReadOnlyCollection<object> commits) =>
        JsonSerializer.Serialize(new { status = "ahead", ahead_by = commits.Count, behind_by = 0, commits });

    private static FakeGitHubApi TokenApi() => new FakeGitHubApi()
        .On(HttpMethod.Post, $"/app/installations/{Installation}/access_tokens",
            HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson());

    /// <summary>GitHub answering for the graph above, with <paramref name="headCommits"/> on the pull request's side.</summary>
    private static FakeGitHubApi Graph(string head, params object[] headCommits) => TokenApi()
        .On(HttpMethod.Get, $"{Repo}/compare/main...test", HttpStatusCode.OK, Comparison(
        [
            Commit("T1", "Fix posting on test", "M1"), Commit("F1", "Start VAT", "M1"),
            Commit("F2", "Finish VAT", "F1"), Commit("T2", "Merge feature/vat into test", "T1", "F2"),
        ]))
        .On(HttpMethod.Get, $"{Repo}/git/ref/heads/test", HttpStatusCode.OK, """{"object":{"sha":"T2"}}""")
        .On(HttpMethod.Get, $"{Repo}/compare/main...{head}", HttpStatusCode.OK, Comparison(headCommits));

    private async Task<PullRequestRuleViolation?> FindAsync(FakeGitHubApi api, string headSha, string baseRef = "main")
    {
        await using var ctx = _db.NewContext();
        var service = new PullRequestRuleService(ctx, _db.OrgContext, _db.NewGitHubAppClient(ctx, api), NullLogger<PullRequestRuleService>.Instance);
        return await service.FindViolationAsync(Installation, "cronus-dk/customer-app", baseRef, headSha, "feature/new");
    }

    private async Task SaveAsync(IReadOnlyList<PullRequestRuleInput> rules)
    {
        await using var ctx = _db.NewContext();
        await NewService(ctx).SaveAsync(rules);
    }

    private async Task<List<PullRequestRuleInput>> ListAsync()
    {
        await using var ctx = _db.NewContext();
        return await NewService(ctx).ListAsync();
    }

    private PullRequestRuleService NewService(ALDevToolbox.Data.AppDbContext ctx) =>
        new(ctx, _db.OrgContext, _db.NewGitHubAppClient(ctx, new FakeGitHubApi()), NullLogger<PullRequestRuleService>.Instance);
}
