using ALDevToolbox.Services.Migration;
using AwesomeAssertions;
using static ALDevToolbox.Tests.Migration.MigrationTestFiles;

namespace ALDevToolbox.Tests.Migration;

/// <summary>
/// A repository with no extension moves into a plain repository of its own
/// (#1827): named after the new repository so the customer's sort together,
/// holding main as it was less the Azure DevOps pipelines, plus an ARCHIVE.md.
/// </summary>
public sealed class MigrationCompanionsTests : IDisposable
{
    private readonly MigrationTempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("abj-core", "RidderSyncService", "abj-core-ridder-sync-service")]
    [InlineData("abj-core", "ABJ Core Sync", "abj-core-sync")]
    [InlineData("abj", "abj-portal", "abj-portal")]
    [InlineData("cronus-as", "HTTPClient.Tools", "cronus-as-http-client-tools")]
    [InlineData("", "RidderSyncService", "ridder-sync-service")]
    [InlineData("abj-core", "...", "abj-core-companion")]
    public void The_suggested_name_follows_the_new_repository(string main, string source, string expected) =>
        MigrationCompanions.SuggestName(main, source).Should().Be(expected);

    [Fact]
    public void A_suggested_name_never_runs_past_what_github_keeps() =>
        MigrationCompanions.SuggestName(new string('a', 95), "SyncService").Length.Should().BeLessThanOrEqualTo(100);

    [Fact]
    public void The_azure_devops_pipelines_stay_behind_and_everything_else_moves()
    {
        var repo = Source();

        var companion = MigrationCompanions.Read("r9", new ClonedSource("RidderSyncService", repo));

        companion.RepositoryId.Should().Be("r9");
        companion.FileCount.Should().Be(5, "four files of its own and ARCHIVE.md");
        companion.LeftBehind.Select(l => (l.Path, l.FileCount, l.Reason)).Should().BeEquivalentTo(new[]
        {
            (".azuredevops/", 2, MigrationLeftBehindReason.AzureDevOpsPipeline),
            ("azure-pipelines.yml", 1, MigrationLeftBehindReason.AzureDevOpsPipeline),
        });
    }

    [Fact]
    public void The_copy_holds_the_files_as_they_were_and_an_archive_pointing_back()
    {
        var repo = Source();
        var destination = Path.Combine(_temp.Path, "out");
        var source = new ClonedSource("RidderSyncService", repo, "https://dev.azure.com/abj/Core/_git/RidderSyncService");

        MigrationCompanions.Copy(source, destination, new DateTime(2026, 12, 8), new AzureDevOpsProject("abj", "Core"),
            new Dictionary<string, string> { ["RidderSyncService"] = "abcdef1234567" });

        Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(destination, f).Replace('\\', '/'))
            .Should().BeEquivalentTo(".gitignore", "README.md", "RidderSyncService.sln", "src/Worker.cs", "ARCHIVE.md");
        File.ReadAllText(Path.Combine(destination, "src", "Worker.cs")).Should().Be("class Worker { }");
        File.ReadAllText(Path.Combine(destination, "ARCHIVE.md"))
            .Should().Contain("2026-12-08")
            .And.Contain("[RidderSyncService](https://dev.azure.com/abj/Core/_git/RidderSyncService)")
            .And.Contain("abcdef1");
    }

    [Fact]
    public void A_link_is_never_followed_and_is_listed_as_left_behind()
    {
        var repo = Source();
        var outside = _temp.Sub("outside");
        WriteFile(Path.Combine(outside, "secret.txt"), "not part of the clone");
        File.CreateSymbolicLink(Path.Combine(repo, "src", "linked.txt"), Path.Combine(outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(repo, "shared"), outside);
        var source = new ClonedSource("RidderSyncService", repo);

        var companion = MigrationCompanions.Read("r9", source);
        var destination = Path.Combine(_temp.Path, "out");
        MigrationCompanions.Copy(source, destination, new DateTime(2026, 12, 8), null, new Dictionary<string, string>());

        companion.LeftBehind.Where(l => l.Reason == MigrationLeftBehindReason.Link).Select(l => l.Path)
            .Should().BeEquivalentTo("shared", "src/linked.txt");
        companion.FileCount.Should().Be(5);
        Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
            .Should().NotContain(f => f.EndsWith("secret.txt") || f.EndsWith("linked.txt"));
    }

    [Fact]
    public void The_sources_own_archive_gives_way_in_any_spelling()
    {
        var repo = Source();
        WriteFile(Path.Combine(repo, "archive.md"), "old");
        var destination = Path.Combine(_temp.Path, "out");

        MigrationCompanions.Read("r9", new ClonedSource("RidderSyncService", repo)).FileCount.Should().Be(5);
        MigrationCompanions.Copy(new ClonedSource("RidderSyncService", repo), destination, new DateTime(2026, 12, 8), null, new Dictionary<string, string>());

        Directory.EnumerateFiles(destination).Select(Path.GetFileName)
            .Where(n => n!.Equals("ARCHIVE.md", StringComparison.OrdinalIgnoreCase)).Should().Equal("ARCHIVE.md");
    }

    [Fact]
    public void A_plain_repository_has_nothing_to_warn_about() =>
        MigrationCompanions.Warnings(new ClonedSource("RidderSyncService", Source())).Should().BeEmpty();

    [Fact]
    public void Submodules_and_lfs_files_are_called_out_since_a_copy_loses_them()
    {
        var repo = Source();
        WriteFile(Path.Combine(repo, ".gitmodules"), "[submodule \"shared\"]\n\tpath = shared");
        WriteFile(Path.Combine(repo, ".gitattributes"), "*.png filter=lfs diff=lfs merge=lfs -text");

        var warnings = MigrationCompanions.Warnings(new ClonedSource("RidderSyncService", repo));

        warnings.Should().HaveCount(2).And.OnlyContain(w => w.Severity == MigrationFindingSeverity.Warning && w.RepositoryName == "RidderSyncService");
        warnings.Select(w => w.Message).Should().Contain(m => m.Contains("submodules")).And.Contain(m => m.Contains("LFS"));
    }

    /// <summary>A C# repository as cloned: its own .gitignore, a pipeline file and folder, and a .git folder.</summary>
    private string Source()
    {
        var repo = _temp.Sub("ridder");
        WriteFile(Path.Combine(repo, ".gitignore"), "bin/");
        WriteFile(Path.Combine(repo, "README.md"), "# Ridder");
        WriteFile(Path.Combine(repo, "RidderSyncService.sln"));
        WriteFile(Path.Combine(repo, "src", "Worker.cs"), "class Worker { }");
        WriteFile(Path.Combine(repo, "azure-pipelines.yml"));
        WriteFile(Path.Combine(repo, ".azuredevops", "pull_request_template.md"));
        WriteFile(Path.Combine(repo, ".azuredevops", "policies", "x.json"));
        WriteFile(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/main");
        return repo;
    }
}
