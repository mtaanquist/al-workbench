using System.Net;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Generation;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.Organizations;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Tests.Builders;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.GitHub;

/// <summary>
/// The Repositories list's workspace files column (issue #1719, part 2): which of the
/// files the workbench manages a repository is missing or has changed, and the pull
/// request that brings them back in step.
/// </summary>
public sealed class RepositoryFilesServiceTests : IDisposable
{
    private const int UserId = 6340;
    private const long InstallationId = 42;
    private const string OrgLogin = "cronus-dk";
    private const string Repo = "cronus-dk/payment-import";
    private const string StandardPath = ".github/workflows/build.yml";
    private const string StandardContent = "name: Build\non: push\n";
    private const string CodeWorkspace = "cronus.code-workspace";

    private readonly TestDb _db = new();
    private readonly DeferredRepositoryRechecks _deferred = new();

    /// <summary>The organisation's scan gate, this class's own: other classes act as the same organisation.</summary>
    private readonly ALDevToolbox.Services.Workers.KeyedGate<int> _gate = new();

    public RepositoryFilesServiceTests()
    {
        using var ctx = _db.NewContext();
        ctx.Users.Add(new User
        {
            Id = UserId,
            OrganizationId = TestDb.DefaultOrgId,
            Email = "lead@cronus.example",
            DisplayName = "lead@cronus.example",
            PasswordHash = "x",
            Role = UserRole.User,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        });
        ctx.SaveChanges();
        _db.OrgContext.CurrentUserId = UserId;
    }

    public void Dispose() => _db.Dispose();

    // ── Comparing ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_check_records_the_files_a_repository_is_missing_or_has_changed()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync();
        var gitignore = expected.Single(f => f.Path == PlatformOrganizationFiles.GitignorePath);

