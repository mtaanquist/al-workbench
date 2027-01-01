using System.Net;
using System.Text.Json;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// The pull request file list a build is skipped by (#1953): every page read, renames
/// counted under both names, and anything GitHub could not list in full answered null.
/// </summary>
public sealed class GitHubAppClientPullRequestFilesTests : IDisposable
{
    private const string Files = "/repos/cronus-dk/customer-app/pulls/7/files";

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Every_page_is_read_and_a_rename_counts_under_both_names()
    {
        var api = new FakeGitHubApi().OnSequence(HttpMethod.Get, Files,
            (HttpStatusCode.OK, Page(100, "app/src/File")),
            (HttpStatusCode.OK, """[{"filename":"app/src/New.Codeunit.al","previous_filename":"old/Old.Codeunit.al","status":"renamed"}]"""));

        var paths = await ListAsync(api);

        paths.Should().HaveCount(102);
        paths.Should().Contain(["app/src/New.Codeunit.al", "old/Old.Codeunit.al"]);
        api.Calls.Count(c => c.Contains("/files")).Should().Be(2);
    }

    [Fact]
    public async Task A_list_at_GitHubs_limit_is_not_trusted_to_be_complete()
    {
        var pages = Enumerable.Range(0, GitHubAppClient.PullRequestFileListLimit / 100)
            .Select(i => (HttpStatusCode.OK, (string?)Page(100, $"app/p{i}/File")))
            .ToArray();
        var api = new FakeGitHubApi().OnSequence(HttpMethod.Get, Files, pages);

        (await ListAsync(api)).Should().BeNull("GitHub lists no more than this, so the rest are unknown");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, """{"message":"not a list"}""")]
    [InlineData(HttpStatusCode.OK, """[{"status":"modified"}]""")]
    public async Task An_answer_that_is_not_a_file_list_is_null(HttpStatusCode status, string json)
    {
        var api = new FakeGitHubApi().On(HttpMethod.Get, Files, status, json);

        (await ListAsync(api)).Should().BeNull();
    }

    private async Task<IReadOnlyList<string>?> ListAsync(FakeGitHubApi api)
    {
        await using var ctx = _db.NewContext();
        return await _db.NewGitHubAppClient(ctx, api).ListPullRequestFilesAsync("ghs_installation", "cronus-dk", "customer-app", 7);
    }

    private static string Page(int count, string prefix) =>
        JsonSerializer.Serialize(Enumerable.Range(1, count).Select(i => new { filename = $"{prefix}{i}.al", status = "modified" }));
}
