using System.Net;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Account;
using ALDevToolbox.Services.Migration;
using ALDevToolbox.Services.Templates;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Bunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Migration;

/// <summary>
/// The Migrate repositories service (#1699): it lists a project with the
/// Admin's own Azure DevOps token, queues a preview only of repositories Azure
/// DevOps itself lists for that project, keeps one preview per person, and shows
/// a preview only to the person who started it.
/// </summary>
public sealed class RepositoryMigrationServiceTests : IDisposable
{
    private const string Project = "https://dev.azure.com/cronus/Sales";

    private const string Listing = """
        { "value": [
            { "id": "r1", "name": "cronus-base", "defaultBranch": "refs/heads/main", "size": 10 },
            { "id": "r2", "name": "cronus-payroll", "defaultBranch": "refs/heads/main", "size": 20 }
        ] }
        """;

    private static readonly MigrationTargetInput Cronus = new(MigrationTestServices.TemplateKey, "CRONUS A/S");

    private readonly TestDb _db = new();
    private readonly RepositoryMigrationQueue _queue = new(TimeProvider.System);

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Without_a_token_the_listing_says_where_to_add_one()
    {
        await SeedUserAsync();
        var handler = new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing);

        var act = () => NewService(_db.NewContext(), handler).ListRepositoriesAsync(Project);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.ProjectField].Should().Contain("Account → Repository access");
        handler.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://github.com/cronus/sales")]
    public async Task An_address_that_is_not_a_project_is_refused_under_the_field(string address)
    {
        await SeedUserWithTokenAsync();

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .ListRepositoriesAsync(address);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey(RepositoryMigrationService.ProjectField);
    }

    [Fact]
    public async Task Lists_the_project_with_the_persons_own_token()
    {
        await SeedUserWithTokenAsync("my-ado-pat");
        var handler = new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing);

        var listing = await NewService(_db.NewContext(), handler).ListRepositoriesAsync(Project + "/_git/cronus-base");

        listing.Project.Should().Be(new AzureDevOpsProject("cronus", "Sales"));
        listing.Repositories.Select(r => r.Name).Should().Equal("cronus-base", "cronus-payroll");
        System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(handler.Request!.Headers.Authorization!.Parameter!))
            .Should().Be(":my-ado-pat");
    }

    [Fact]
    public async Task Azure_DevOps_refusing_is_shown_under_the_project_field()
    {
        await SeedUserWithTokenAsync();

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.Unauthorized, ""))
            .ListRepositoriesAsync(Project);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.ProjectField].Should().Contain("refused your token");
    }

    [Fact]
    public async Task Starting_a_preview_queues_the_listed_repositories_for_the_person()
    {
        var userId = await SeedUserWithTokenAsync();

        var preview = await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r2"], Cronus);

        preview.Status.Should().Be(MigrationPreviewStatus.Waiting);
        preview.OrganizationId.Should().Be(TestDb.DefaultOrgId);
        preview.UserId.Should().Be(userId);
        preview.ProjectName.Should().Be("cronus/Sales");
        preview.Repositories.Select(r => (r.Name, r.Status)).Should().Equal(("cronus-payroll", MigrationRepositoryStatus.Waiting));

        _queue.Reader.TryRead(out var job).Should().BeTrue();
        job!.Id.Should().Be(preview.Id);
        job.Identity.UserId.Should().Be(userId);
        job.Repositories.Single().CloneUrl.Should().Be("https://dev.azure.com/cronus/Sales/_git/cronus-payroll");
    }

    [Fact]
    public async Task Folder_names_given_on_the_preview_go_to_the_run_trimmed_and_blank_ones_dropped()
    {
        await SeedUserWithTokenAsync();
        var target = Cronus with
        {
            FolderNames = new Dictionary<string, string> { ["cronus-payroll"] = "  Core ", ["cronus-base/App"] = " " },
        };

        var preview = await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r2"], target);

        preview.FolderNames.Should().BeEquivalentTo(new Dictionary<string, string> { ["cronus-payroll"] = "Core" });
        _queue.Reader.TryRead(out var job).Should().BeTrue();
        job!.Target.FolderNames.Should().BeEquivalentTo(new Dictionary<string, string> { ["cronus-payroll"] = "Core" });
    }

    [Theory]
    [InlineData("Sales/Core")]
    [InlineData(".github")]
    [InlineData("Core.")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("Core:1")]
    [InlineData("Core\u0663")] // an Arabic-Indic digit
    public async Task A_folder_name_that_is_not_one_plain_folder_is_refused_under_the_folder_field(string folder)
    {
        await SeedUserWithTokenAsync();
        var target = Cronus with { FolderNames = new Dictionary<string, string> { ["cronus-payroll"] = folder } };

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r2"], target);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey(RepositoryMigrationService.FolderField);
    }

    [Fact]
    public async Task A_folder_name_longer_than_the_limit_is_refused()
    {
        await SeedUserWithTokenAsync();
        var target = Cronus with
        {
            FolderNames = new Dictionary<string, string> { ["cronus-payroll"] = new string('a', RepositoryMigrationService.MaxFolderLength + 1) },
        };

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r2"], target);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.FolderField].Should().Contain(RepositoryMigrationService.MaxFolderLength.ToString());
    }

    [Fact]
    public async Task No_repository_chosen_is_refused()
    {
        await SeedUserWithTokenAsync();

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, [], Cronus);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.RepositoriesField].Should().Contain("at least one");
    }

    [Fact]
    public async Task A_repository_that_is_not_in_the_project_is_refused()
    {
        await SeedUserWithTokenAsync();

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1", "somewhere-else"], Cronus);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.RepositoriesField].Should().Contain("no longer in this project");
        _queue.Reader.TryRead(out _).Should().BeFalse("nothing is queued");
    }

    [Fact]
    public async Task One_preview_per_person_at_a_time()
    {
        await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var first = await svc.StartPreviewAsync(Project, ["r1"], Cronus);

        var act = () => svc.StartPreviewAsync(Project, ["r2"], Cronus);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.RepositoriesField].Should().Contain("still running");

        _queue.MarkDone(first.Id, new MigrationSourceAnalysis([], []));
        (await svc.StartPreviewAsync(Project, ["r2"], Cronus)).Id.Should().NotBe(first.Id, "a finished preview no longer holds the slot");
    }

    [Fact]
    public async Task A_preview_is_only_shown_to_the_person_who_started_it()
    {
        var owner = await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var preview = await svc.StartPreviewAsync(Project, ["r1"], Cronus);

        svc.GetPreview(preview.Id).Should().NotBeNull();

        _db.OrgContext.CurrentUserId = await SeedUserAsync();
        svc.GetPreview(preview.Id).Should().BeNull("a colleague in the same organisation does not see it");

        _db.OrgContext.CurrentUserId = owner;
        _db.OrgContext.CurrentOrganizationId = TestDb.OtherOrgId;
        svc.GetPreview(preview.Id).Should().BeNull("nor does the same id in another organisation");
    }

    [Fact]
    public async Task A_deleted_template_is_refused_under_the_template_field()
    {
        await SeedUserWithTokenAsync();
        await using (var ctx = _db.NewContext())
        {
            var template = await ctx.RuntimeTemplates.SingleAsync(t => t.Key == MigrationTestServices.TemplateKey);
            template.DeletedAt = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        }

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], Cronus);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.TemplateField].Should().Contain("no longer exists");
    }

    [Fact]
    public async Task A_preview_that_is_not_ready_cannot_be_migrated()
    {
        await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var preview = await svc.StartPreviewAsync(Project, ["r1"], Cronus);
        _queue.Reader.TryRead(out _);

        var running = () => svc.StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as"));
        (await running.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.RepositoryField].Should().Contain("Preview again");

        _queue.MarkDone(preview.Id, new MigrationSourceAnalysis([], []));
        var empty = () => svc.StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as"));
        (await empty.Should().ThrowAsync<PlanValidationException>()).Which.Errors
            .Should().ContainKey(RepositoryMigrationService.RepositoryField, "a preview that found nothing to move is not ready");
        _queue.Reader.TryRead(out _).Should().BeFalse("nothing is queued");
    }

    [Fact]
    public async Task A_repository_renamed_in_azure_devops_since_the_preview_is_refused()
    {
        await SeedUserWithTokenAsync();
        var preview = await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], Cronus);
        _queue.Reader.TryRead(out _);
        MarkReady(preview.Id);

        var renamed = Listing.Replace("\"cronus-base\"", "\"cronus-core\"");
        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, renamed))
            .StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as"));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.RepositoryField].Should().Contain("cronus-core was renamed").And.Contain("Preview again");
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_ready_preview_is_refused_on_the_request_while_github_is_not_set_up()
    {
        await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var preview = await svc.StartPreviewAsync(Project, ["r1"], Cronus);
        _queue.Reader.TryRead(out _);
        MarkReady(preview.Id);

        var act = () => svc.StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as"));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.RepositoryField].Should().Contain("GitHub is not set up");
        _queue.Reader.TryRead(out _).Should().BeFalse("nothing is queued before GitHub could take it");
    }

    [Fact]
    public async Task Turning_on_the_lock_asks_azure_devops_up_front_whether_the_person_may_lock()
    {
        await SeedUserWithTokenAsync();
        var allowed = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps();
        var svc = NewService(_db.NewContext(), allowed);
        var preview = await svc.StartPreviewAsync(Project, ["r1"], Cronus);
        _queue.Reader.TryRead(out _);

        (await svc.CheckLockAsync(preview.Id, rename: true)).Should().BeNull();
        allowed.Writes.Should().BeEmpty("a check changes nothing");

        var refused = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps { ManagePermissions = [false] };
        (await NewService(_db.NewContext(), refused).CheckLockAsync(preview.Id, rename: false))
            .Should().Contain("Manage permissions").And.Contain("cronus-base");
        (await svc.CheckLockAsync(Guid.NewGuid(), rename: false)).Should().Contain("Preview again");
    }

    [Fact]
    public async Task The_lock_check_counts_only_the_repositories_the_run_would_lock()
    {
        await SeedUserWithTokenAsync();
        var ado = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps();
        var svc = NewService(_db.NewContext(), ado);
        var preview = await svc.StartPreviewAsync(Project, ["r1", "r2"], Cronus);
        _queue.Reader.TryRead(out _);
        MarkReadyWithCompanion(preview.Id);

        (await svc.CheckLockAsync(preview.Id, rename: false)).Should().BeNull();
        ado.Requests.Where(r => r.Path.EndsWith("/permissionevaluationbatch")).Should()
            .OnlyContain(r => r.Body!.Contains("/r1") && !r.Body.Contains("/r2"), "cronus-payroll stays put unless it gets its own repository");

        ado.Requests.Clear();
        (await svc.CheckLockAsync(preview.Id, rename: false, companionIds: ["r2"])).Should().BeNull();
        ado.Requests.Where(r => r.Path.EndsWith("/permissionevaluationbatch")).Should().Contain(r => r.Body!.Contains("/r2"));
    }

    [Fact]
    public async Task Step_5_says_why_locking_cannot_happen_and_keeps_create_disabled_until_it_is_turned_off()
    {
        await SeedUserWithTokenAsync();
        var ado = new AzureDevOpsRepositoryLockerTests.FakeAzureDevOps { ManagePermissions = [false] };
        var svc = NewService(_db.NewContext(), ado);
        var preview = await svc.StartPreviewAsync(Project, ["r1"], Cronus);
        _queue.Reader.TryRead(out _);

        using var bunit = new Bunit.BunitContext();
        bunit.Services.AddSingleton(svc);
        bunit.Services.AddSingleton(new ALDevToolbox.Services.IconCatalog(NullLogger<ALDevToolbox.Services.IconCatalog>.Instance));
        bunit.Services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        var step = bunit.Render<ALDevToolbox.Components.Pages.Admin.Administration.MigrationCreateStep>(p => p
            .Add(c => c.Preview, preview)
            .Add(c => c.GitHub, new MigrationGitHubReadiness("cronus-dk", null)));
        AngleSharp.Dom.IElement Create() => step.FindAll("button.btn--primary").Single();
        Create().HasAttribute("disabled").Should().BeFalse("locking is off by default");
        step.Markup.Should().NotContain("rename them");

        AngleSharp.Dom.IElement LockSwitch() =>
            step.FindAll("label.switch").Single(l => l.TextContent.Contains("Lock the Azure DevOps")).QuerySelector("input")!;
        LockSwitch().Change(true);

        // The check runs off the event: wait for the render that finishes it, not just the first one.
        step.WaitForAssertion(() =>
        {
            step.Markup.Should().Contain("Manage permissions").And.Contain("cronus-base").And.NotContain("Checking your access");
            Create().HasAttribute("disabled").Should().BeTrue("a lock that would fail is said before anything is created");
        });
        step.Markup.Should().Contain("Also rename them, e.g. cronus-base to cronus-base-ARCHIVED");

        LockSwitch().Change(false);
        step.WaitForAssertion(() => Create().HasAttribute("disabled").Should().BeFalse());
        ado.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_uses_the_template_as_previewed_even_after_the_template_is_deleted()
    {
        await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var preview = await svc.StartPreviewAsync(Project, ["r1"], Cronus);
        _queue.Reader.TryRead(out _);
        MarkReady(preview.Id);
        await using (var ctx = _db.NewContext())
        {
            var template = await ctx.RuntimeTemplates.SingleAsync(t => t.Key == MigrationTestServices.TemplateKey);
            template.DeletedAt = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        }

        var act = () => svc.StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as"));

        // Past the template: the next refusal is GitHub's, not "that template no longer exists".
        var errors = (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors;
        errors.Should().NotContainKey(RepositoryMigrationService.TemplateField);
        errors[RepositoryMigrationService.RepositoryField].Should().Contain("GitHub is not set up");
    }

    [Fact]
    public async Task A_companion_repository_named_like_another_in_the_run_is_refused_before_anything_starts()
    {
        await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var preview = await svc.StartPreviewAsync(Project, ["r1", "r2"], Cronus);
        _queue.Reader.TryRead(out _);
        MarkReadyWithCompanion(preview.Id);

        var act = () => svc.StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as",
            Companions: [new MigrationCompanionRequest("r2", "Cronus-AS")]));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.CompanionField("r2")].Should().Contain("already has that name");
        _queue.Reader.TryRead(out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a name")]
    public async Task A_companion_repository_needs_a_name_github_accepts(string name)
    {
        await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var preview = await svc.StartPreviewAsync(Project, ["r1", "r2"], Cronus);
        _queue.Reader.TryRead(out _);
        MarkReadyWithCompanion(preview.Id);

        var act = () => svc.StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as",
            Companions: [new MigrationCompanionRequest("r2", name)]));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey(RepositoryMigrationService.CompanionField("r2"));
    }

    [Fact]
    public async Task Only_a_repository_without_extensions_can_be_moved_on_its_own()
    {
        await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var preview = await svc.StartPreviewAsync(Project, ["r1", "r2"], Cronus);
        _queue.Reader.TryRead(out _);
        MarkReadyWithCompanion(preview.Id);

        // r1 holds the extension: asking for it on its own is ignored, even with a name that would clash.
        var act = () => svc.StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as",
            Companions: [new MigrationCompanionRequest("r1", "cronus-as")]));

        var errors = (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors;
        errors.Should().NotContainKey(RepositoryMigrationService.CompanionField("r1"));
        errors[RepositoryMigrationService.RepositoryField].Should().Contain("GitHub is not set up");
    }

    [Fact]
    public async Task A_ready_preview_without_its_target_is_refused_rather_than_read_again()
    {
        await SeedUserWithTokenAsync();
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));
        var preview = await svc.StartPreviewAsync(Project, ["r1"], Cronus);
        _queue.Reader.TryRead(out _);
        _queue.MarkDone(preview.Id, ReadyAnalysis, ReadyWorkspace);

        var act = () => svc.StartMigrationAsync(preview.Id, new MigrationCreateInput("cronus-as"));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors[RepositoryMigrationService.RepositoryField].Should().Contain("Preview again");
    }

    [Fact]
    public async Task The_history_searches_customer_project_and_repository_and_counts_every_match()
    {
        await using (var ctx = _db.NewContext())
        {
            var rows = new[]
            {
                ("CRONUS A/S", "cronus/Sales", (string?)null, 4),
                ("CRONUS Sverige", "cronus/Sverige", "cronus-dk/cronus-se", 3),
                ("Fabrikam", "fabrikam/Main", "cronus-dk/fabrikam", 2),
                ("Contoso_100", "contoso/Main", null, 1),
                ("Contoso 1000", "contoso/Main", null, 0),
            };
            foreach (var (customer, project, repository, daysAgo) in rows)
            {
                ctx.RepositoryMigrations.Add(new RepositoryMigration
                {
                    OrganizationId = TestDb.DefaultOrgId,
                    CreatedAt = DateTime.UtcNow.AddDays(-daysAgo),
                    SourceProject = project,
                    SourceProjectUrl = "https://dev.azure.com/" + project,
                    CustomerName = customer,
                    TemplateKey = MigrationTestServices.TemplateKey,
                    RepositoryFullName = repository,
                    Succeeded = repository is not null,
                });
            }
            await ctx.SaveChangesAsync();
        }
        var svc = NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing));

        (await svc.ListHistoryAsync("cronus")).Rows.Select(r => r.CustomerName)
            .Should().Equal(["Fabrikam", "CRONUS Sverige", "CRONUS A/S"], "the repository name matches too");
        (await svc.ListHistoryAsync("SVERIGE")).Rows.Should().ContainSingle();
        (await svc.ListHistoryAsync("contoso_")).Rows.Select(r => r.CustomerName)
            .Should().Equal(["Contoso_100"], "an underscore is a character, not a wildcard");

        var first = await svc.ListHistoryAsync(null, take: 2);
        first.Rows.Should().HaveCount(2);
        first.Total.Should().Be(5, "Show more needs to know how many there are");
    }

    [Fact]
    public async Task The_history_carries_what_migrate_again_fills_in()
    {
        await using (var ctx = _db.NewContext())
        {
            ctx.RepositoryMigrations.Add(new RepositoryMigration
            {
                OrganizationId = TestDb.DefaultOrgId,
                CreatedAt = DateTime.UtcNow,
                SourceProject = "cronus/Sales",
                SourceProjectUrl = Project,
                SourceRepositoryIds = "r1\nr2",
                CustomerName = "CRONUS A/S",
                ShortName = "CRO",
                TemplateKey = MigrationTestServices.TemplateKey,
                AddTemplateExtensions = true,
                Succeeded = false,
                Message = "main has changed",
            });
            await ctx.SaveChangesAsync();
        }

        var row = (await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .ListHistoryAsync()).Rows.Single();

        row.SourceRepositoryIds.Should().Equal("r1", "r2");
        row.ShortName.Should().Be("CRO");
        row.TemplateKey.Should().Be(MigrationTestServices.TemplateKey);
        row.AddTemplateExtensions.Should().BeTrue();
    }

    private static readonly MigrationSourceAnalysis ReadyAnalysis =
        new([new MigrationExtension("cronus-base", "", "cronus-base", "id", "CRONUS Base", "CRONUS", "1.0.0.0")], []);

    private static readonly MigrationWorkspace ReadyWorkspace = new("Test Runtime", [], [], [], [], [], 3);

    /// <summary>As <see cref="MarkReady"/>, with cronus-payroll (r2) holding no extension.</summary>
    private void MarkReadyWithCompanion(Guid previewId) =>
        _queue.MarkDone(previewId, ReadyAnalysis with { Companions = ["cronus-payroll"] }, ReadyWorkspace, MigrationTestServices.Target(),
            [new MigrationCompanion("r2", "cronus-payroll", 4, [])]);

    /// <summary>A preview that read one extension cleanly, with the target it laid out.</summary>
    private void MarkReady(Guid previewId) =>
        _queue.MarkDone(previewId, ReadyAnalysis, ReadyWorkspace, MigrationTestServices.Target());

    [Fact]
    public async Task The_history_is_the_organisations_own_newest_first()
    {
        await using (var ctx = _db.NewContext())
        {
            foreach (var (org, customer, daysAgo) in new[] { (TestDb.DefaultOrgId, "CRONUS A/S", 2), (TestDb.DefaultOrgId, "CRONUS Sverige", 1), (TestDb.OtherOrgId, "Elsewhere", 0) })
            {
                ctx.RepositoryMigrations.Add(new RepositoryMigration
                {
                    OrganizationId = org,
                    CreatedAt = DateTime.UtcNow.AddDays(-daysAgo),
                    SourceProject = "cronus/Sales",
                    SourceProjectUrl = Project,
                    CustomerName = customer,
                    TemplateKey = MigrationTestServices.TemplateKey,
                    Succeeded = true,
                });
            }
            await ctx.SaveChangesAsync();
        }

        var page = await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing)).ListHistoryAsync();

        page.Rows.Select(r => r.CustomerName).Should().Equal("CRONUS Sverige", "CRONUS A/S");
        page.Total.Should().Be(2);
    }

    [Fact]
    public async Task The_job_carries_a_plan_for_the_template_and_customer_without_examples()
    {
        await SeedUserWithTokenAsync();

        var preview = await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], new MigrationTargetInput(MigrationTestServices.TemplateKey, "  CRONUS A/S ", "CRO"));

        preview.CustomerName.Should().Be("CRONUS A/S");
        preview.TemplateName.Should().Be("Test Runtime");
        _queue.Reader.TryRead(out var job).Should().BeTrue();
        job!.Target.Plan.Should().BeEquivalentTo(new
        {
            TemplateKey = MigrationTestServices.TemplateKey,
            WorkspaceName = "CRONUS A/S",
            ShortName = "CRO",
            IncludeExamples = false,
            CoreIdRangeFrom = 90000,
            CoreIdRangeTo = 90999,
        }, o => o.ExcludingMissingMembers());
        job.Target.Plan.SelectedModuleKeys.Should().BeEmpty("the template's own extensions are left out unless asked for");
        job.Target.AddTemplateExtensions.Should().BeFalse();
    }

    [Fact]
    public async Task A_shared_extension_target_carries_a_new_extension_plan_and_nothing_customer_specific()
    {
        await SeedUserWithTokenAsync();

        await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], new MigrationTargetInput(MigrationTestServices.TemplateKey, " SharePoint Site Connector ", "SPS",
                AddTemplateExtensions: true, FolderNames: new Dictionary<string, string> { ["cronus-base"] = "Renamed" }, SharedExtension: true));

        _queue.Reader.TryRead(out var job).Should().BeTrue();
        job!.Target.IsSharedExtension.Should().BeTrue();
        job.Target.CustomerName.Should().Be("SharePoint Site Connector");
        job.Target.ExtensionPlan!.ExtensionName.Should().Be("SharePoint Site Connector");
        job.Target.ExtensionPlan.IncludeExamples.Should().BeFalse();
        job.Target.AddTemplateExtensions.Should().BeFalse("a shared extension moves on its own");
        job.Target.FolderNames.Should().BeEmpty("it sits at the repository's root");
        job.Target.Plan.ShortName.Should().BeEmpty();
        job.Target.ProductionVersion.Should().BeNull("a shared extension runs on many customers' environments");
    }

    [Fact]
    public async Task A_shared_extension_name_with_punctuation_is_accepted_and_a_long_one_is_refused_in_its_own_words()
    {
        await SeedUserWithTokenAsync();

        await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], new MigrationTargetInput(MigrationTestServices.TemplateKey, "SharePoint-Connector 2.0", SharedExtension: true));
        _queue.Reader.TryRead(out var job).Should().BeTrue();
        job!.Target.CustomerName.Should().Be("SharePoint-Connector 2.0");
        job.Target.ExtensionPlan!.ExtensionName.Should().Be("SharePoint Connector 2 0", "only the scaffold's name has to suit New Extension");

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], new MigrationTargetInput(MigrationTestServices.TemplateKey, new string('S', 101), SharedExtension: true));
        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors[RepositoryMigrationService.CustomerField]
            .Should().Contain("at most 100").And.NotContain("customer");
    }

    [Fact]
    public async Task A_shared_extension_without_a_name_asks_for_the_extensions_name()
    {
        await SeedUserWithTokenAsync();

        var act = () => NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], new MigrationTargetInput(MigrationTestServices.TemplateKey, " ", SharedExtension: true));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors[RepositoryMigrationService.CustomerField]
            .Should().Contain("shared extension's name");
    }

    [Fact]
    public async Task The_target_carries_the_lowest_production_version_of_the_customers_existing_solution()
    {
        await SeedUserWithTokenAsync();
        await using (var ctx = _db.NewContext())
        {
            var now = DateTime.UtcNow;
            var project = new OeProject
            {
                OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS A/S", Visibility = ProjectVisibility.Public,
                DefaultArtifactCountry = "dk", CreatedAt = now, UpdatedAt = now,
                BcTenantId = Guid.Parse("8d898474-514a-4f1f-8d40-44edb7dbc846"),
            };
            ctx.OeProjects.Add(project);
            await ctx.SaveChangesAsync();
            OeProjectEnvironment Env(string name, string type, string version, DateTime? missing = null) => new()
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = name, Type = type,
                Version = version, FetchedAt = now, MissingSince = missing,
            };
            ctx.OeProjectEnvironments.AddRange(
                Env("Production", "Production", "27.2.41000.0"),
                Env("ProductionSE", "Production", "26.5.39000.0"),
                Env("Sandbox", "Sandbox", "25.0.1.0"),
                Env("Gone", "Production", "24.0.1.0", missing: now));
            await ctx.SaveChangesAsync();
        }

        await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], Cronus);

        _queue.Reader.TryRead(out var job).Should().BeTrue();
        job!.Target.ProductionVersion.Should().Be("26.5.39000.0", "every app has to install on each production environment");
        job.Target.Plan.TenantId.Should().Be("8d898474-514a-4f1f-8d40-44edb7dbc846", "the launch configurations point at the customer's tenant");
    }

    [Fact]
    public async Task A_new_customer_has_no_production_version_so_the_sources_versions_stay()
    {
        await SeedUserWithTokenAsync();

        await NewService(_db.NewContext(), new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing))
            .StartPreviewAsync(Project, ["r1"], Cronus);

        _queue.Reader.TryRead(out var job).Should().BeTrue();
        job!.Target.ProductionVersion.Should().BeNull();
        job.Target.Plan.TenantId.Should().BeEmpty("a made-up tenant would point the launch configurations at nobody's environments");
    }

    [Theory]
    [InlineData("", "CRONUS A/S", RepositoryMigrationService.TemplateField)]
    [InlineData("no-such-template", "CRONUS A/S", RepositoryMigrationService.TemplateField)]
    [InlineData(MigrationTestServices.TemplateKey, "  ", RepositoryMigrationService.CustomerField)]
    public async Task A_missing_template_or_customer_is_refused_under_its_field(string template, string customer, string field)
    {
        await SeedUserWithTokenAsync();
        var handler = new AzureDevOpsClientTests.StubHandler(HttpStatusCode.OK, Listing);

        var act = () => NewService(_db.NewContext(), handler)
            .StartPreviewAsync(Project, ["r1"], new MigrationTargetInput(template, customer));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey(field);
        _queue.Reader.TryRead(out _).Should().BeFalse("nothing is queued");
    }

    private RepositoryMigrationService NewService(AppDbContext ctx, HttpMessageHandler handler) => new(
        AzureDevOpsClientTests.NewClient(handler),
        NewTokens(ctx),
        _queue,
        _db.OrgContext,
        new TemplateService(ctx, NullLogger<TemplateService>.Instance, _db.OrgContext, new FolderTreeHydrator(ctx), _db.NewQuotaGuard(ctx)),
        new ApplicationVersionService(ctx, NullLogger<ApplicationVersionService>.Instance, _db.OrgContext),
        _db.NewGenerationService(ctx),
        _db.NewRepositoryMigrationPublisher(ctx),
        _db.NewAzureDevOpsRepositoryLocker(ctx, handler),
        ctx,
        NullLogger<RepositoryMigrationService>.Instance);

    private UserRepositoryTokenService NewTokens(AppDbContext ctx) =>
        new(ctx, _db.OrgContext, NullLogger<UserRepositoryTokenService>.Instance, _db.DataProtectionProvider);

    private async Task<int> SeedUserAsync()
    {
        await using var ctx = _db.NewContext();
        var user = new User
        {
            OrganizationId = TestDb.DefaultOrgId,
            Email = $"u{Guid.NewGuid():N}@example.test",
            PasswordHash = "x",
            DisplayName = "Admin",
            Role = UserRole.Admin,
            CreatedAt = DateTime.UtcNow,
        };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        _db.OrgContext.CurrentUserId = user.Id;
        return user.Id;
    }

    private async Task<int> SeedUserWithTokenAsync(string token = "ado-pat")
    {
        await MigrationTestServices.SeedTemplateAsync(_db);
        var id = await SeedUserAsync();
        await using var ctx = _db.NewContext();
        await NewTokens(ctx).SaveTokenAsync(RepositoryProvider.AzureDevOps, token, clear: false);
        return id;
    }
}