        var api = RepositoryApi()
            .On(HttpMethod.Get, $"/repos/{Repo}/contents/{StandardPath}", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson(StandardPath, StandardContent.Replace("\n", "\r\n")))
            .On(HttpMethod.Get, $"/repos/{Repo}/contents/{PlatformOrganizationFiles.GitignorePath}", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson(".gitignore", gitignore.Content + "\nmy-local-stuff/\n"));
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.CheckRepositoryAsync(Repo)).Should().Be(RepositoryCheckOutcome.Checked);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.Repository.Should().Be(Repo);
        check.ChangedPaths.Should().Equal(PlatformOrganizationFiles.GitignorePath);
        check.MissingPaths.Should().Contain(PlatformOrganizationFiles.RulesetPath);
        check.MissingPaths.Should().NotContain(StandardPath, "a different line ending is not a different file");
        check.MissingPaths.Concat(check.ChangedPaths).Should().NotContain(
            [PlatformOrganizationFiles.ReadmePath, PlatformOrganizationFiles.AppJsonPath],
            "files with placeholders are starting points the team edits");
        check.PullRequestNumber.Should().BeNull();
        check.TemplateKey.Should().Be("runtime-test", "the list shows which template each repository is on");
    }

    [Fact]
    public async Task A_repository_without_the_saved_workspace_settings_is_compared_on_its_standards_only()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var api = RepositoryApi(withSavedSettings: false);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        await service.CheckRepositoryAsync(Repo);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.MissingPaths.Should().Equal(StandardPath);
        check.ChangedPaths.Should().BeEmpty();
        check.TemplateKey.Should().BeEmpty("a repository read without settings names no template, which is not the same as not read");
    }

    [Fact]
    public async Task A_repository_of_a_solution_the_viewer_cannot_see_is_not_checked_for_them()
    {
        await ReadyAsync();
        await SeedSolutionAsync(ProjectVisibility.Private);
        var api = RepositoryApi();
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.CheckRepositoryAsync(Repo)).Should().Be(RepositoryCheckOutcome.NotTracked);
        api.Calls.Should().NotContain(c => c.Contains($"/repos/{Repo}"));
    }

    [Fact]
    public void Workspace_settings_the_team_added_are_kept_and_only_what_differs_is_written()
    {
        var expected = new ExpectedRepositoryFile("cronus.code-workspace",
            """{"folders":[],"settings":{"al.enableCodeAnalysis":true,"editor":{"tabSize":4}}}""",
            IsWorkspaceSettings: true);

        RepositoryFilesService.Updated(expected, """
            {
              // the team's own
              "folders": [{"path": "Core"}],
              "settings": {"al.enableCodeAnalysis": true, "editor": {"tabSize": 4, "wordWrap": "on"}, "mine": 1,},
            }
            """).Should().BeNull("every value the organisation sets is already there");

        var updated = RepositoryFilesService.Updated(expected,
            """{"folders":[{"path":"Core"}],"settings":{"editor":{"tabSize":2,"wordWrap":"on"},"mine":1}}""");

        updated.Should().NotBeNull();
        var json = System.Text.Json.Nodes.JsonNode.Parse(updated!)!;
        json["folders"]![0]!["path"]!.GetValue<string>().Should().Be("Core");
        json["settings"]!["al.enableCodeAnalysis"]!.GetValue<bool>().Should().BeTrue();
        json["settings"]!["editor"]!["tabSize"]!.GetValue<int>().Should().Be(4);
        json["settings"]!["editor"]!["wordWrap"]!.GetValue<string>().Should().Be("on");
        json["settings"]!["mine"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task A_workspace_whose_extensions_are_not_the_templates_is_not_told_to_hide_the_templates_folders()
    {
        // A migrated repository keeps its own extension folders (#1881): the root's
        // files.exclude hides those, not the ones the template would have made.
        await ReadyAsync();
        await SeedSolutionAsync();
        var generated = await GeneratedCodeWorkspaceAsync();
        generated["settings"]!["files.exclude"]!.AsObject().Select(p => p.Key).Should().Contain("Core",
            "the template's own extension folder is hidden under the root in a new workspace");

        var expected = await ExpectedAsync(CodeWorkspace);
        var workspace = expected.Single(f => f.IsWorkspaceSettings);
        var repository = System.Text.Json.Nodes.JsonNode.Parse(workspace.Content)!.AsObject();
        repository["folders"] = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["path"] = "Payments" },
            new System.Text.Json.Nodes.JsonObject { ["path"] = ".", ["name"] = "Root" });
        // The repository hides only its own folder, as a migration writes it.
        var exclude = (generated["settings"]!["files.exclude"]!.DeepClone() as System.Text.Json.Nodes.JsonObject)!;
        foreach (var folder in generated["folders"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()))
        {
            exclude.Remove(folder);
        }
        exclude["Payments"] = true;
        repository["settings"]!["files.exclude"] = exclude;

        var api = RepositoryApi(codeWorkspace: repository.ToJsonString());
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.ChangedPaths.Should().NotContain(CodeWorkspace);
        check.MissingPaths.Should().NotContain(CodeWorkspace);
    }

    [Fact]
    public async Task A_setting_the_organisation_changed_in_the_workspace_file_is_still_reported()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync(CodeWorkspace);
        var repository = System.Text.Json.Nodes.JsonNode.Parse(expected.Single(f => f.IsWorkspaceSettings).Content)!.AsObject();
        var settings = repository["settings"]!.AsObject();
        settings.Should().NotBeEmpty("the test template sets workspace settings");
        var key = settings.First().Key;
        settings[key] = "changed by hand";

        var api = RepositoryApi(codeWorkspace: repository.ToJsonString());
        var (service, ctx) = NewService(api);
        await using var __ = ctx;
        await service.CheckRepositoryAsync(Repo);

        await using var read = _db.NewContext();
        (await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync()).ChangedPaths.Should().Contain(CodeWorkspace);
    }

    [Fact]
    public void A_workspace_file_is_told_to_hide_its_own_folders_under_the_root_not_the_templates()
    {
        var expected = new ExpectedRepositoryFile("cronus.code-workspace",
            RepositoryFilesService.WithoutFolderExclusions("""
                {"folders":[{"path":"Core"},{"path":"Hotfix"},{"path":".","name":"Root"}],
                 "settings":{"files.exclude":{"Core":true,"Hotfix":true,"**/.alpackages":true}}}
                """),
            IsWorkspaceSettings: true);

        RepositoryFilesService.Updated(expected, """
            {"folders":[{"path":"Payments"},{"path":".","name":"Root"}],
             "settings":{"files.exclude":{"Payments":true,"**/.alpackages":true}}}
            """).Should().BeNull("the repository hides its own folder and nothing else is asked of it");

        var updated = RepositoryFilesService.Updated(expected, """
            {"folders":[{"path":"Payments"},{"path":".","name":"Root"}],"settings":{}}
            """);

        updated.Should().NotBeNull();
        var exclude = System.Text.Json.Nodes.JsonNode.Parse(updated!)!["settings"]!["files.exclude"]!.AsObject();
        exclude.Select(p => p.Key).Should().BeEquivalentTo(["Payments", "**/.alpackages"]);
    }

    [Fact]
    public void Without_a_root_entry_no_folder_is_asked_to_be_hidden()
    {
        var expected = new ExpectedRepositoryFile("cronus.code-workspace",
            """{"folders":[{"path":"Core"}],"settings":{"files.exclude":{"Core":true}}}""", IsWorkspaceSettings: true);

        RepositoryFilesService.WithoutFolderExclusions(expected.Content).Should().NotContain("files.exclude",
            "an exclude list left empty is dropped rather than demanded");
        RepositoryFilesService.Updated(expected with { Content = RepositoryFilesService.WithoutFolderExclusions(expected.Content) },
            """{"folders":[{"path":"Payments"}],"settings":{}}""").Should().BeNull();
    }

    // ── Changing the template ───────────────────────────────────────────

    [Fact]
    public async Task Changing_the_template_rewrites_the_settings_and_brings_in_that_templates_files()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedOnPremisesTemplateAsync("# on-premises: keep symbols\n");
        var expected = await ExpectedAsync();
        var api = WritableApi(expected, except: null);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.GetTemplateAsync(Repo)).TemplateKey.Should().Be("runtime-test");
        var result = await service.ChangeTemplateAsync(Repo, "runtime-onprem");

        result.Refusal.Should().BeNull();
        result.IsNewPullRequest.Should().BeTrue();
        var blobs = api.Bodies.Where(b => b.Call.Contains("/git/blobs")).Select(b => DecodeBlob(b.Body)).ToList();
        blobs.Should().Contain(b => b.Contains("template = \"runtime-onprem\"") && b.Contains("CRO Core"),
            "the settings file names the new template and keeps everything else in it");
        blobs.Should().Contain("# on-premises: keep symbols\n");
        api.Bodies.Single(b => b.Call.StartsWith("POST") && b.Call.EndsWith("/pulls")).Body
            .Should().Contain(WorkspaceConfigService.FileName);
    }

    [Fact]
    public async Task A_template_that_is_not_the_organisations_is_refused_and_nothing_is_written()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var api = WritableApi(await ExpectedAsync(), except: null);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        var result = await service.ChangeTemplateAsync(Repo, "nonsense");

        result.PullRequest.Should().BeNull();
        result.Refusal.Should().Contain("Pick one of your organisation's templates");
        api.Calls.Should().NotContain(c => c.StartsWith("POST") && c.Contains("/git/"));
    }

    [Fact]
    public async Task A_repository_without_saved_settings_has_no_template_to_change()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedOnPremisesTemplateAsync("x\n");
        var api = RepositoryApi(withSavedSettings: false)
            .On(HttpMethod.Get, $"/repos/{Repo}/git/ref/heads/{RepositoryFilesService.Branch}", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.GetTemplateAsync(Repo)).Should().Be(((string?)null, (string?)null));
        var result = await service.ChangeTemplateAsync(Repo, "runtime-onprem");

        result.Refusal.Should().Contain("no AL Workbench settings file");
        api.Calls.Should().NotContain(c => c.StartsWith("POST") && c.Contains("/git/"));
    }

    [Fact]
    public void The_template_line_is_the_only_line_rewritten()
    {
        const string toml = "# kept comment\r\nschema_version = 1\r\nkind = \"workspace\"\r\n\r\n[workspace]\r\ntemplate = \"saas\"  # chosen at creation\r\nname = \"CRONUS\"\r\n\r\n[[workspace.extensions]]\r\ntemplate = \"not-this-one\"\r\n";

        WorkspaceConfigTemplate.Read(toml).Should().Be("saas");
        WorkspaceConfigTemplate.Write(toml, "on-premises").Should().Be(toml.Replace("template = \"saas\"  # chosen at creation", "template = \"on-premises\" # chosen at creation"));
        WorkspaceConfigTemplate.Write("[workspace]\ntemplate = \"saas\"", "x").Should().Be("[workspace]\ntemplate = \"x\"", "a file without a final newline keeps none");
        WorkspaceConfigTemplate.Read("kind = \"extension\"\n[extension]\ntemplate = \"saas\"\n").Should().BeNull();
        WorkspaceConfigTemplate.Write("kind = \"extension\"\n[extension]\ntemplate = \"saas\"\n", "x").Should().BeNull();
    }

    [Fact]
    public async Task Updating_the_files_pull_request_keeps_a_template_change_already_in_it()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        const string onPrem = "# on-premises: keep symbols\n";
        await SeedOnPremisesTemplateAsync(onPrem);
        var expected = await ExpectedAsync();
        var onPremSettings = WorkspaceConfigTemplate.Write(SavedSettings(), "runtime-onprem")!;
        var shared = expected.Single(f => f.Path == PlatformOrganizationFiles.GitignorePath).Content;
        var api = WritableApi(expected, except: null)
            .On(HttpMethod.Get, $"/repos/{Repo}/pulls", HttpStatusCode.OK,
                $"[{{\"number\":31,\"html_url\":\"https://github.com/{Repo}/pull/31\"}}]")
            .On(HttpMethod.Get, $"/repos/{Repo}/git/ref/heads/{RepositoryFilesService.Branch}", HttpStatusCode.OK,
                "{\"object\":{\"sha\":\"pr-head\"}}")
            .On(HttpMethod.Get, $"/repos/{Repo}/contents/{WorkspaceConfigService.FileName}", request =>
                (HttpStatusCode.OK, FakeGitHubApi.FileContentsJson(WorkspaceConfigService.FileName,
                    (request.RequestUri!.Query.Contains("pr-head") || request.RequestUri.Query.Contains("workspace-files")) ? onPremSettings : SavedSettings())))
            .On(HttpMethod.Get, $"/repos/{Repo}/contents/{PlatformOrganizationFiles.GitignorePath}", request =>
                (HttpStatusCode.OK, FakeGitHubApi.FileContentsJson(".gitignore",
                    (request.RequestUri!.Query.Contains("pr-head") || request.RequestUri.Query.Contains("workspace-files")) ? onPrem : shared)));
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.GetTemplateAsync(Repo)).TemplateKey.Should().Be("runtime-onprem",
            "the dialog shows the template the open pull request switches to");
        var result = await service.OpenPullRequestAsync(Repo);

        result.Refusal.Should().BeNull();
        api.Calls.Should().NotContain(c => c.Contains("/git/blobs"),
            "the pull request already matches the template it switches to, so the old template's files are not written back");
    }

    [Fact]
    public async Task A_deprecated_template_is_not_offered_or_accepted()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedOnPremisesTemplateAsync("x\n");
        await using (var seed = _db.NewContext())
        {
            (await seed.RuntimeTemplates.SingleAsync(t => t.Key == "runtime-onprem")).Deprecated = true;
            await seed.SaveChangesAsync();
        }
        var api = WritableApi(await ExpectedAsync(), except: null);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.TemplateChoicesAsync()).Select(c => c.Key).Should().Equal("runtime-test");
        (await service.ChangeTemplateAsync(Repo, "runtime-onprem")).Refusal.Should().Contain("Pick one of your organisation's templates");
    }

    private async Task SeedOnPremisesTemplateAsync(string gitignore)
    {
        await using var ctx = _db.NewContext();
        var template = TemplateBuilder.Default(key: "runtime-onprem");
        ctx.RuntimeTemplates.Add(template);
        await ctx.SaveChangesAsync();
        var fileIds = await ctx.OrganizationFiles.OrderBy(f => f.Ordering).Select(f => new { f.Id, f.Path }).ToListAsync();
        for (var i = 0; i < fileIds.Count; i++)
        {
            ctx.RuntimeTemplateIncludedFiles.Add(new RuntimeTemplateIncludedFile
            {
                OrganizationId = TestDb.DefaultOrgId,
                RuntimeTemplateId = template.Id,
                OrganizationFileId = fileIds[i].Id,
                Ordering = i,
                ContentOverride = fileIds[i].Path == PlatformOrganizationFiles.GitignorePath ? gitignore : null,
            });
        }
        await ctx.SaveChangesAsync();
    }

    private static string DecodeBlob(string body) =>
        System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(
            System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("content").GetString()!));

    // ── The pull request ─────────────────────────────────────────────────

    [Fact]
    public async Task The_pull_request_writes_only_the_files_that_differ_and_is_recorded_on_the_row()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync();
        var api = WritableApi(expected, except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);

        var result = await service.OpenPullRequestAsync(Repo);

        result.Refusal.Should().BeNull();
        result.IsNewPullRequest.Should().BeTrue();
        result.FileCount.Should().Be(1);
        result.PullRequest!.Number.Should().Be(31);
        api.Bodies.Count(b => b.Call.Contains("/git/blobs")).Should().Be(1);
        api.Bodies.Single(b => b.Call.StartsWith("POST") && b.Call.EndsWith("/git/refs")).Body
            .Should().Contain($"refs/heads/{RepositoryFilesService.Branch}");
        api.Bodies.Single(b => b.Call.StartsWith("POST") && b.Call.EndsWith("/pulls")).Body
            .Should().Contain("build.yml");

        await using var read = _db.NewContext();
        (await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync()).PullRequestNumber.Should().Be(31);
        // The commit is remembered as the workbench's own, so it can be merged for the
        // organisation later (#1938).
        var head = await read.GitHubWorkbenchBranchHeads.AsNoTracking().SingleAsync();
        (head.Branch, head.PullRequestNumber, head.Trusted).Should().Be((RepositoryFilesService.Branch, 31, true));
    }

    // ── Automatic pull requests ──────────────────────────────────────────

    [Fact]
    public async Task The_automatic_run_opens_the_pull_request_once_and_does_not_offer_it_again_after_it_is_closed()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var expected = await ExpectedAsync();
        var api = WritableApi(expected, except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);

        var first = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        first.Should().Be(new AutomaticUpdatePullRequests(1, null));
        api.Calls.Count(c => c.StartsWith("POST") && c.EndsWith("/pulls")).Should().Be(1);
        await using (var read = _db.NewContext())
        {
            var offer = await read.GitHubWorkspaceFilesOffers.AsNoTracking().SingleAsync();
            (offer.Repository, offer.PullRequestNumber, offer.IsAutomatic).Should().Be((Repo, 31, true));
        }

        // GitHub now has no pull request open (somebody closed it) and the repository is
        // still behind: the same changes are not proposed again, and nothing is written.
        var calls = api.Calls.Count;
        var again = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        again.Should().Be(new AutomaticUpdatePullRequests(0, null));
        api.Calls.Skip(calls).Should().NotContain(c => c.StartsWith("POST") && c.Contains("/repos/"));
    }

    [Fact]
    public async Task Fixing_a_file_by_hand_does_not_make_a_closed_proposal_new()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);
        await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        // The team closed it and changed something else the check looks at.
        await ctx.GitHubRepositoryFileChecks.ExecuteUpdateAsync(s => s
            .SetProperty(c => c.ChangedPaths, new List<string> { ".gitignore" }));
        var calls = api.Calls.Count;
        (await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync())).Opened.Should().Be(0);
        api.Calls.Skip(calls).Should().NotContain(c => c.StartsWith("POST") && c.Contains("/repos/"));
    }

    [Fact]
    public async Task The_automatic_run_stops_when_its_person_can_no_longer_manage_the_solution()
    {
        await ReadyAsync();
        await SeedSolutionAsync(ProjectVisibility.Private, autoWorkspaceFiles: true);
        var (service, ctx) = NewService(WritableApi(await ExpectedAsync(), except: StandardPath));
        await using var _ = ctx;

        (await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync()))
            .Should().Be(new AutomaticUpdatePullRequests(0, DependencyDriftService.AutomaticNoAccessMessage));
    }

    [Fact]
    public async Task A_change_to_the_organisations_files_is_offered_again_after_a_closed_pull_request()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);
        await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        await using (var edit = _db.NewContext())
        {
            await edit.GitHubRepositoryStandardFiles.ExecuteUpdateAsync(s => s.SetProperty(f => f.Content, "name: Build\non: [push, pull_request]\n"));
        }
        var calls = api.Calls.Count;
        var result = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        result.Opened.Should().Be(1);
        api.Calls.Skip(calls).Count(c => c.StartsWith("POST") && c.EndsWith("/pulls")).Should().Be(1);
        (await _db.NewContext().GitHubWorkspaceFilesOffers.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Changes_a_person_already_proposed_by_hand_are_not_proposed_again_by_the_automatic_run()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);
        await service.OpenPullRequestAsync(Repo);
        (await _db.NewContext().GitHubWorkspaceFilesOffers.SingleAsync()).IsAutomatic.Should().BeFalse();

        var calls = api.Calls.Count;
        var result = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        result.Should().Be(new AutomaticUpdatePullRequests(0, null));
        api.Calls.Skip(calls).Should().NotContain(c => c.StartsWith("POST") && c.Contains("/repos/"));
    }

    [Fact]
    public async Task The_automatic_run_leaves_a_solution_with_the_setting_off_or_a_repository_with_nothing_to_update_alone()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: false);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);
        var calls = api.Calls.Count;

        (await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync())).Should().Be(new AutomaticUpdatePullRequests(0, null));

        await ctx.OeProjects.ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoWorkspaceFilesPullRequests, true));
        await ctx.GitHubRepositoryFileChecks.ExecuteUpdateAsync(s => s
            .SetProperty(c => c.MissingPaths, new List<string>())
            .SetProperty(c => c.ChangedPaths, new List<string>()));
        (await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync())).Should().Be(new AutomaticUpdatePullRequests(0, null));
        api.Calls.Skip(calls).Should().BeEmpty();
    }

    [Fact]
    public async Task The_automatic_run_paces_its_writes()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        // A clock that does not move, so every write after the first has to wait.
        var (service, ctx, drift) = NewServiceWithDrift(api, new ALDevToolbox.Tests.Auth.FakeTimeProvider(DateTimeOffset.UtcNow));
        await using var _ = ctx;
        var pauses = new List<TimeSpan>();
        drift.PauseAsync = (wait, _) => { pauses.Add(wait); return Task.CompletedTask; };
        await service.CheckRepositoryAsync(Repo);

        await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        // Blob, tree, commit, branch and pull request: the first waits for nobody.
        pauses.Should().HaveCount(4).And.AllSatisfy(w => w.Should().Be(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task The_automatic_run_stops_at_a_rate_limit_and_says_so()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath)
            .On(HttpMethod.Post, $"/repos/{Repo}/git/blobs", HttpStatusCode.Forbidden,
                "{\"message\":\"You have exceeded a secondary rate limit.\"}");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);

        var result = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        result.Should().Be(new AutomaticUpdatePullRequests(0, null, RateLimited: true));
        (await _db.NewContext().GitHubWorkspaceFilesOffers.AnyAsync()).Should().BeFalse();
    }

    // The GitHub App writes, on the standing of the person who turned it on (#1990).

    private const string PermissionPath = $"/repos/{Repo}/collaborators/cronus-dev/permission";

    [Fact]
    public async Task The_automatic_run_writes_as_the_GitHub_App_and_names_who_turned_it_on()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);
        // The person's own token is dead: expired, with nothing to renew it.
        await ctx.UserExternalLogins.ExecuteUpdateAsync(s => s
            .SetProperty(l => l.AccessTokenExpiresAt, DateTime.UtcNow.AddDays(-1))
            .SetProperty(l => l.RefreshTokenEncrypted, (string?)null));
        var calls = api.Calls.Count;

        var result = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        result.Should().Be(new AutomaticUpdatePullRequests(1, null));
        api.Credentials.Skip(calls).Where(c => c.Call.Contains("/repos/"))
            .Should().OnlyContain(c => c.Token == "ghs_installation");
        api.Bodies.Single(b => b.Call.EndsWith($"/repos/{Repo}/pulls")).Body.Should().Contain("Opened automatically by AL Workbench.");
        (await _db.NewContext().GitHubWorkbenchBranchHeads.SingleAsync()).Trusted
            .Should().BeTrue("the workbench still records the commit it pushed");
    }

    [Theory]
    [InlineData("read")]
    [InlineData("none")]
    public async Task The_automatic_run_writes_nothing_when_the_person_can_no_longer_write(string permission)
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);
        api.On(HttpMethod.Get, PermissionPath, HttpStatusCode.OK, FakeGitHubApi.PermissionJson(permission));
        var calls = api.Calls.Count;

        var result = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        result.Should().Be(new AutomaticUpdatePullRequests(0, DependencyDriftService.AutomaticNoGitHubAccessMessage));
        api.Calls.Skip(calls).Should().NotContain(c => !c.StartsWith("GET") && c.Contains("/repos/"));
    }

    [Fact]
    public async Task The_automatic_run_waits_for_another_night_when_GitHub_cannot_be_asked_about_the_person()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);
        api.On(HttpMethod.Get, PermissionPath, FakeGitHubApi.Unreachable);
        var calls = api.Calls.Count;

        var result = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        result.Should().Be(new AutomaticUpdatePullRequests(0, null, Unanswered: true));
        api.Calls.Skip(calls).Should().NotContain(c => !c.StartsWith("GET") && c.Contains("/repos/"));
    }

    [Fact]
    public async Task A_person_with_no_GitHub_account_connected_pauses_the_automatic_run()
    {
        await ReadyAsync();
        await SeedSolutionAsync(autoWorkspaceFiles: true);
        var api = WritableApi(await ExpectedAsync(), except: StandardPath);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        await service.CheckRepositoryAsync(Repo);
        await ctx.UserExternalLogins.ExecuteDeleteAsync();

        var result = await service.OpenAutomaticPullRequestsAsync(await ProjectIdAsync());

        result.Should().Be(new AutomaticUpdatePullRequests(0, DependencyDriftService.AutomaticNotLinkedMessage));
    }

    private async Task<int> ProjectIdAsync() =>
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync()).Id;

    [Fact]
    public async Task A_branch_left_without_an_open_pull_request_is_stepped_past_not_reset()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync();
        var api = WritableApi(expected, except: StandardPath)
            .On(HttpMethod.Get, $"/repos/{Repo}/git/ref/heads/{RepositoryFilesService.Branch}", HttpStatusCode.OK,
                "{\"object\":{\"sha\":\"somebodys-work\"}}")
            .On(HttpMethod.Get, $"/repos/{Repo}/git/ref/heads/{RepositoryFilesService.Branch}-2", HttpStatusCode.NotFound,
                "{\"message\":\"Not Found\"}");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        var result = await service.OpenPullRequestAsync(Repo);

        result.IsNewPullRequest.Should().BeTrue();
        api.Bodies.Single(b => b.Call.StartsWith("POST") && b.Call.EndsWith("/git/refs")).Body
            .Should().Contain($"refs/heads/{RepositoryFilesService.Branch}-2");
        api.Calls.Should().NotContain(c => c.StartsWith("PATCH") && c.Contains("/git/refs/heads/"));
    }

    [Fact]
    public async Task Nothing_is_opened_when_every_file_already_matches()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync();
        var api = WritableApi(expected, except: null);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        var result = await service.OpenPullRequestAsync(Repo);

        result.PullRequest.Should().BeNull();
        result.IsUpToDate.Should().BeTrue();
        api.Calls.Should().NotContain(c => c.Contains("/git/blobs"));
    }

    [Fact]
    public async Task A_refused_workflow_file_names_the_permission_the_GitHub_App_is_missing()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync();
        var api = WritableApi(expected, except: StandardPath)
            .On(HttpMethod.Post, $"/repos/{Repo}/git/trees", HttpStatusCode.Forbidden,
                "{\"message\":\"Resource not accessible by integration\"}");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        var result = await service.OpenPullRequestAsync(Repo);

        result.PullRequest.Should().BeNull();
        result.Refusal.Should().Contain(StandardPath).And.Contain("permission to write workflow files");
        api.Calls.Should().NotContain(c => c.StartsWith("POST") && (c.EndsWith("/git/refs") || c.EndsWith("/pulls")));
    }

    [Fact]
    public async Task Any_other_refusal_says_what_GitHub_answered_rather_than_that_it_could_not_be_reached()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync();
        var api = WritableApi(expected, except: StandardPath)
            .On(HttpMethod.Post, $"/repos/{Repo}/git/trees", HttpStatusCode.UnprocessableEntity,
                "{\"message\":\"Repository rule violations found.\"}");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        var result = await service.OpenPullRequestAsync(Repo);

        result.PullRequest.Should().BeNull();
        result.Refusal.Should().Be("GitHub refused the change: Repository rule violations found. Nothing was changed.");
    }

    [Fact]
    public async Task A_refused_branch_with_no_workflow_file_asks_about_access_not_the_workflow_permission()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync();
        var changed = expected.First(f => !f.Path.StartsWith(".github/", StringComparison.Ordinal) && !f.IsWorkspaceSettings);
        var api = WritableApi(expected, except: changed.Path);
        api.On(HttpMethod.Get, $"/repos/{Repo}/contents/{StandardPath}", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson(StandardPath, StandardContent))
            .On(HttpMethod.Post, $"/repos/{Repo}/git/refs", HttpStatusCode.Forbidden,
                "{\"message\":\"Resource not accessible by integration\"}");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        var result = await service.OpenPullRequestAsync(Repo);

        result.PullRequest.Should().BeNull();
        result.Refusal.Should().StartWith("GitHub did not allow the change.").And.NotContain("workflow");
    }

    [Fact]
    public async Task A_GitHub_outage_is_not_reported_as_a_refusal()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var expected = await ExpectedAsync();
        var api = WritableApi(expected, except: StandardPath)
            .On(HttpMethod.Post, $"/repos/{Repo}/git/trees", HttpStatusCode.BadGateway, null);
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        var act = () => service.OpenPullRequestAsync(Repo);

        await act.Should().ThrowAsync<GitHubApiException>();
    }

    // ── Following a pull request that merged or closed (#1942) ────────────

    [Fact]
    public async Task A_workbench_pull_request_that_closes_is_read_again_with_no_person_in_scope()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedFileCheckAsync(pullRequestNumber: 31);
        var api = RepositoryApi();
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        _db.OrgContext.CurrentUserId = null;

        (await service.RefreshAfterPullRequestClosedAsync(Repo, 31)).Should().BeTrue();

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.PullRequestNumber.Should().BeNull();
        check.MissingPaths.Should().NotBeEquivalentTo(["stale.txt"], "the repository was read again");
        api.Calls.Should().Contain(c => c.Contains($"/repos/{Repo}/contents/"));
    }

    [Fact]
    public async Task An_update_pull_request_that_closes_is_no_longer_shown_as_open()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await using (var seed = _db.NewContext())
        {
            seed.GitHubUpdatePullRequests.Add(new GitHubUpdatePullRequest
            {
                OrganizationId = TestDb.DefaultOrgId,
                Repository = Repo,
                Version = "27.1",
                PullRequestNumber = 40,
                HtmlUrl = $"https://github.com/{Repo}/pull/40",
                OpenedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }
        var (service, ctx) = NewService(RepositoryApi());
        await using var _ = ctx;

        (await service.RefreshAfterPullRequestClosedAsync(Repo, 40)).Should().BeTrue();

        await using var read = _db.NewContext();
        (await read.GitHubUpdatePullRequests.AsNoTracking().SingleAsync()).SupersededAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_pull_request_the_workbench_did_not_open_changes_nothing_and_asks_GitHub_nothing()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedFileCheckAsync(pullRequestNumber: 31);
        var api = RepositoryApi();
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.RefreshAfterPullRequestClosedAsync(Repo, 99)).Should().BeFalse();

        await using var read = _db.NewContext();
        (await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync()).PullRequestNumber.Should().Be(31);
        api.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_close_during_a_running_check_does_not_wait_and_leaves_the_read_for_later()
    {
        // The webhook worker is one drain loop for every delivery: waiting here for the
        // nightly pass would hold all of them up.
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedFileCheckAsync(pullRequestNumber: 31);
        var api = RepositoryApi();
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        using (await _gate.EnterAsync(TestDb.DefaultOrgId))
        {
            var refresh = service.RefreshAfterPullRequestClosedAsync(Repo, 31);
            (await refresh.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
            (await service.CheckAgainIfFreeAsync(Repo)).Should().BeFalse("the other check still holds the organisation");
        }

        await using (var read = _db.NewContext())
        {
            var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
            check.PullRequestNumber.Should().BeNull("the pull request is marked closed straight away");
            check.MissingPaths.Should().Equal(["stale.txt"]);
        }
        api.Calls.Should().BeEmpty();
        _deferred.Snapshot().Should().ContainSingle().Which.Repository.Should().Be(Repo);
    }

    [Fact]
    public async Task A_read_left_for_later_reads_the_repository_once_the_check_has_finished()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedFileCheckAsync(pullRequestNumber: 31);
        var api = RepositoryApi();
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.CheckAgainIfFreeAsync(Repo)).Should().BeTrue();

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.MissingPaths.Should().NotEqual(["stale.txt"], "the repository was read again");
        api.Calls.Should().Contain(c => c.Contains($"/repos/{Repo}/contents/"));
    }

    // ── Open pull request and branch counts (#1944) ──────────────────────

    [Fact]
    public async Task A_check_counts_the_open_pull_requests_and_branches()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var api = RepositoryApi()
            .On(HttpMethod.Get, $"/repos/{Repo}/pulls", HttpStatusCode.OK, "[{\"number\":4},{\"number\":5},{\"number\":6}]")
            .On(HttpMethod.Get, $"/repos/{Repo}/branches", HttpStatusCode.OK, "[{\"name\":\"main\"},{\"name\":\"test\"}]");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.CheckRepositoryAsync(Repo)).Should().Be(RepositoryCheckOutcome.Checked);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.OpenPullRequestCount.Should().Be(3);
        check.BranchCount.Should().Be(2);
    }

    [Fact]
    public async Task A_count_GitHub_refuses_leaves_the_check_standing_with_the_count_unknown()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var api = RepositoryApi()
            .On(HttpMethod.Get, $"/repos/{Repo}/branches", HttpStatusCode.InternalServerError, "{\"message\":\"boom\"}");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.CheckRepositoryAsync(Repo)).Should().Be(RepositoryCheckOutcome.Checked);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.BranchCount.Should().BeNull();
        check.OpenPullRequestCount.Should().Be(0, "the count GitHub did answer is kept");
        check.MissingPaths.Should().NotBeEmpty("the files were still compared");
    }

    [Fact]
    public async Task A_recount_updates_only_the_counts_with_no_person_in_scope()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedFileCheckAsync(pullRequestNumber: 31);
        var api = RepositoryApi()
            .On(HttpMethod.Get, $"/repos/{Repo}/pulls", HttpStatusCode.OK, "[{\"number\":31}]")
            .On(HttpMethod.Get, $"/repos/{Repo}/branches", HttpStatusCode.OK, "[{\"name\":\"main\"}]");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;
        _db.OrgContext.CurrentUserId = null;

        await service.RecountAsync(Repo);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.OpenPullRequestCount.Should().Be(1);
        check.BranchCount.Should().Be(1);
        check.MissingPaths.Should().Equal(["stale.txt"], "a recount leaves what the last check found");
        check.PullRequestNumber.Should().Be(31);
    }

    [Fact]
    public async Task A_recount_of_a_repository_never_checked_asks_GitHub_nothing()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var api = RepositoryApi();
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        await service.RecountAsync(Repo);

        api.Calls.Should().BeEmpty();
        await using var read = _db.NewContext();
        (await read.GitHubRepositoryFileChecks.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_check_of_every_repository_keeps_the_last_counts_when_GitHub_will_not_count_this_time()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        await SeedFileCheckAsync(pullRequestNumber: 31, openPullRequests: 4, branches: 9);
        var api = RepositoryApi()
            .OnWithHeaders(HttpMethod.Get, $"/repos/{Repo}/pulls", request => IsCount(request)
                ? (HttpStatusCode.Forbidden, "{\"message\":\"API rate limit exceeded\"}", [("x-ratelimit-remaining", "0")])
                : (HttpStatusCode.OK, "[]", []))
            .On(HttpMethod.Get, $"/repos/{Repo}/branches", HttpStatusCode.InternalServerError, "{\"message\":\"boom\"}");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.CheckAllAsync()).Should().Be(1);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.MissingPaths.Should().NotEqual(["stale.txt"], "the rest of the row was read again");
        check.OpenPullRequestCount.Should().Be(4, "a refused count is no reason to forget the last one");
        check.BranchCount.Should().Be(9);
    }

    [Fact]
    public async Task A_count_is_read_from_the_last_page_GitHub_names_in_one_call()
    {
        await ReadyAsync();
        await SeedSolutionAsync();
        var api = RepositoryApi()
            .OnWithHeaders(HttpMethod.Get, $"/repos/{Repo}/pulls", request => IsCount(request)
                ? (HttpStatusCode.OK, "[{\"number\":4}]",
                [
                    ("Link", "<https://api.github.com/repositories/1/pulls?state=open&per_page=1&page=2>; rel=\"next\", "
                             + "<https://api.github.com/repositories/1/pulls?state=open&per_page=1&page=2345>; rel=\"last\""),
                ])
                : (HttpStatusCode.OK, "[]", []))
            .On(HttpMethod.Get, $"/repos/{Repo}/branches", HttpStatusCode.OK, "[{\"name\":\"main\"}]");
        var (service, ctx) = NewService(api);
        await using var _ = ctx;

        (await service.CheckRepositoryAsync(Repo)).Should().Be(RepositoryCheckOutcome.Checked);

        await using var read = _db.NewContext();
        var check = await read.GitHubRepositoryFileChecks.AsNoTracking().SingleAsync();
        check.OpenPullRequestCount.Should().Be(2345, "no cap: the last page's number is the count");
        check.BranchCount.Should().Be(1, "a single page carries no Link header, so its body is the count");
        api.Calls.Where(c => c.Contains("/pulls?") && !c.Contains("head=")).Should().ContainSingle()
            .Which.Should().Contain("per_page=1");
        api.Calls.Where(c => c.Contains("/branches")).Should().ContainSingle()
            .Which.Should().Contain("per_page=1");
    }

    [Theory]
    [InlineData("<https://api.github.com/repositories/1/branches?per_page=1&page=2>; rel=\"next\", <https://api.github.com/repositories/1/branches?per_page=1&page=17>; rel=\"last\"", 17)]
    [InlineData("<https://api.github.com/repositories/1/pulls?page=3&state=open&per_page=1>; rel=\"last\"", 3)]
    [InlineData("<https://api.github.com/repositories/1/pulls?per_page=1&page=1>; rel=\"prev\", <https://api.github.com/repositories/1/pulls?per_page=1&page=1>; rel=\"first\"", null)]
    [InlineData("<https://api.github.com/repositories/1/pulls?per_page=1>; rel=\"last\"", null)]
    [InlineData("", null)]
    public void The_last_page_is_read_from_the_link_header(string header, int? expected)
    {
        GitHubAppClient.LastPage(header).Should().Be(expected);
    }

    /// <summary>The open pull request count, as against the search for the workbench's own branch.</summary>
    private static bool IsCount(HttpRequestMessage request) =>
        !(request.RequestUri?.Query.Contains("head=", StringComparison.Ordinal) ?? false);

    private async Task SeedFileCheckAsync(int pullRequestNumber, int? openPullRequests = null, int? branches = null)
    {
        await using var ctx = _db.NewContext();
        ctx.GitHubRepositoryFileChecks.Add(new GitHubRepositoryFileCheck
        {
            OrganizationId = TestDb.DefaultOrgId,
            Repository = Repo,
            MissingPaths = ["stale.txt"],
            PullRequestNumber = pullRequestNumber,
            PullRequestUrl = $"https://github.com/{Repo}/pull/{pullRequestNumber}",
            TemplateKey = string.Empty,
            CheckedAt = DateTime.UtcNow.AddDays(-1),
            OpenPullRequestCount = openPullRequests,
            BranchCount = branches,
        });
        await ctx.SaveChangesAsync();
    }

    // ── Fixtures ─────────────────────────────────────────────────────────

    private (RepositoryFilesService Service, AppDbContext Context) NewService(FakeGitHubApi api)
    {
        var (service, ctx, drift) = NewServiceWithDrift(api);
        drift.PauseAsync = (_, _) => Task.CompletedTask;
        return (service, ctx);
    }

    private (RepositoryFilesService Service, AppDbContext Context, DependencyDriftService Drift) NewServiceWithDrift(
        FakeGitHubApi api, TimeProvider? driftClock = null)
    {
        var ctx = _db.NewContext();
        var client = _db.NewGitHubAppClient(ctx, api);
        var access = _db.NewGitHubAccessService(ctx, client);
        var drift = _db.NewDependencyDriftService(ctx, client, access, clock: driftClock);
        var service = new RepositoryFilesService(
            ctx,
            client,
            _db.NewGitHubConnectionService(ctx, access),
            drift,
            new WorkspaceConfigService(ctx),
            _db.NewGenerationService(ctx),
            _db.OrgContext,
            TimeProvider.System,
            _deferred,
            NullLogger<RepositoryFilesService>.Instance)
        {
            ScanGate = _gate,
        };
        return (service, ctx, drift);
    }

    /// <summary>What the organisation expects in <see cref="Repo"/>, worked out the way a check does.</summary>
    private async Task<List<ExpectedRepositoryFile>> ExpectedAsync(string? codeWorkspace = null)
    {
        var (service, ctx) = NewService(RepositoryApi(codeWorkspace: codeWorkspace is null ? null : "{\"folders\":[]}"));
        await using var _ = ctx;
        return await service.ExpectedFilesAsync(
            "token", new GitHubRepositorySummary(Repo, OrgLogin, "payment-import", "main", true, null, $"https://github.com/{Repo}", $"https://github.com/{Repo}.git"), savedSettings: null, default);
    }

    /// <summary>
    /// The installation can read <see cref="Repo"/>, which holds the saved settings of a
    /// CRONUS workspace and nothing else: every other file answers 404.
    /// </summary>
    /// <param name="codeWorkspace">
    /// When set, the saved settings name <see cref="CodeWorkspace"/> as the workspace file
    /// and the repository holds it with this content.
    /// </param>
    private static FakeGitHubApi RepositoryApi(bool withSavedSettings = true, string? codeWorkspace = null)
    {
        var api = new FakeGitHubApi()
            .On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
                HttpStatusCode.Created, FakeGitHubApi.InstallationTokenJson())
            .On(HttpMethod.Get, "/installation/repositories", HttpStatusCode.OK,
                FakeGitHubApi.InstallationRepositoriesJson(Repo))
            .On(HttpMethod.Get, $"/repos/{Repo}", HttpStatusCode.OK, FakeGitHubApi.RepositoryJson(Repo))
            // What the installation is told about the person the automatic run rests on (#1990).
            .LinkedAccountCan("write", Repo)
            .On(HttpMethod.Get, $"/repos/{Repo}/contents/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{Repo}/pulls", HttpStatusCode.OK, "[]")
            .On(HttpMethod.Get, $"/repos/{Repo}/git/ref/", HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
        if (withSavedSettings)
        {
            api.On(HttpMethod.Get, $"/repos/{Repo}/contents/{WorkspaceConfigService.FileName}", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson(WorkspaceConfigService.FileName, SavedSettings(codeWorkspace is null ? null : CodeWorkspace)));
        }
        if (codeWorkspace is not null)
        {
            api.On(HttpMethod.Get, $"/repos/{Repo}/contents/{CodeWorkspace}", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson(CodeWorkspace, codeWorkspace));
        }
        return api;
    }

    /// <summary>
    /// A repository that holds every expected file as the organisation has it, except
    /// <paramref name="except"/>, and that the person can commit to.
    /// </summary>
    private static FakeGitHubApi WritableApi(IReadOnlyList<ExpectedRepositoryFile> expected, string? except)
    {
        var api = RepositoryApi();
        foreach (var file in expected.Where(f => f.Path != except))
        {
            api.On(HttpMethod.Get, $"/repos/{Repo}/contents/{file.Path}", HttpStatusCode.OK,
                FakeGitHubApi.FileContentsJson(file.Path, file.Content));
        }
        return api
            .On(HttpMethod.Get, $"/repos/{Repo}/git/ref/heads/{RepositoryFilesService.Branch}", HttpStatusCode.NotFound,
                "{\"message\":\"Not Found\"}")
            .On(HttpMethod.Get, $"/repos/{Repo}/git/ref/heads/main", HttpStatusCode.OK, "{\"object\":{\"sha\":\"main-head\"}}")
            .On(HttpMethod.Get, $"/repos/{Repo}/git/commits/", HttpStatusCode.OK, "{\"sha\":\"main-head\",\"tree\":{\"sha\":\"base-tree\"}}")
            .On(HttpMethod.Post, $"/repos/{Repo}/git/blobs", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new-blob"))
            .On(HttpMethod.Post, $"/repos/{Repo}/git/trees", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new-tree"))
            .On(HttpMethod.Post, $"/repos/{Repo}/git/commits", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new-commit"))
            .On(HttpMethod.Post, $"/repos/{Repo}/git/refs", HttpStatusCode.Created, FakeGitHubApi.ShaJson("new-ref"))
            .On(HttpMethod.Post, $"/repos/{Repo}/pulls", HttpStatusCode.Created,
                $"{{\"number\":31,\"html_url\":\"https://github.com/{Repo}/pull/31\"}}");
    }

    private static string SavedSettings(string? codeWorkspaceFileName = null) =>
        new WorkspaceConfigService(null!).BuildWorkspace(
            Plan(),
            [new WorkspaceExtensionIdentity(
                WorkspaceExtensionIdentity.CoreKind, null, Guid.NewGuid(), "CRO Core", "Core", "CRONUS", 50000, 50999)],
            codeWorkspaceFileName);

    private static ProjectPlan Plan() =>
        PlanBuilder.WorkspacePlan(workspaceName: "CRONUS Customer", shortName: "CRO", extensionPrefix: "CRO");

    /// <summary>The <c>.code-workspace</c> file a new workspace off the test template gets.</summary>
    private async Task<System.Text.Json.Nodes.JsonObject> GeneratedCodeWorkspaceAsync()
    {
        await using var ctx = _db.NewContext();
        var archive = await _db.NewGenerationService(ctx).GenerateWorkspaceAsync(
            Plan() with { SelectedExtensionPaths = [], SelectedModuleKeys = [], IncludeExamples = false }, default);
        await using var stream = archive.Stream;
        stream.Position = 0;
        using var zip = new System.IO.Compression.ZipArchive(stream);
        var entry = zip.Entries.Single(e => e.FullName.EndsWith(".code-workspace", StringComparison.Ordinal));
        using var reader = new StreamReader(entry.Open());
        return System.Text.Json.Nodes.JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
    }

    private async Task SeedSolutionAsync(ProjectVisibility visibility = ProjectVisibility.Public, bool autoWorkspaceFiles = false)
    {
        await using var ctx = _db.NewContext();
        var now = DateTime.UtcNow;
        ctx.OeProjects.Add(new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "CRONUS A/S payments",
            DefaultArtifactCountry = "dk",
            Visibility = visibility,
            AutoWorkspaceFilesPullRequests = autoWorkspaceFiles,
            AutoUpdatePullRequestsByUserId = autoWorkspaceFiles ? UserId : null,
            CreatedByUserId = visibility == ProjectVisibility.Private ? null : UserId,
            CreatedAt = now,
            UpdatedAt = now,
            Repositories =
            [
                new OeProjectRepository
                {
                    OrganizationId = TestDb.DefaultOrgId,
                    Provider = RepositoryProvider.GitHub,
                    Url = $"https://github.com/{Repo}",
                    DisplayName = "payment-import",
                    AccessConfirmedAt = now,
                },
            ],
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>Deployment configured, organisation connected, user linked, a template and a standard.</summary>
    private async Task ReadyAsync()
    {
        await _db.NewSystemSettingsService(_db.NewContext()).SaveGitHubAppAsync(new GitHubAppInput(
            AppId: "123456", AppSlug: "al-workbench", ClientId: "Iv1.cronus",
            ClientSecret: "s3cr3t", ClearClientSecret: false,
            PrivateKeyPem: TestKeys.GitHubAppPem, ClearPrivateKey: false));

        await using (var ctx = _db.NewContext())
        {
            ctx.OrganizationSettings.Add(new OrganizationSettings
            {
                OrganizationId = TestDb.DefaultOrgId,
                GitHubInstallationId = InstallationId,
                GitHubOrgLogin = OrgLogin,
                GitHubConnectedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            ctx.GitHubRepositoryStandardFiles.Add(new GitHubRepositoryStandardFile
            {
                OrganizationId = TestDb.DefaultOrgId,
                Path = StandardPath,
                Content = StandardContent,
                UpdatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();

            var template = TemplateBuilder.Default();
            ctx.RuntimeTemplates.Add(template);
            await ctx.SaveChangesAsync();
            var fileIds = await ctx.OrganizationFiles.OrderBy(f => f.Ordering).Select(f => f.Id).ToListAsync();
            for (var i = 0; i < fileIds.Count; i++)
            {
                ctx.RuntimeTemplateIncludedFiles.Add(new RuntimeTemplateIncludedFile
                {
                    OrganizationId = TestDb.DefaultOrgId,
                    RuntimeTemplateId = template.Id,
                    OrganizationFileId = fileIds[i],
                    Ordering = i,
                });
            }
            await ctx.SaveChangesAsync();
        }

        var link = new FakeGitHubApi()
            .On(HttpMethod.Post, "login/oauth/access_token", HttpStatusCode.OK, FakeGitHubApi.TokenJson())
            .On(HttpMethod.Get, "/user", HttpStatusCode.OK, FakeGitHubApi.UserJson());
        await using var linkCtx = _db.NewContext();
        await _db.NewGitHubAccessService(linkCtx, _db.NewGitHubAppClient(linkCtx, link)).LinkAsync("the-code");
    }
}
