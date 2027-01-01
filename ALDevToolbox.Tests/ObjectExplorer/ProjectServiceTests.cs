using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Tests.GitHub;
using System.Net;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// CRUD + validation contract for <see cref="ProjectService"/>: a project and
/// its repositories round-trip, validation rejects blank names, duplicate names,
/// and provider/URL mismatches with field-keyed errors, update replaces the repo
/// set, soft-delete hides the row, the creator is stamped as owner, and the org
/// query filter keeps projects from other orgs invisible.
/// </summary>
public sealed class ProjectServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    /// <summary>The acting user — seeded so the owner FK holds and the creator owns what they create.</summary>
    private const int OwnerUserId = 9100;

    public ProjectServiceTests()
    {
        // Run the tests as a real, signed-in user so CreateProjectAsync stamps a
        // valid owner and the owner-or-admin gate on update/delete is satisfied.
        using var ctx = _db.NewContext();
        ctx.Users.Add(new User
        {
            Id = OwnerUserId,
            OrganizationId = TestDb.DefaultOrgId,
            Email = "owner@example.com",
            PasswordHash = "x",
            DisplayName = "Owner",
            Role = UserRole.Editor,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        });
        ctx.SaveChanges();
        _db.OrgContext.CurrentUserId = OwnerUserId;
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Shared discovery queue so a test can assert that a repo change warmed the cache (enqueued a discovery).</summary>
    private readonly ProjectDiscoveryQueue _discoveryQueue = new();

    /// <summary>A <see cref="ProjectService"/> wired with the shared org context, its access gate, and the discovery surface.</summary>
    private ProjectService Svc(ALDevToolbox.Data.AppDbContext ctx)
    {
        var access = new ProjectAccess(ctx, _db.OrgContext);
        var discovery = new ProjectDiscoveryService(
            ctx, _db.OrgContext, access, _discoveryQueue, NullLogger<ProjectDiscoveryService>.Instance);
        var gitHubAccess = _db.NewGitHubAccessService(ctx, _db.NewGitHubAppClient(ctx, _gitHub));
        return new ProjectService(ctx, _db.OrgContext, access, discovery, gitHubAccess, _db.NewRepositoryReadProbe(ctx, gitHubAccess, _gitRemote), _db.NewQuotaGuard(ctx), NullLogger<ProjectService>.Instance);
    }

    /// <summary>What GitHub answers. Nothing is registered until a test says so.</summary>
    private readonly FakeGitHubApi _gitHub = new();

    /// <summary>What git answers when a repository outside the connected GitHub organisation is checked. Readable until a test says not.</summary>
    private readonly FakeGitRemote _gitRemote = new();

    private static ProjectInput NewInput(
        string name = "Acme",
        string? country = "dk",
        string? shortName = null,
        params ProjectRepositoryInput[] repos)
        => new(name, shortName, country, repos.Length == 0
            ? new[] { new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/acme/core", "Core") }
            : repos);

    // ── Shared extensions (#1870) ───────────────────────────────────────

    [Fact]
    public async Task A_new_solution_is_a_customer_unless_created_as_a_shared_extension()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var customer = await svc.CreateProjectAsync(NewInput("CRONUS A/S"));
        var shared = await svc.CreateProjectAsync(NewInput("SharePoint Site Connector",
                repos: new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/acme/sharepoint", "SharePoint"))
            with { Kind = ProjectKind.SharedExtension, HostingType = ProjectHostingType.CustomerHardware });

        await using var read = _db.NewContext();
        (await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == customer)).Kind.Should().Be(ProjectKind.Customer);
        var saved = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == shared);
        saved.Kind.Should().Be(ProjectKind.SharedExtension);
        saved.HostingType.Should().BeNull("a shared extension has no Business Central of its own to host");
    }

    [Fact]
    public async Task A_shared_extension_cannot_be_created_private()
    {
        var teamId = await SeedTeamAsync();
        await using var ctx = _db.NewContext();
        var act = () => Svc(ctx).CreateProjectAsync(
            NewInput("SharePoint Site Connector") with { Kind = ProjectKind.SharedExtension },
            new ProjectAccessSettings(ProjectVisibility.Private, new[] { teamId }));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Visibility");
        (await _db.NewContext().OeProjects.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_shared_extension_can_be_read_only_but_never_made_private_later()
    {
        var teamId = await SeedTeamAsync();
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(
            NewInput("SharePoint Site Connector") with { Kind = ProjectKind.SharedExtension },
            new ProjectAccessSettings(ProjectVisibility.ReadOnly, new[] { teamId }));

        var act = () => Svc(_db.NewContext()).SetAccessAsync(id, ProjectVisibility.Private, new[] { teamId });

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Visibility");
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).Visibility
            .Should().Be(ProjectVisibility.ReadOnly);
    }

    [Fact]
    public async Task Saving_a_shared_extension_keeps_its_kind()
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("SharePoint Site Connector") with { Kind = ProjectKind.SharedExtension });

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("SharePoint Connector"));

        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).Kind
            .Should().Be(ProjectKind.SharedExtension, "the kind is chosen once, on create");
    }

    private async Task<int> SeedTeamAsync()
    {
        await using var ctx = _db.NewContext();
        var team = new Team
        {
            OrganizationId = TestDb.DefaultOrgId,
            Name = "Shared",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.Teams.Add(team);
        await ctx.SaveChangesAsync();
        ctx.TeamMembers.Add(new TeamMember { OrganizationId = TestDb.DefaultOrgId, TeamId = team.Id, UserId = OwnerUserId, CreatedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
        return team.Id;
    }

    [Fact]
    public async Task Turning_on_automatic_update_pull_requests_makes_the_saver_the_person_they_are_opened_as()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S"));
        await ctx.OeProjects.Where(p => p.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.AutoUpdatePullRequestsBlocked, "stale"));

        await using (var save = _db.NewContext())
        {
            await Svc(save).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { AutoUpdatePullRequests = true });
        }

        await using var read = _db.NewContext();
        var saved = await read.OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoUpdatePullRequests.Should().BeTrue();
        saved.AutoUpdatePullRequestsByUserId.Should().Be(OwnerUserId);
        saved.AutoUpdatePullRequestsBlocked.Should().BeNull();

        // A save that does not mention it leaves it alone; turning it off forgets who.
        await Svc(read).UpdateProjectAsync(id, NewInput("CRONUS A/S"));
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).AutoUpdatePullRequests.Should().BeTrue();
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { AutoUpdatePullRequests = false });
        var off = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        off.AutoUpdatePullRequests.Should().BeFalse();
        off.AutoUpdatePullRequestsByUserId.Should().BeNull();
    }

    [Fact]
    public async Task An_on_premises_solution_saves_its_business_central_version_set_by_hand()
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("CRONUS A/S") with { HostingType = ProjectHostingType.OurCloud });

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { BcVersionOverride = " 25.3 " });
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).BcVersionOverride.Should().Be("25.3");

        // A save that does not mention it leaves it alone; blank clears it.
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S"));
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).BcVersionOverride.Should().Be("25.3");
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { BcVersionOverride = "  " });
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).BcVersionOverride.Should().BeNull();
    }

    [Theory]
    [InlineData("BC 25.3")]
    [InlineData("25")]
    [InlineData("25.3.1.2.5")]
    [InlineData("25.x")]
    [InlineData("\u0662\u0665.3")]
    public async Task A_business_central_version_set_by_hand_must_be_numbers(string typed)
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("CRONUS A/S") with { HostingType = ProjectHostingType.OurCloud });

        var act = () => Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { BcVersionOverride = typed });

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("BcVersionOverride");
    }

    [Fact]
    public async Task A_solution_in_microsofts_cloud_cannot_set_its_business_central_version_by_hand()
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("CRONUS A/S"));

        var act = () => Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { BcVersionOverride = "25.3" });

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["BcVersionOverride"]
            .Should().Contain("Business Central online reports its own");
    }

    [Fact]
    public async Task Both_kinds_of_automatic_pull_request_share_one_person_until_both_are_off()
    {
        var id = await SeedAutoUpdatingSolutionAsync();
        var colleagueId = await SeedColleagueAsync(gitHubLinked: true);
        _db.OrgContext.CurrentUserId = colleagueId;

        // Turning the workspace files kind on makes the saver the person for both.
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { AutoWorkspaceFilesPullRequests = true });
        var on = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        (on.AutoUpdatePullRequests, on.AutoWorkspaceFilesPullRequests).Should().Be((true, true));
        on.AutoUpdatePullRequestsByUserId.Should().Be(colleagueId);

        // Turning one off keeps the person for the other.
        _db.OrgContext.CurrentUserId = OwnerUserId;
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { AutoUpdatePullRequests = false });
        var one = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        (one.AutoUpdatePullRequests, one.AutoWorkspaceFilesPullRequests).Should().Be((false, true));
        one.AutoUpdatePullRequestsByUserId.Should().Be(colleagueId);

        // Turning the last one off forgets who.
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S") with { AutoWorkspaceFilesPullRequests = false });
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).AutoUpdatePullRequestsByUserId
            .Should().BeNull();
    }

    [Fact]
    public async Task Someone_else_adding_a_repository_takes_over_automatic_workspace_files_pull_requests()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S"));
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.AutoWorkspaceFilesPullRequests, true)
                .SetProperty(p => p.AutoUpdatePullRequestsByUserId, (int?)OwnerUserId));
        }
        var colleagueId = await SeedColleagueAsync(gitHubLinked: false);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).AddRepositoryAsync(id, Payments);

        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).AutoUpdatePullRequestsByUserId
            .Should().Be(colleagueId);
    }

    [Fact]
    public async Task Resuming_automatic_update_pull_requests_takes_them_over_and_clears_the_hold_up()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S"));
        await ctx.OeProjects.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.AutoUpdatePullRequests, true)
            .SetProperty(p => p.AutoUpdatePullRequestsByUserId, (int?)null)
            .SetProperty(p => p.AutoUpdatePullRequestsBlocked, "the person they are opened as no longer has an active account."));
        await LinkGitHubAsync(OwnerUserId);

        await Svc(_db.NewContext()).ResumeAutoUpdatePullRequestsAsync(id);

        var saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoUpdatePullRequestsByUserId.Should().Be(OwnerUserId);
        saved.AutoUpdatePullRequestsBlocked.Should().BeNull();
    }

    [Fact]
    public async Task Resuming_takes_over_when_only_workspace_files_pull_requests_are_on()
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("CRONUS A/S"));
        await ctx.OeProjects.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.AutoWorkspaceFilesPullRequests, true)
            .SetProperty(p => p.AutoUpdatePullRequestsByUserId, (int?)null)
            .SetProperty(p => p.AutoUpdatePullRequestsBlocked, "the person they are opened as no longer has an active account."));
        await LinkGitHubAsync(OwnerUserId);

        await Svc(_db.NewContext()).ResumeAutoUpdatePullRequestsAsync(id);

        var saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoUpdatePullRequestsByUserId.Should().Be(OwnerUserId);
        saved.AutoUpdatePullRequestsBlocked.Should().BeNull();
    }

    [Fact]
    public async Task Resuming_without_a_GitHub_account_is_refused_and_keeps_the_warning()
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("CRONUS A/S"));
        const string held = "the person they are opened as no longer has an active account.";
        await ctx.OeProjects.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.AutoUpdatePullRequests, true)
            .SetProperty(p => p.AutoUpdatePullRequestsByUserId, (int?)null)
            .SetProperty(p => p.AutoUpdatePullRequestsBlocked, held));

        var act = () => Svc(_db.NewContext()).ResumeAutoUpdatePullRequestsAsync(id);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values
            .Should().ContainSingle(ALDevToolbox.Services.GitHub.DependencyDriftService.NotLinkedRefusal);
        var saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoUpdatePullRequestsByUserId.Should().BeNull();
        saved.AutoUpdatePullRequestsBlocked.Should().Be(held);
    }

    [Fact]
    public async Task Turning_automatic_pull_requests_on_from_the_list_makes_the_caller_the_one_they_are_opened_as()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S"));
        await LinkGitHubAsync(OwnerUserId);

        var changed = await Svc(_db.NewContext()).SetAutomaticPullRequestsAsync(id, updates: null, workspaceFiles: true);

        changed.Should().BeTrue();
        var saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoWorkspaceFilesPullRequests.Should().BeTrue();
        saved.AutoUpdatePullRequests.Should().BeFalse("left as it was");
        saved.AutoUpdatePullRequestsByUserId.Should().Be(OwnerUserId);

        (await Svc(_db.NewContext()).SetAutomaticPullRequestsAsync(id, updates: null, workspaceFiles: true))
            .Should().BeFalse("nothing changed the second time");

        await Svc(_db.NewContext()).SetAutomaticPullRequestsAsync(id, updates: false, workspaceFiles: false);
        saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoWorkspaceFilesPullRequests.Should().BeFalse();
        saved.AutoUpdatePullRequestsByUserId.Should().BeNull("both off forgets who they were opened as");
    }

    [Fact]
    public async Task Turning_automatic_pull_requests_on_without_a_GitHub_account_is_refused()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S"));

        var act = () => Svc(_db.NewContext()).SetAutomaticPullRequestsAsync(id, updates: true, workspaceFiles: null);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Values
            .Should().ContainSingle(ALDevToolbox.Services.GitHub.DependencyDriftService.NotLinkedRefusal);
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).AutoUpdatePullRequests.Should().BeFalse();
    }

    [Fact]
    public async Task Automatic_pull_requests_are_refused_to_someone_who_cannot_manage_the_solution()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S"));
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Visibility, ProjectVisibility.ReadOnly));
        }
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);

        var act = () => Svc(_db.NewContext()).SetAutomaticPullRequestsAsync(id, updates: true, workspaceFiles: true);

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id)).AutoUpdatePullRequests.Should().BeFalse();
    }

    /// <summary>Connects a GitHub account for <paramref name="userId"/>, as the account page would leave it.</summary>
    private async Task LinkGitHubAsync(int userId)
    {
        await using var ctx = _db.NewContext();
        ctx.UserExternalLogins.Add(new UserExternalLogin
        {
            UserId = userId,
            Provider = ALDevToolbox.Services.GitHub.GitHubAccessService.ProviderName,
            Issuer = "https://github.com",
            Subject = $"gh-{userId}",
            DisplayIdentity = $"user-{userId}",
            CreatedAt = DateTime.UtcNow,
            AccessTokenEncrypted = _db.DataProtectionProvider
                .CreateProtector(ALDevToolbox.Services.GitHub.GitHubAccessService.AccessTokenProtectionPurpose)
                .Protect($"ghu_{userId}"),
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>A second person who manages the (Public) solution, optionally with a GitHub account connected.</summary>
    private async Task<int> SeedColleagueAsync(bool gitHubLinked)
    {
        await using var ctx = _db.NewContext();
        var colleague = new User
        {
            OrganizationId = TestDb.DefaultOrgId,
            Email = "colleague@cronus.example",
            PasswordHash = "x",
            DisplayName = "Colleague",
            Role = UserRole.Editor,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
        };
        ctx.Users.Add(colleague);
        await ctx.SaveChangesAsync();
        if (gitHubLinked) await LinkGitHubAsync(colleague.Id);
        return colleague.Id;
    }

    [Fact]
    public async Task Someone_else_only_removing_a_repository_leaves_automatic_update_pull_requests_alone()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core, Payments));
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.AutoUpdatePullRequests, true)
                .SetProperty(p => p.AutoUpdatePullRequestsByUserId, (int?)OwnerUserId));
        }
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: false);

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null, Core));

        var saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoUpdatePullRequestsByUserId.Should().Be(OwnerUserId, "a repository taken away is nowhere new to write");
        saved.AutoUpdatePullRequestsBlocked.Should().BeNull();
    }

    /// <summary>A solution with automatic update pull requests on, opened as the owner.</summary>
    private async Task<int> SeedAutoUpdatingSolutionAsync()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S"));
        await using var ctx = _db.NewContext();
        await ctx.OeProjects.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.AutoUpdatePullRequests, true)
            .SetProperty(p => p.AutoUpdatePullRequestsByUserId, (int?)OwnerUserId));
        return id;
    }

    private static readonly ProjectRepositoryInput Core =
        new(RepositoryProvider.GitHub, "https://github.com/acme/core", "Core");

    private static readonly ProjectRepositoryInput Payments =
        new(RepositoryProvider.GitHub, "https://github.com/cronus-dk/payment-import", "Payments");

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, ALDevToolbox.Services.GitHub.DependencyDriftService.AutomaticNotLinkedMessage)]
    public async Task Someone_else_changing_the_repositories_takes_over_automatic_update_pull_requests(
        bool gitHubLinked, string? expectedBlocked)
    {
        var id = await SeedAutoUpdatingSolutionAsync();
        var colleagueId = await SeedColleagueAsync(gitHubLinked);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null, Core, Payments));

        var saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoUpdatePullRequests.Should().BeTrue();
        saved.AutoUpdatePullRequestsByUserId.Should().Be(colleagueId,
            "the repository they added must not be written to with the owner's GitHub account");
        saved.AutoUpdatePullRequestsBlocked.Should().Be(expectedBlocked);
    }

    [Fact]
    public async Task Someone_else_saving_without_changing_the_repositories_leaves_automatic_update_pull_requests_alone()
    {
        var id = await SeedAutoUpdatingSolutionAsync();
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);

        // A rename, and the one repository re-spelled with .git, is not a change to the set.
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S Denmark", "dk", null,
            Core with { Url = "https://github.com/acme/core.git" }));

        (await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id))
            .AutoUpdatePullRequestsByUserId.Should().Be(OwnerUserId);
    }

    [Fact]
    public async Task The_person_they_are_opened_as_changing_the_repositories_stays_that_person()
    {
        var id = await SeedAutoUpdatingSolutionAsync();

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null, Core, Payments));

        var saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoUpdatePullRequestsByUserId.Should().Be(OwnerUserId);
        saved.AutoUpdatePullRequestsBlocked.Should().BeNull();
    }

    [Fact]
    public async Task Someone_else_adding_one_repository_takes_over_automatic_update_pull_requests()
    {
        var id = await SeedAutoUpdatingSolutionAsync();
        var colleagueId = await SeedColleagueAsync(gitHubLinked: false);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).AddRepositoryAsync(id, Payments);

        var saved = await _db.NewContext().OeProjects.AsNoTracking().SingleAsync(p => p.Id == id);
        saved.AutoUpdatePullRequestsByUserId.Should().Be(colleagueId);
        saved.AutoUpdatePullRequestsBlocked.Should().Be(ALDevToolbox.Services.GitHub.DependencyDriftService.AutomaticNotLinkedMessage);
    }

    private static readonly ProjectRepositoryInput AzureExtensions =
        new(RepositoryProvider.AzureDevOps, "https://dev.azure.com/cronus/bc/_git/extensions", "Extensions");

    /// <summary>
    /// A pipeline on <paramref name="projectId"/> with the nightly preview check and building
    /// on push on, both running as the owner and both showing an earlier hold-up.
    /// </summary>
    private async Task<int> SeedAutomaticPipelineAsync(int projectId, bool on = true)
    {
        await using var ctx = _db.NewContext();
        var pipeline = new OePipeline
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Name = "main " + Guid.NewGuid().ToString("N")[..8],
            PreviewCheck = on,
            PreviewCheckByUserId = on ? OwnerUserId : null,
            PreviewCheckBlocked = on ? "Earlier hold-up." : null,
            BuildOnPush = on,
            BuildOnPushByUserId = on ? OwnerUserId : null,
            BuildOnPushBlocked = on ? "Earlier hold-up." : null,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.OePipelines.Add(pipeline);
        await ctx.SaveChangesAsync();
        return pipeline.Id;
    }

    private Task<OePipeline> PipelineAsync(int id) =>
        _db.NewContext().OePipelines.AsNoTracking().SingleAsync(p => p.Id == id);

    [Fact]
    public async Task Someone_else_adding_one_repository_takes_over_the_automatic_builds()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var pipelineId = await SeedAutomaticPipelineAsync(id);
        var colleagueId = await SeedColleagueAsync(gitHubLinked: false);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).AddRepositoryAsync(id, Payments);

        var saved = await PipelineAsync(pipelineId);
        saved.PreviewCheck.Should().BeTrue();
        saved.BuildOnPush.Should().BeTrue();
        saved.PreviewCheckByUserId.Should().Be(colleagueId,
            "the repository they added must not be cloned with the owner's access");
        saved.BuildOnPushByUserId.Should().Be(colleagueId);
        saved.PreviewCheckBlocked.Should().Be(NothingForGitHub,
            "they have nothing to clone with, which the pipeline shows straight away");
        saved.BuildOnPushBlocked.Should().Be(NothingForGitHub);
    }

    private static readonly string NothingForGitHub =
        ProjectBuildImporter.NothingToCloneWithOnPush(RepositoryProvider.GitHub);

    private static readonly string NothingForAzureDevOps =
        ProjectBuildImporter.NothingToCloneWithOnPush(RepositoryProvider.AzureDevOps);

    /// <summary>Stores a build token for <paramref name="provider"/> as <paramref name="userId"/>.</summary>
    private async Task GiveTokenAsync(int userId, RepositoryProvider provider)
    {
        var previous = _db.OrgContext.CurrentUserId;
        _db.OrgContext.CurrentUserId = userId;
        try
        {
            await using var ctx = _db.NewContext();
            await new ALDevToolbox.Services.Account.UserRepositoryTokenService(
                    ctx, _db.OrgContext, NullLogger<ALDevToolbox.Services.Account.UserRepositoryTokenService>.Instance,
                    _db.DataProtectionProvider)
                .SaveTokenAsync(provider, "pat_pasted", clear: false);
        }
        finally
        {
            _db.OrgContext.CurrentUserId = previous;
        }
    }

    [Fact]
    public async Task Someone_else_adding_an_Azure_DevOps_repository_takes_over_the_automatic_builds()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var pipelineId = await SeedAutomaticPipelineAsync(id);
        var colleagueId = await SeedColleagueAsync(gitHubLinked: true);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).AddRepositoryAsync(id, AzureExtensions);

        var saved = await PipelineAsync(pipelineId);
        saved.PreviewCheckByUserId.Should().Be(colleagueId);
        saved.BuildOnPushByUserId.Should().Be(colleagueId);
        saved.PreviewCheckBlocked.Should().Be(NothingForAzureDevOps,
            "a connected GitHub account does not reach Azure DevOps");
        saved.BuildOnPushBlocked.Should().Be(NothingForAzureDevOps);
    }

    [Fact]
    public async Task Someone_else_with_something_to_clone_every_repository_with_takes_over_without_a_pause()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var pipelineId = await SeedAutomaticPipelineAsync(id);
        var colleagueId = await SeedColleagueAsync(gitHubLinked: false);
        await GiveTokenAsync(colleagueId, RepositoryProvider.GitHub);
        await GiveTokenAsync(colleagueId, RepositoryProvider.AzureDevOps);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).AddRepositoryAsync(id, AzureExtensions);

        var saved = await PipelineAsync(pipelineId);
        saved.PreviewCheckByUserId.Should().Be(colleagueId);
        saved.PreviewCheckBlocked.Should().BeNull();
        saved.BuildOnPushBlocked.Should().BeNull();
    }

    [Theory]
    [InlineData(RepositoryProvider.GitHub)]
    [InlineData(RepositoryProvider.AzureDevOps)]
    public async Task Someone_else_saving_a_new_repository_takes_over_the_automatic_builds(RepositoryProvider provider)
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var pipelineId = await SeedAutomaticPipelineAsync(id);
        var colleagueId = await SeedColleagueAsync(gitHubLinked: true);
        _db.OrgContext.CurrentUserId = colleagueId;

        await GiveTokenAsync(colleagueId, RepositoryProvider.AzureDevOps);

        var added = provider == RepositoryProvider.GitHub ? Payments : AzureExtensions;
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null, Core, added));

        var saved = await PipelineAsync(pipelineId);
        saved.PreviewCheckByUserId.Should().Be(colleagueId);
        saved.BuildOnPushByUserId.Should().Be(colleagueId);
        saved.PreviewCheckBlocked.Should().BeNull();
        saved.BuildOnPushBlocked.Should().BeNull();
    }

    [Fact]
    public async Task Someone_else_changing_a_repository_address_takes_over_the_automatic_builds()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var pipelineId = await SeedAutomaticPipelineAsync(id);
        var colleagueId = await SeedColleagueAsync(gitHubLinked: true);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null,
            Core with { Url = "https://github.com/cronus-dk/secret-app" }));

        var saved = await PipelineAsync(pipelineId);
        saved.PreviewCheckByUserId.Should().Be(colleagueId);
        saved.BuildOnPushByUserId.Should().Be(colleagueId);
    }

    [Fact]
    public async Task Someone_else_saving_without_adding_a_repository_leaves_the_automatic_builds_alone()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core, Payments));
        var pipelineId = await SeedAutomaticPipelineAsync(id);
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);

        // A rename, one repository taken away and the other re-spelled with .git.
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S Denmark", "dk", null,
            Core with { Url = "https://github.com/acme/core.git" }));

        var saved = await PipelineAsync(pipelineId);
        saved.PreviewCheckByUserId.Should().Be(OwnerUserId);
        saved.BuildOnPushByUserId.Should().Be(OwnerUserId);
        saved.PreviewCheckBlocked.Should().Be("Earlier hold-up.");
    }

    [Fact]
    public async Task Adding_a_repository_leaves_automatic_builds_that_are_off_off()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var pipelineId = await SeedAutomaticPipelineAsync(id, on: false);
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);

        await Svc(_db.NewContext()).AddRepositoryAsync(id, Payments);

        var saved = await PipelineAsync(pipelineId);
        saved.PreviewCheck.Should().BeFalse();
        saved.BuildOnPush.Should().BeFalse();
        saved.PreviewCheckByUserId.Should().BeNull();
        saved.BuildOnPushByUserId.Should().BeNull();
    }

    // --- Only a repository the person adding it can see ---------------------

    /// <summary>Connects the organisation to the GitHub organisation <c>cronus-dk</c>.</summary>
    private async Task ConnectGitHubOrganisationAsync()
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

    private void GitHubSays(string repoFullName, HttpStatusCode status) =>
        _gitHub.On(HttpMethod.Get, $"/repos/{repoFullName}", status, status == HttpStatusCode.OK ? "{}" : null);

    private async Task<List<string>> RepositoryUrlsAsync(int projectId) =>
        await _db.NewContext().OeProjectRepositories.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderBy(r => r.Id)
            .Select(r => r.Url)
            .ToListAsync();

    [Fact]
    public async Task Adding_a_repository_in_the_connected_organisation_that_the_person_cannot_see_is_refused()
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);
        GitHubSays("cronus-dk/payment-import", HttpStatusCode.NotFound);

        var act = () => Svc(_db.NewContext()).AddRepositoryAsync(id, Payments);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Url"].Should().Contain("can't open cronus-dk/payment-import");
        (await RepositoryUrlsAsync(id)).Should().Equal(Core.Url);
    }

    [Theory]
    [InlineData("https://github.com/cronus-dk/payment-import/tree/main")]
    [InlineData("https://www.github.com/CRONUS-DK/payment-import.git")]
    public async Task A_repository_address_written_another_way_is_checked_as_the_repository_it_reaches(string url)
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);
        GitHubSays("CRONUS-DK/payment-import", HttpStatusCode.NotFound);
        GitHubSays("cronus-dk/payment-import", HttpStatusCode.NotFound);

        var act = () => Svc(_db.NewContext()).AddRepositoryAsync(id, new ProjectRepositoryInput(RepositoryProvider.GitHub, url, ""));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Url");
    }

    [Fact]
    public async Task Adding_a_repository_in_the_connected_organisation_without_a_GitHub_account_is_refused()
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: false);

        var act = () => Svc(_db.NewContext()).AddRepositoryAsync(id, Payments);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Url"].Should().StartWith("Connect your GitHub account");
        _gitHub.Calls.Should().BeEmpty("there is no account to ask GitHub with");
    }

    [Fact]
    public async Task Adding_a_repository_when_GitHub_cannot_be_reached_is_refused()
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);
        GitHubSays("cronus-dk/payment-import", FakeGitHubApi.Unreachable);

        var act = () => Svc(_db.NewContext()).AddRepositoryAsync(id, Payments);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Url");
    }

    [Fact]
    public async Task Adding_a_repository_in_the_connected_organisation_the_person_can_see_is_added()
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);
        GitHubSays("cronus-dk/payment-import", HttpStatusCode.OK);

        await Svc(_db.NewContext()).AddRepositoryAsync(id, Payments);

        (await RepositoryUrlsAsync(id)).Should().Equal(Core.Url, Payments.Url);
    }

    [Fact]
    public async Task A_repository_outside_the_connected_organisation_is_read_with_the_persons_own_access()
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var colleagueId = await SeedColleagueAsync(gitHubLinked: false);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).AddRepositoryAsync(id,
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/fabrikam/shared", "Shared"));
        await Svc(_db.NewContext()).AddRepositoryAsync(id, AzureExtensions);

        (await RepositoryUrlsAsync(id)).Should().HaveCount(3);
        _gitHub.Calls.Should().BeEmpty("the App only answers for its own organisation");
        _gitRemote.Calls.Select(c => c.Arguments[^2]).Should()
            .Equal("https://github.com/acme/core", "https://github.com/fabrikam/shared", AzureExtensions.Url);
        var added = await RepositoryRowAsync(id, AzureExtensions.Url);
        added.AddedByUserId.Should().Be(colleagueId);
        added.AccessConfirmedByUserId.Should().Be(colleagueId);
        added.AccessConfirmedAt.Should().NotBeNull();
    }

    public static TheoryData<bool, RepositoryProvider, string> UnreadableElsewhere => new()
    {
        // A customer's own GitHub organisation, with the workbench's connected.
        { true, RepositoryProvider.GitHub, "https://github.com/fabrikam/payroll" },
        // GitHub with no organisation connected at all, even one that would be the workbench's.
        { false, RepositoryProvider.GitHub, "https://github.com/cronus-dk/payroll" },
        { true, RepositoryProvider.AzureDevOps, "https://dev.azure.com/fabrikam/bc/_git/payroll" },
    };

    [Theory]
    [MemberData(nameof(UnreadableElsewhere))]
    public async Task Adding_a_repository_the_persons_own_access_cannot_read_is_refused(
        bool connected, RepositoryProvider provider, string url)
    {
        if (connected) await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: false);
        _gitRemote.Readable = false;

        var act = () => Svc(_db.NewContext()).AddRepositoryAsync(id, new ProjectRepositoryInput(provider, url, "Payroll"));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Url"].Should().Contain("Account → Repository access");
        (await RepositoryUrlsAsync(id)).Should().Equal(Core.Url);
    }

    [Fact]
    public async Task The_check_tries_the_persons_build_token_before_no_credential()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        await using (var ctx = _db.NewContext())
        {
            await new ALDevToolbox.Services.Account.UserRepositoryTokenService(
                ctx, _db.OrgContext, NullLogger<ALDevToolbox.Services.Account.UserRepositoryTokenService>.Instance,
                _db.DataProtectionProvider).SaveTokenAsync(RepositoryProvider.AzureDevOps, "ado-pat", clear: false);
        }
        _gitRemote.Calls.Clear();
        _gitRemote.Readable = false;

        var act = () => Svc(_db.NewContext()).AddRepositoryAsync(id, AzureExtensions);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Url"].Should().Contain("Check the address");
        _gitRemote.Calls.Should().HaveCount(2);
        _gitRemote.Calls[0].Environment!.Values.Should().Contain(v => v.StartsWith("Authorization: Basic"));
        _gitRemote.Calls[1].Environment!.Values.Should().NotContain(v => v.StartsWith("Authorization"));
    }

    // --- Confirming a repository nobody has confirmed --------------------------

    /// <summary>A repository row as it was before confirmations were recorded: nobody added it, nobody confirmed it.</summary>
    private async Task<int> SeedUnconfirmedRepositoryAsync(int projectId, ProjectRepositoryInput repo)
    {
        await using var ctx = _db.NewContext();
        var row = new OeProjectRepository
        {
            OrganizationId = TestDb.DefaultOrgId,
            ProjectId = projectId,
            Provider = repo.Provider,
            Url = repo.Url,
            DisplayName = repo.DisplayName,
        };
        ctx.OeProjectRepositories.Add(row);
        await ctx.SaveChangesAsync();
        return row.Id;
    }

    private async Task<OeProjectRepository> RepositoryRowAsync(int projectId, string url) =>
        await _db.NewContext().OeProjectRepositories.AsNoTracking()
            .SingleAsync(r => r.ProjectId == projectId && r.Url == url);

    [Fact]
    public async Task Confirming_access_puts_the_repository_into_builds_as_the_person_who_confirmed_it()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var repoId = await SeedUnconfirmedRepositoryAsync(id, AzureExtensions);
        var pipelineId = await SeedAutomaticPipelineAsync(id);
        var colleagueId = await SeedColleagueAsync(gitHubLinked: false);
        _db.OrgContext.CurrentUserId = colleagueId;

        await Svc(_db.NewContext()).ConfirmRepositoryAccessAsync(id, repoId);

        var row = await RepositoryRowAsync(id, AzureExtensions.Url);
        row.AccessConfirmedAt.Should().NotBeNull();
        row.AccessConfirmedByUserId.Should().Be(colleagueId);
        row.AddedByUserId.Should().BeNull("confirming is not adding");
        var pipeline = await PipelineAsync(pipelineId);
        pipeline.PreviewCheckByUserId.Should().Be(colleagueId, "the automatic builds now clone it, so they run as whoever vouched for it");
        pipeline.BuildOnPushByUserId.Should().Be(colleagueId);
    }

    [Fact]
    public async Task Confirming_access_to_a_repository_the_person_cannot_read_is_refused()
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var repoId = await SeedUnconfirmedRepositoryAsync(id, Payments);
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);
        GitHubSays("cronus-dk/payment-import", HttpStatusCode.NotFound);

        var act = () => Svc(_db.NewContext()).ConfirmRepositoryAccessAsync(id, repoId);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Url"].Should().Contain("can't open cronus-dk/payment-import");
        (await RepositoryRowAsync(id, Payments.Url)).AccessConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task Confirming_access_is_refused_to_someone_who_cannot_manage_the_solution()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var repoId = await SeedUnconfirmedRepositoryAsync(id, AzureExtensions);
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Visibility, ProjectVisibility.ReadOnly));
        }
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: false);
        _gitRemote.Calls.Clear();

        var act = () => Svc(_db.NewContext()).ConfirmRepositoryAccessAsync(id, repoId);

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
        _gitRemote.Calls.Should().BeEmpty();
        (await RepositoryRowAsync(id, AzureExtensions.Url)).AccessConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task Confirming_a_repository_whose_address_is_not_valid_asks_for_it_to_be_corrected()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var repoId = await SeedUnconfirmedRepositoryAsync(id,
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://git.example.com/cronus/payroll", "Payroll"));
        _gitRemote.Calls.Clear();

        var act = () => Svc(_db.NewContext()).ConfirmRepositoryAccessAsync(id, repoId);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Url"].Should().Contain("isn't a repository address we recognise");
        _gitRemote.Calls.Should().BeEmpty("an address that is not the host's never reaches git");
    }

    [Fact]
    public async Task The_check_never_hands_git_an_address_that_is_not_the_hosts()
    {
        await using var ctx = _db.NewContext();
        var probe = _db.NewRepositoryReadProbe(ctx, git: _gitRemote);

        var outcome = await probe.CanReadAsync(RepositoryProvider.GitHub, "--upload-pack=touch /tmp/x");

        outcome.CanRead.Should().BeFalse();
        _gitRemote.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task With_nothing_set_up_the_check_runs_once_with_no_credential_and_no_helper()
    {
        await using var ctx = _db.NewContext();
        var probe = _db.NewRepositoryReadProbe(ctx, git: _gitRemote);

        var outcome = await probe.CanReadAsync(RepositoryProvider.AzureDevOps, AzureExtensions.Url);

        outcome.Should().Be(new ALDevToolbox.Services.ObjectExplorer.Projects.RepositoryReadProbe.Outcome(true, false));
        var call = _gitRemote.Calls.Should().ContainSingle().Subject;
        call.Arguments.Should().Equal("ls-remote", "--", AzureExtensions.Url, "HEAD");
        call.Environment!.Values.Should().NotContain(v => v.Contains("Authorization"));
        call.Environment!["GIT_CONFIG_KEY_0"].Should().Be("credential.helper");
        call.Environment!["GIT_CONFIG_VALUE_0"].Should().BeEmpty();
        call.Environment!["GIT_TERMINAL_PROMPT"].Should().Be("0");
    }

    [Fact]
    public async Task Re_spelling_a_repository_address_keeps_its_confirmation()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        var before = await RepositoryRowAsync(id, Core.Url);
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: false);
        _gitRemote.Calls.Clear();
        _gitRemote.Readable = false;

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null,
            Core with { Url = "https://github.com/acme/core.git" }));

        var after = await RepositoryRowAsync(id, "https://github.com/acme/core.git");
        after.Id.Should().Be(before.Id);
        after.AccessConfirmedByUserId.Should().Be(OwnerUserId);
        after.AccessConfirmedAt.Should().Be(before.AccessConfirmedAt);
        _gitRemote.Calls.Should().BeEmpty("the same repository written another way is not a new one to check");
    }

    [Fact]
    public async Task Saving_the_solution_does_not_confirm_a_repository_already_on_it()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        await SeedUnconfirmedRepositoryAsync(id, AzureExtensions);

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S Denmark", "dk", null, Core, AzureExtensions));

        (await RepositoryRowAsync(id, AzureExtensions.Url)).AccessConfirmedAt.Should().BeNull();
        (await RepositoryRowAsync(id, Core.Url)).AccessConfirmedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Changing_a_repository_address_confirms_the_new_one_for_the_person_who_changed_it()
    {
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        await SeedUnconfirmedRepositoryAsync(id, AzureExtensions);
        var colleagueId = await SeedColleagueAsync(gitHubLinked: false);
        _db.OrgContext.CurrentUserId = colleagueId;
        var moved = AzureExtensions with { Url = "https://dev.azure.com/cronus/bc/_git/extensions-v2" };

        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null, Core, moved));

        var row = await RepositoryRowAsync(id, moved.Url);
        row.AddedByUserId.Should().Be(colleagueId);
        row.AccessConfirmedByUserId.Should().Be(colleagueId);
        _gitRemote.Calls.Select(c => c.Arguments[^2]).Should().EndWith(moved.Url);

        _gitRemote.Readable = false;
        var act = () => Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null, Core,
            moved with { Url = "https://dev.azure.com/fabrikam/bc/_git/payroll" }));
        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Repositories[1].Url");
    }

    [Fact]
    public async Task Saving_a_new_repository_the_person_cannot_see_is_refused_under_its_row()
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);
        GitHubSays("cronus-dk/payment-import", HttpStatusCode.NotFound);

        var act = () => Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null, Core, Payments));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Keys.Should().Equal("Repositories[1].Url");
        (await RepositoryUrlsAsync(id)).Should().Equal(Core.Url);
    }

    [Fact]
    public async Task Changing_a_repository_address_to_one_the_person_cannot_see_is_refused()
    {
        await ConnectGitHubOrganisationAsync();
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: true);
        GitHubSays("cronus-dk/secret-app", HttpStatusCode.NotFound);

        var act = () => Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", null,
            Core with { Url = "https://github.com/cronus-dk/secret-app" }));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("Repositories[0].Url");
    }

    [Fact]
    public async Task A_repository_the_solution_already_has_is_not_asked_about_again()
    {
        await ConnectGitHubOrganisationAsync();
        await LinkGitHubAsync(OwnerUserId);
        GitHubSays("cronus-dk/payment-import", HttpStatusCode.OK);
        var id = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core, Payments));
        _db.OrgContext.CurrentUserId = await SeedColleagueAsync(gitHubLinked: false);

        // A rename by someone who could not see the repository: nothing new is added.
        await Svc(_db.NewContext()).UpdateProjectAsync(id, NewInput("CRONUS A/S Denmark", "dk", null, Core, Payments));

        (await RepositoryUrlsAsync(id)).Should().Equal(Core.Url, Payments.Url);
    }

    [Fact]
    public async Task Creating_a_solution_with_a_repository_the_person_cannot_see_is_refused()
    {
        await ConnectGitHubOrganisationAsync();
        await LinkGitHubAsync(OwnerUserId);
        GitHubSays("cronus-dk/payment-import", HttpStatusCode.NotFound);

        var act = () => Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Core, Payments));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Keys.Should().Equal("Repositories[1].Url");
        (await _db.NewContext().OeProjects.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Create_persists_project_and_repositories()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var id = await svc.CreateProjectAsync(NewInput(
            "Acme A/S", "dk", null,
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/acme/core", "Core"),
            new ProjectRepositoryInput(RepositoryProvider.AzureDevOps, "https://dev.azure.com/acme/bc/_git/exts", "Exts")));

        var loaded = await svc.GetProjectAsync(id);
        loaded.Should().NotBeNull();
        loaded!.Name.Should().Be("Acme A/S");
        loaded.DefaultArtifactCountry.Should().Be("dk");
        loaded.OrganizationId.Should().Be(TestDb.DefaultOrgId);
        loaded.Repositories.Should().HaveCount(2);
        loaded.Repositories.Should().Contain(r => r.Provider == RepositoryProvider.GitHub && r.DisplayName == "Core");
        loaded.Repositories.Should().OnlyContain(r => r.OrganizationId == TestDb.DefaultOrgId);
    }

    [Fact]
    public async Task Create_stores_where_the_solution_is_hosted()
    {
        // Asked on the create form (#1780), so an on-premises solution has its
        // Environments tab from the start.
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S") with { HostingType = ProjectHostingType.CustomerHardware });

        var loaded = await svc.GetProjectAsync(id);
        loaded!.HostingType.Should().Be(ProjectHostingType.CustomerHardware);
        loaded.IsOnPremises.Should().BeTrue();
    }

    [Fact]
    public async Task Create_leaves_the_default_hosting_unset()
    {
        // The form preselects Microsoft's cloud. Stored as a choice, it would make the
        // Customer tab of every new solution look filled in.
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S") with { HostingType = ProjectHostingType.MicrosoftCloud });

        var loaded = await svc.GetProjectAsync(id);
        loaded!.HostingType.Should().BeNull();
        loaded.IsOnPremises.Should().BeFalse();
    }

    [Fact]
    public async Task Create_refuses_a_hosting_choice_that_does_not_exist()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var act = () => svc.CreateProjectAsync(NewInput("CRONUS A/S") with { HostingType = (ProjectHostingType)99 });

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("HostingType");
    }

    [Fact]
    public async Task Create_defaults_display_name_to_repo_slug_when_blank()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var id = await svc.CreateProjectAsync(NewInput("Acme", "dk", null,
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/acme/core.git", "")));

        var loaded = await svc.GetProjectAsync(id);
        loaded!.Repositories.Single().DisplayName.Should().Be("core");
    }

    // --- Adding one repository (#759) --------------------------------------

    [Fact]
    public async Task Adding_a_repository_leaves_the_others_alone()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", null,
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/cronus-dk/core", "core")));

        var name = await svc.AddRepositoryAsync(
            id, new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/cronus-dk/retail.git", ""));

        name.Should().Be("CRONUS A/S");
        var loaded = await svc.GetProjectAsync(id);
        loaded!.Repositories.Should().HaveCount(2);
        // The blank display name falls back the same way the editor's does.
        loaded.Repositories.Should().Contain(r => r.DisplayName == "retail");
    }

    [Fact]
    public async Task Adding_a_repository_the_solution_already_has_changes_nothing()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", null,
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/cronus-dk/core", "core")));

        // Same repository, spelled with the .git suffix - identity is provider
        // plus normalised URL, so a retry settles instead of duplicating.
        await svc.AddRepositoryAsync(
            id, new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/cronus-dk/core.git", "core"));

        var loaded = await svc.GetProjectAsync(id);
        loaded!.Repositories.Should().ContainSingle();
    }

    [Fact]
    public async Task Adding_a_repository_refuses_a_url_the_provider_does_not_serve()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S"));

        var act = () => svc.AddRepositoryAsync(
            id, new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://gitlab.com/cronus-dk/core", "core"));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("Url");
    }

    // --- One solution per repository (#1200) --------------------------------

    private static ProjectRepositoryInput Repo(string url) => new(RepositoryProvider.GitHub, url, "");

    private const string ClaimedByCronus =
        "This repository already belongs to the solution CRONUS A/S. A repository can only belong to one solution, so remove it from CRONUS A/S first.";

    [Theory]
    [InlineData("https://github.com/cronus-dk/core")]
    [InlineData("https://github.com/cronus-dk/core.git")]
    [InlineData("https://github.com/Cronus-DK/Core/")]
    public async Task Adding_a_repository_another_solution_has_is_refused_naming_it(string url)
    {
        var svc = Svc(_db.NewContext());
        await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Repo("https://github.com/cronus-dk/core")));
        var other = await svc.CreateProjectAsync(NewInput("CRONUS Retail", "dk", null, Repo("https://github.com/cronus-dk/retail")));

        var act = () => Svc(_db.NewContext()).AddRepositoryAsync(other, Repo(url));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().Equal(new Dictionary<string, string> { ["Url"] = ClaimedByCronus });
        (await _db.NewContext().OeProjectRepositories.CountAsync(r => r.ProjectId == other)).Should().Be(1);
    }

    [Fact]
    public async Task Saving_a_repository_another_solution_has_is_refused_under_its_row()
    {
        var svc = Svc(_db.NewContext());
        await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Repo("https://github.com/cronus-dk/core")));
        var other = await svc.CreateProjectAsync(NewInput("CRONUS Retail", "dk", null, Repo("https://github.com/cronus-dk/retail")));

        var act = () => Svc(_db.NewContext()).UpdateProjectAsync(other, NewInput("CRONUS Retail", "dk", null,
            Repo("https://github.com/cronus-dk/retail"), Repo("https://github.com/CRONUS-DK/core.git")));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().Equal(new Dictionary<string, string> { ["Repositories[1].Url"] = ClaimedByCronus });
    }

    [Fact]
    public async Task Changing_a_repository_url_to_one_another_solution_has_is_refused()
    {
        var svc = Svc(_db.NewContext());
        await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Repo("https://github.com/cronus-dk/core")));
        var other = await svc.CreateProjectAsync(NewInput("CRONUS Retail", "dk", null, Repo("https://github.com/cronus-dk/retail")));

        var act = () => Svc(_db.NewContext()).UpdateProjectAsync(other, NewInput("CRONUS Retail", "dk", null,
            Repo("https://github.com/cronus-dk/core")));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("Repositories[0].Url");
    }

    [Fact]
    public async Task Creating_a_solution_with_a_repository_another_solution_has_is_refused()
    {
        var svc = Svc(_db.NewContext());
        await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Repo("https://github.com/cronus-dk/core")));

        var act = () => Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS Retail", "dk", null,
            Repo("https://github.com/cronus-dk/core.git")));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().Equal(new Dictionary<string, string> { ["Repositories[0].Url"] = ClaimedByCronus });
        (await _db.NewContext().OeProjects.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_deleted_solution_does_not_keep_its_repository()
    {
        var svc = Svc(_db.NewContext());
        var gone = await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Repo("https://github.com/cronus-dk/core")));
        var other = await svc.CreateProjectAsync(NewInput("CRONUS Retail", "dk", null, Repo("https://github.com/cronus-dk/retail")));
        await svc.SoftDeleteProjectAsync(gone);

        await Svc(_db.NewContext()).AddRepositoryAsync(other, Repo("https://github.com/cronus-dk/core"));

        (await _db.NewContext().OeProjectRepositories.CountAsync(r => r.ProjectId == other)).Should().Be(2);
    }

    [Fact]
    public async Task A_pair_that_already_shares_a_repository_keeps_saving_until_the_row_changes()
    {
        var svc = Svc(_db.NewContext());
        await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", null, Repo("https://github.com/cronus-dk/core")));
        var other = await svc.CreateProjectAsync(NewInput("CRONUS Retail", "dk", null, Repo("https://github.com/cronus-dk/retail")));
        // Shared before the rule existed - written past the service, the way old data is.
        await using (var seed = _db.NewContext())
        {
            seed.OeProjectRepositories.Add(new OeProjectRepository
            {
                OrganizationId = TestDb.DefaultOrgId,
                ProjectId = other,
                Provider = RepositoryProvider.GitHub,
                Url = "https://github.com/cronus-dk/core",
                DisplayName = "core",
            });
            await seed.SaveChangesAsync();
        }

        // An unrelated edit, with the shared row re-spelled cosmetically, still saves.
        await Svc(_db.NewContext()).UpdateProjectAsync(other, NewInput("CRONUS Retail Renamed", "dk", null,
            Repo("https://github.com/cronus-dk/retail"), Repo("https://github.com/cronus-dk/core.git")));
        (await _db.NewContext().OeProjects.SingleAsync(p => p.Id == other)).Name.Should().Be("CRONUS Retail Renamed");

        // Taking the shared row away and putting it back is a change, and is refused.
        await Svc(_db.NewContext()).UpdateProjectAsync(other, NewInput("CRONUS Retail Renamed", "dk", null,
            Repo("https://github.com/cronus-dk/retail")));
        var act = () => Svc(_db.NewContext()).UpdateProjectAsync(other, NewInput("CRONUS Retail Renamed", "dk", null,
            Repo("https://github.com/cronus-dk/retail"), Repo("https://github.com/cronus-dk/core")));
        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("Repositories[1].Url");
    }

    [Fact]
    public async Task A_repository_on_a_private_solution_is_refused_without_naming_it()
    {
        var colleague = await SeedColleagueAsync(gitHubLinked: false);
        var hidden = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS Secret", "dk", null, Repo("https://github.com/cronus-dk/core")));
        await using (var ctx = _db.NewContext())
        {
            await ctx.OeProjects.Where(p => p.Id == hidden).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Visibility, ProjectVisibility.Private)
                .SetProperty(p => p.CreatedByUserId, (int?)colleague));
        }
        var mine = await Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS Retail", "dk", null, Repo("https://github.com/cronus-dk/retail")));

        var act = () => Svc(_db.NewContext()).AddRepositoryAsync(mine, Repo("https://github.com/cronus-dk/core"));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors["Url"].Should().Be(
                "This repository already belongs to another solution. A repository can only belong to one solution, so ask an Admin to remove it from the other one first.");
    }

    [Fact]
    public async Task A_repository_on_another_organisations_solution_is_not_claimed()
    {
        await using (var ctx = _db.NewContext())
        {
            ctx.OeProjects.Add(new OeProject
            {
                OrganizationId = TestDb.OtherOrgId,
                Name = "CRONUS A/S",
                DefaultArtifactCountry = "dk",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Repositories =
                [
                    new OeProjectRepository
                    {
                        OrganizationId = TestDb.OtherOrgId,
                        Provider = RepositoryProvider.GitHub,
                        Url = "https://github.com/cronus-dk/core",
                        DisplayName = "core",
                    },
                ],
            });
            await ctx.SaveChangesAsync();
        }

        var act = () => Svc(_db.NewContext()).CreateProjectAsync(NewInput("CRONUS A/S", "dk", null,
            Repo("https://github.com/cronus-dk/core")));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Create_rejects_a_blank_country()
    {
        // The country is required: builds compile against its base symbols and
        // there's no org-wide fallback anymore.
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var act = () => svc.CreateProjectAsync(NewInput("Acme", country: null));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("DefaultArtifactCountry");
    }

    [Fact]
    public async Task Create_rejects_blank_name()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var act = () => svc.CreateProjectAsync(NewInput(name: "   "));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Name");
    }

    [Theory]
    [InlineData(RepositoryProvider.AzureDevOps, "https://github.com/acme/core")]
    [InlineData(RepositoryProvider.GitHub, "https://dev.azure.com/acme/bc/_git/core")]
    [InlineData(RepositoryProvider.GitHub, "http://github.com/acme/core")] // not https
    [InlineData(RepositoryProvider.GitHub, "not-a-url")]
    public async Task Create_rejects_provider_url_mismatch(RepositoryProvider provider, string url)
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var act = () => svc.CreateProjectAsync(NewInput("Acme", "dk", null,
            new ProjectRepositoryInput(provider, url, "Repo")));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("Repositories[0].Url");
    }

    [Fact]
    public async Task Create_rejects_duplicate_active_name()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        await svc.CreateProjectAsync(NewInput("Acme"));

        var act = () => svc.CreateProjectAsync(NewInput("acme")); // case-insensitive clash

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Name");
    }

    [Fact]
    public async Task Create_stamps_the_acting_user_as_owner()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S"));

        (await svc.GetProjectAsync(id))!.CreatedByUserId.Should().Be(OwnerUserId);
    }

    // ── Access chosen while creating ──────────────────────────────────────

    /// <summary>
    /// The level is part of making a solution, not a correction applied afterwards. A
    /// Public solution is managed by everyone in the organisation, so a create that
    /// landed Public and was narrowed a moment later would put a customer's Business
    /// Central connection in front of the whole company for that moment.
    /// </summary>
    [Fact]
    public async Task A_solution_is_created_at_the_level_and_teams_it_was_given()
    {
        var teamId = await SeedTeamAsync("Nordics");

        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(
            NewInput("CRONUS A/S"),
            new ProjectAccessSettings(ProjectVisibility.Private, new[] { teamId }));

        await using var verify = _db.NewContext();
        (await verify.OeProjects.AsNoTracking().SingleAsync(p => p.Id == id))
            .Visibility.Should().Be(ProjectVisibility.Private);
        (await verify.OeProjectTeams.AsNoTracking().Where(t => t.ProjectId == id).Select(t => t.TeamId).ToListAsync())
            .Should().Equal(teamId);
    }

    /// <summary>
    /// The invariant holds at creation too, and it holds atomically: a refused level
    /// leaves no solution behind for somebody to find at the wrong one.
    /// </summary>
    [Fact]
    public async Task A_narrowed_level_with_no_team_creates_nothing_at_all()
    {
        await using var ctx = _db.NewContext();
        var act = () => Svc(ctx).CreateProjectAsync(
            NewInput("CRONUS A/S"),
            new ProjectAccessSettings(ProjectVisibility.ReadOnly, Array.Empty<int>()));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("Teams");

        await using var verify = _db.NewContext();
        (await verify.OeProjects.AsNoTracking().CountAsync(p => p.Name == "CRONUS A/S"))
            .Should().Be(0, "the level was refused, so there is no solution at the wrong one");
    }

    /// <summary>A caller that says nothing about the level gets the default, as before.</summary>
    [Fact]
    public async Task A_create_that_names_no_level_is_public_with_no_teams()
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("CRONUS A/S"));

        await using var verify = _db.NewContext();
        (await verify.OeProjects.AsNoTracking().SingleAsync(p => p.Id == id))
            .Visibility.Should().Be(ProjectVisibility.Public);
        (await verify.OeProjectTeams.AsNoTracking().CountAsync(t => t.ProjectId == id)).Should().Be(0);
    }

    private async Task<int> SeedTeamAsync(string name)
    {
        await using var ctx = _db.NewContext();
        var team = new Team
        {
            OrganizationId = TestDb.DefaultOrgId, Name = name,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        ctx.Teams.Add(team);
        await ctx.SaveChangesAsync();
        return team.Id;
    }

    [Fact]
    public async Task A_stranger_updates_a_public_project_but_never_deletes_one_and_neither_once_narrowed()
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("CRONUS A/S"));

        // A different signed-in user who is neither the owner nor an Admin.
        const int strangerId = 9200;
        await using (var seed = _db.NewContext())
        {
            seed.Users.Add(new User
            {
                Id = strangerId,
                OrganizationId = TestDb.DefaultOrgId,
                Email = "stranger@example.com",
                PasswordHash = "x",
                DisplayName = "Stranger",
                Role = UserRole.User,
                Status = UserStatus.Active,
                CreatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }
        _db.OrgContext.CurrentUserId = strangerId;
        try
        {
            // The project is Public, which is open both ways: a stranger to it manages
            // it like anyone else in the organisation. Ending it is the carve-out.
            await using (var ctx2 = _db.NewContext())
            {
                await Svc(ctx2).UpdateProjectAsync(id, NewInput("CRONUS A/S"));

                var delete = () => Svc(ctx2).SoftDeleteProjectAsync(id);
                await delete.Should().ThrowAsync<ProjectAccessDeniedException>();
            }

            // Narrowed, both are refused: Read-only reserves writing for the teams.
            await using (var narrow = _db.NewContext())
            {
                (await narrow.OeProjects.SingleAsync(p => p.Id == id)).Visibility = ProjectVisibility.ReadOnly;
                await narrow.SaveChangesAsync();
            }

            await using (var ctx3 = _db.NewContext())
            {
                var svc = Svc(ctx3);

                var update = () => svc.UpdateProjectAsync(id, NewInput("CRONUS A/S"));
                await update.Should().ThrowAsync<ProjectAccessDeniedException>();

                var delete = () => svc.SoftDeleteProjectAsync(id);
                await delete.Should().ThrowAsync<ProjectAccessDeniedException>();
            }
        }
        finally
        {
            _db.OrgContext.CurrentUserId = OwnerUserId;
        }
    }

    [Fact]
    public async Task An_org_admin_can_manage_a_project_they_do_not_own()
    {
        await using var ctx = _db.NewContext();
        var id = await Svc(ctx).CreateProjectAsync(NewInput("CRONUS A/S"));

        const int adminId = 9300;
        await using (var seed = _db.NewContext())
        {
            seed.Users.Add(new User
            {
                Id = adminId,
                OrganizationId = TestDb.DefaultOrgId,
                Email = "admin@example.com",
                PasswordHash = "x",
                DisplayName = "Admin",
                Role = UserRole.Admin,
                Status = UserStatus.Active,
                CreatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }
        _db.OrgContext.CurrentUserId = adminId;
        try
        {
            await using var ctx2 = _db.NewContext();
            var svc = Svc(ctx2);

            var update = () => svc.UpdateProjectAsync(id, NewInput("CRONUS Renamed"));
            await update.Should().NotThrowAsync();
            (await svc.CanManageAsync(id)).Should().BeTrue();
        }
        finally
        {
            _db.OrgContext.CurrentUserId = OwnerUserId;
        }
    }

    /// <summary>
    /// The short name is what the generator puts in extension names when the
    /// customer's own name is too long for one. It round-trips, and blanking it
    /// stores nothing rather than an empty string, so "no abbreviation" reads the
    /// same however it was reached. See <c>.design/customer-naming.md</c>.
    /// </summary>
    [Fact]
    public async Task Create_and_update_persist_the_short_name()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var id = await svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", "CRO"));
        (await svc.GetProjectAsync(id))!.ShortName.Should().Be("CRO");

        await svc.UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", "  CRN  "));
        (await svc.GetProjectAsync(id))!.ShortName.Should().Be("CRN", "it is stored as typed, trimmed");

        await svc.UpdateProjectAsync(id, NewInput("CRONUS A/S", "dk", "   "));
        (await svc.GetProjectAsync(id))!.ShortName.Should().BeNull(
            "a blank abbreviation means the full name is used, and that is one state, not two");
    }

    [Fact]
    public async Task A_short_name_longer_than_the_generator_accepts_is_refused_inline()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var act = () => svc.CreateProjectAsync(NewInput("CRONUS A/S", "dk", new string('x', 51)));

        var ex = (await act.Should().ThrowAsync<PlanValidationException>()).Which;
        ex.Errors.Should().ContainKey("ShortName");
    }

    [Fact]
    public async Task Update_replaces_repository_set()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("Acme", "dk", null,
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/acme/old", "Old")));

        await svc.UpdateProjectAsync(id, new ProjectInput("Acme Renamed", null, "w1", new[]
        {
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/acme/new", "New"),
        }));

        var loaded = await svc.GetProjectAsync(id);
        loaded!.Name.Should().Be("Acme Renamed");
        loaded.DefaultArtifactCountry.Should().Be("w1");
        loaded.Repositories.Should().ContainSingle().Which.DisplayName.Should().Be("New");

        await using var verify = _db.NewContext();
        var orphanRepos = await verify.OeProjectRepositories.CountAsync(r => r.Url.Contains("old"));
        orphanRepos.Should().Be(0, "the replaced repo rows are removed, not left dangling");
    }

    [Fact]
    public async Task SoftDelete_hides_project_from_list_and_frees_the_name()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("Acme"));

        await svc.SoftDeleteProjectAsync(id);

        (await svc.ListProjectsAsync()).Should().BeEmpty();
        (await svc.GetProjectAsync(id)).Should().BeNull();
        // The soft-delete filter on the unique index frees the name for reuse.
        var act = () => svc.CreateProjectAsync(NewInput("Acme"));
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task ListProjectReleases_returns_releases_linked_via_import_jobs()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var projectId = await svc.CreateProjectAsync(NewInput("Acme"));

        // A project release + the import job that links it back to the project.
        await using (var seed = _db.NewContext())
        {
            var rel = new OeRelease
            {
                OrganizationId = TestDb.DefaultOrgId,
                Label = "Acme on BC 26.0",
                Kind = "project",
                Status = "ready",
                ImportedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            seed.OeReleases.Add(rel);
            await seed.SaveChangesAsync();
            seed.OeImportJobs.Add(new OeImportJob
            {
                OrganizationId = TestDb.DefaultOrgId,
                ReleaseId = rel.Id,
                ProjectId = projectId,
                Kind = "project_build",
                Status = "completed",
                CreatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var releases = await svc.ListProjectReleasesAsync(projectId);
        releases.Should().ContainSingle().Which.Label.Should().Be("Acme on BC 26.0");
    }

    [Fact]
    public async Task AddSupplementalSymbols_persists_and_lists_with_size()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("Acme"));

        await svc.AddSupplementalSymbolsAsync(id, new[]
        {
            new SupplementalSymbolUpload("Continia_Document Capture_12.0.0.0.app", new byte[] { 1, 2, 3, 4 }),
        });

        var rows = await svc.ListSupplementalSymbolsAsync(id);
        rows.Should().ContainSingle();
        rows[0].FileName.Should().Be("Continia_Document Capture_12.0.0.0.app");
        rows[0].ContentLength.Should().Be(4);
    }

    /// <summary>
    /// Symbol packages are stored blobs, so an organisation at its storage quota can't
    /// add more, as with every other upload (#1580).
    /// </summary>
    [Fact]
    public async Task AddSupplementalSymbols_is_refused_once_the_organisation_is_over_its_storage_quota()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("CRONUS"));
        await SetDefaultStorageQuotaAsync(0);
        try
        {
            _db.NewQuotaGuard(ctx).Invalidate(TestDb.DefaultOrgId);

            var act = () => svc.AddSupplementalSymbolsAsync(id, new[] { new SupplementalSymbolUpload("Dep.app", new byte[] { 1 }) });

            (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("storage");
            (await svc.ListSupplementalSymbolsAsync(id)).Should().BeEmpty();
        }
        finally
        {
            await SetDefaultStorageQuotaAsync(null);
            _db.NewQuotaGuard(ctx).Invalidate(TestDb.DefaultOrgId);
        }
    }

    private async Task SetDefaultStorageQuotaAsync(int? megabytes)
    {
        await using var ctx = _db.NewContext();
        var row = await ctx.SystemSettings.FirstOrDefaultAsync(s => s.Id == 1);
        if (row is null)
        {
            row = new SystemSettings { Id = 1 };
            ctx.SystemSettings.Add(row);
        }
        row.DefaultStorageQuotaMb = megabytes;
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task AddSupplementalSymbols_replaces_same_named_package()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("Acme"));

        await svc.AddSupplementalSymbolsAsync(id, new[] { new SupplementalSymbolUpload("Dep.app", new byte[] { 1 }) });
        await svc.AddSupplementalSymbolsAsync(id, new[] { new SupplementalSymbolUpload("Dep.app", new byte[] { 9, 9, 9 }) });

        var rows = await svc.ListSupplementalSymbolsAsync(id);
        rows.Should().ContainSingle("a re-upload of the same name replaces, not duplicates");
        rows[0].ContentLength.Should().Be(3, "the latest upload wins");
    }

    /// <summary>
    /// The same package re-uploaded with its name in another case replaces the first
    /// (#1263): two rows would hand every build the same app id and version twice.
    /// </summary>
    [Fact]
    public async Task AddSupplementalSymbols_replaces_a_package_whose_name_differs_only_in_case()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("CRONUS"));

        await svc.AddSupplementalSymbolsAsync(id, new[] { new SupplementalSymbolUpload("Dep.app", new byte[] { 1 }) });
        await svc.AddSupplementalSymbolsAsync(id, new[] { new SupplementalSymbolUpload("dep.APP", new byte[] { 9, 9, 9 }) });

        var rows = await svc.ListSupplementalSymbolsAsync(id);
        var row = rows.Should().ContainSingle("a re-upload in another case replaces, not duplicates").Subject;
        row.FileName.Should().Be("dep.APP", "the latest upload's name is kept");
        row.ContentLength.Should().Be(3);
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("")]
    public async Task AddSupplementalSymbols_rejects_non_app(string fileName)
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("Acme"));

        var act = () => svc.AddSupplementalSymbolsAsync(id, new[] { new SupplementalSymbolUpload(fileName, new byte[] { 1 }) });

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Symbols");
    }

    [Fact]
    public async Task AddSupplementalSymbols_rejects_empty_upload_list()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("Acme"));

        var act = () => svc.AddSupplementalSymbolsAsync(id, Array.Empty<SupplementalSymbolUpload>());

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Symbols");
    }

    [Fact]
    public async Task DeleteSupplementalSymbol_removes_only_the_targeted_row()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("Acme"));
        await svc.AddSupplementalSymbolsAsync(id, new[]
        {
            new SupplementalSymbolUpload("A.app", new byte[] { 1 }),
            new SupplementalSymbolUpload("B.app", new byte[] { 2 }),
        });
        var rows = await svc.ListSupplementalSymbolsAsync(id);

        await svc.DeleteSupplementalSymbolAsync(id, rows.Single(r => r.FileName == "A.app").Id);

        (await svc.ListSupplementalSymbolsAsync(id)).Should().ContainSingle().Which.FileName.Should().Be("B.app");
    }

    [Fact]
    public async Task Create_with_repos_warms_the_discovery_cache()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        var id = await svc.CreateProjectAsync(NewInput("Acme")); // NewInput seeds one repo

        _discoveryQueue.IsInFlight(id).Should().BeTrue("a project created with repositories warms its discovery cache in the background");
    }

    [Fact]
    public async Task Update_with_repos_warms_the_discovery_cache()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        var id = await svc.CreateProjectAsync(NewInput("Acme"));
        // The create already enqueued; clear it so we observe the update's own warm.
        _discoveryQueue.Complete(id);

        await svc.UpdateProjectAsync(id, new ProjectInput("Acme", null, "dk", new[]
        {
            new ProjectRepositoryInput(RepositoryProvider.GitHub, "https://github.com/acme/new", "New"),
        }));

        _discoveryQueue.IsInFlight(id).Should().BeTrue("changing the repo set re-warms the discovery cache");
    }

    [Fact]
    public async Task Projects_from_another_org_are_invisible()
    {
        // Insert a project owned by the other org directly (write filters don't
        // apply); the org-scoped read must not surface it.
        await using (var seed = _db.NewContext())
        {
            seed.OeProjects.Add(new OeProject
            {
                OrganizationId = TestDb.OtherOrgId,
                Name = "Other Co",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);
        (await svc.ListProjectsAsync()).Should().BeEmpty("the query filter scopes to the acting org");
    }

    /// <summary>
    /// Issue #702: the name pre-check reads before the save writes. Held open on a
    /// repeatable-read snapshot from before the clashing project existed, the
    /// pre-check passes and the case-insensitive unique index catches the save —
    /// which must still surface as the inline Name error, not a 500.
    /// </summary>
    [Fact]
    public async Task Create_translates_a_lost_name_race_into_the_Name_field_error()
    {
        await using var ctx = _db.NewContext();
        var svc = Svc(ctx);

        await using var tx = await ctx.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead);
        // Any read fixes the snapshot; from here this connection cannot see
        // rows another session commits.
        await ctx.OeProjects.AsNoTracking().AnyAsync(p => p.Name == "anything");

        // Another user wins the race on a separate connection.
        await using (var other = _db.NewContext())
        {
            await Svc(other).CreateProjectAsync(NewInput("CRONUS A/S"));
        }

        var act = () => svc.CreateProjectAsync(NewInput("CRONUS A/S"));

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("Name");
    }
}
