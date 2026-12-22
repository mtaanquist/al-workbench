using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Account;
using ALDevToolbox.Services.Migration;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Migration;

/// <summary>
/// Locking the moved Azure DevOps repositories after a migration (#1829): every
/// group in the project and every Build Service identity is denied write on each
/// repository, reading is left alone, and a missing scope, permission or free
/// name is said before anything is changed.
/// </summary>
public sealed class AzureDevOpsRepositoryLockerTests : IDisposable
{
    private const string ProjectId = "11111111-2222-3333-4444-555555555555";
    private static readonly AzureDevOpsProject Sales = new("cronus", "Sales");

    private static readonly AzureDevOpsRepository Base = Repository("r1", "cronus-base");
    private static readonly AzureDevOpsRepository Payroll = Repository("r2", "cronus-payroll");

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Every_project_group_and_build_service_is_denied_write_on_each_repository()
    {
        await SeedUserWithTokenAsync("my-ado-pat");
        var ado = new FakeAzureDevOps();

        var result = await NewLocker(ado).LockAsync(Sales, [Base, Payroll], rename: false, CancellationToken.None);

        result.Locked.Should().Equal("cronus-base", "cronus-payroll");
        result.Renamed.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();

        var denies = ado.Requests.Where(r => r.Method == HttpMethod.Post && r.Path.Contains("/_apis/accesscontrolentries/")).ToList();
        denies.Should().HaveCount(2);
        var first = JsonDocument.Parse(denies[0].Body!).RootElement;
        first.GetProperty("token").GetString().Should().Be($"repoV2/{ProjectId}/r1");
        first.GetProperty("merge").GetBoolean().Should().BeTrue("what the groups already had stays");
        var entries = first.GetProperty("accessControlEntries").EnumerateArray().ToList();
        entries.Select(e => e.GetProperty("descriptor").GetString()).Should().BeEquivalentTo(
            "Microsoft.TeamFoundation.Identity;contributors", "Microsoft.TeamFoundation.Identity;readers",
            "Microsoft.TeamFoundation.ServiceIdentity;build");
        entries.Should().AllSatisfy(e =>
        {
            e.GetProperty("deny").GetInt32().Should().Be(49404);
            e.GetProperty("allow").GetInt32().Should().Be(0);
        });
        (AzureDevOpsRepositoryLocker.DenyBits & AzureDevOpsRepositoryLocker.ManagePermissionsBit).Should()
            .Be(0, "keeping Manage permissions is what makes the lock reversible");
        (AzureDevOpsRepositoryLocker.DenyBits & 2).Should().Be(0, "reading and cloning stay as they are");

        ado.Requests.Where(r => r.Path.Contains("/_apis/graph/") || r.Path.Contains("/_apis/identities"))
            .Should().AllSatisfy(r => r.Host.Should().Be("vssps.dev.azure.com"));
        ado.Requests.Should().AllSatisfy(r => r.Authorization.Should().Be(":my-ado-pat"));
        ado.Requests.Should().NotContain(r => r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task Rename_moves_each_locked_repository_to_its_archived_name()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps();
        var archived = Repository("r3", "cronus-old-ARCHIVED");

        var result = await NewLocker(ado).LockAsync(Sales, [Base, archived], rename: true, CancellationToken.None);

        result.Renamed.Should().Equal("cronus-base");
        var renames = ado.Requests.Where(r => r.Method == HttpMethod.Patch).ToList();
        renames.Should().ContainSingle();
        renames[0].Path.Should().Be("/cronus/Sales/_apis/git/repositories/r1");
        JsonDocument.Parse(renames[0].Body!).RootElement.GetProperty("name").GetString().Should().Be("cronus-base-ARCHIVED");
        AzureDevOpsRepositoryLocker.ArchivedName("cronus-old-ARCHIVED").Should().Be("cronus-old-ARCHIVED");
    }

    [Fact]
    public async Task A_repository_the_person_cannot_manage_is_named_up_front_and_nothing_is_changed()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps { ManagePermissions = [true, false] };

        var blocker = await NewLocker(ado).CheckAsync(Sales, [Base, Payroll], rename: false, CancellationToken.None);

        blocker.Should().Contain("Manage permissions").And.Contain("cronus-payroll").And.NotContain("cronus-base,");
        ado.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_token_without_the_security_scope_is_told_which_scope_it_needs()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps { PermissionStatus = HttpStatusCode.Unauthorized };

        var blocker = await NewLocker(ado).CheckAsync(Sales, [Base], rename: false, CancellationToken.None);

        blocker.Should().Contain("Security (Manage)");
    }

    [Fact]
    public void The_git_repositories_namespace_is_the_one_azure_devops_has() =>
        // From Microsoft's namespace reference; a mistyped id answers 500 (#1854).
        AzureDevOpsClient.GitRepositoriesNamespace.Should().Be("2e9eb7ed-3c0a-47d4-87c1-0ffdd275fd87");

    [Fact]
    public async Task An_azure_devops_error_says_what_azure_devops_said()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps
        {
            PermissionStatus = HttpStatusCode.InternalServerError,
            PermissionError = """{"message":"VS402381: The token is not valid for this namespace.","typeKey":"InvalidTokenException"}""",
        };

        var blocker = await NewLocker(ado).CheckAsync(Sales, [Base], rename: false, CancellationToken.None);

        blocker.Should().Contain("500").And.Contain("VS402381: The token is not valid for this namespace.");
    }

    [Fact]
    public async Task The_permission_check_asks_once_per_repository_in_the_git_repositories_namespace()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps();

        (await NewLocker(ado).CheckAsync(Sales, [Base, Payroll], rename: false, CancellationToken.None)).Should().BeNull();

        var check = ado.Requests.Single(r => r.Path.EndsWith("/_apis/security/permissionevaluationbatch"));
        check.Method.Should().Be(HttpMethod.Post);
        check.Path.Should().Be("/cronus/_apis/security/permissionevaluationbatch");
        var evaluations = JsonNode.Parse(check.Body!)!["evaluations"]!.AsArray();
        evaluations.Select(e => e!["token"]!.GetValue<string>()).Should().Equal($"repoV2/{ProjectId}/r1", $"repoV2/{ProjectId}/r2");
        evaluations.Should().OnlyContain(e => e!["securityNamespaceId"]!.GetValue<string>() == AzureDevOpsClient.GitRepositoriesNamespace
            && e["permissions"]!.GetValue<int>() == AzureDevOpsRepositoryLocker.ManagePermissionsBit);
    }

    [Fact]
    public async Task A_token_without_graph_access_is_told_which_scope_it_needs()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps { GraphStatus = HttpStatusCode.Unauthorized };

        var blocker = await NewLocker(ado).CheckAsync(Sales, [Base], rename: false, CancellationToken.None);

        blocker.Should().Contain("Graph (Read)");
    }

    [Fact]
    public async Task A_rename_onto_a_name_already_taken_is_refused_up_front()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps { ExtraRepositories = ["cronus-base-ARCHIVED"] };

        var blocker = await NewLocker(ado).CheckAsync(Sales, [Base], rename: true, CancellationToken.None);

        blocker.Should().Contain("cronus-base-ARCHIVED already exists");
        (await NewLocker(ado).CheckAsync(Sales, [Base], rename: false, CancellationToken.None))
            .Should().BeNull("without the rename the name does not matter");
    }

    [Fact]
    public async Task A_rename_onto_a_moved_repository_that_keeps_its_name_is_refused_up_front()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps { ExtraRepositories = ["cronus-base-ARCHIVED"] };
        var alreadyArchived = Repository("x0", "cronus-base-ARCHIVED");

        var blocker = await NewLocker(ado).CheckAsync(Sales, [Base, alreadyArchived], rename: true, CancellationToken.None);

        blocker.Should().Contain("cronus-base-ARCHIVED already exists");
    }

    [Fact]
    public async Task A_rename_needs_the_rename_permission_too()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps { RenamePermissions = [false] };

        var blocker = await NewLocker(ado).CheckAsync(Sales, [Base], rename: true, CancellationToken.None);

        blocker.Should().Contain("Rename repository");
    }

    [Fact]
    public async Task A_repository_azure_devops_refuses_to_lock_is_a_warning_and_the_rest_are_still_locked()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps { RefuseDenyFor = "r1" };

        var result = await NewLocker(ado).LockAsync(Sales, [Base, Payroll], rename: true, CancellationToken.None);

        result.Locked.Should().Equal("cronus-payroll");
        result.Renamed.Should().Equal(["cronus-payroll"], "an unlocked repository is not renamed as if it were archived");
        result.Warnings.Should().ContainSingle().Which.Should().Contain("cronus-base").And.Contain("not locked");
    }

    [Fact]
    public async Task Nothing_is_locked_when_the_check_fails_at_run_time()
    {
        await SeedUserWithTokenAsync();
        var ado = new FakeAzureDevOps { ManagePermissions = [false] };

        var result = await NewLocker(ado).LockAsync(Sales, [Base], rename: false, CancellationToken.None);

        result.Locked.Should().BeEmpty();
        result.Warnings.Should().ContainSingle().Which.Should().StartWith("The Azure DevOps repositories were not locked");
        ado.Writes.Should().BeEmpty();
    }

    // --- helpers ------------------------------------------------------------

    private static AzureDevOpsRepository Repository(string id, string name) =>
        new(id, name, $"https://dev.azure.com/cronus/Sales/_git/{name}", $"https://dev.azure.com/cronus/Sales/_git/{name}",
            "main", 1, false, ProjectId);

    private AzureDevOpsRepositoryLocker NewLocker(FakeAzureDevOps ado) =>
        _db.NewAzureDevOpsRepositoryLocker(_db.NewContext(), ado);

    private async Task SeedUserWithTokenAsync(string token = "ado-pat")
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
        await new UserRepositoryTokenService(ctx, _db.OrgContext, NullLogger<UserRepositoryTokenService>.Instance, _db.DataProtectionProvider)
            .SaveTokenAsync(RepositoryProvider.AzureDevOps, token, clear: false);
    }

    /// <summary>Answers the Azure DevOps calls locking makes, and records each one.</summary>
    internal sealed class FakeAzureDevOps : HttpMessageHandler
    {
        public sealed record Call(HttpMethod Method, string Host, string Path, string Query, string? Body, string Authorization);

        public List<Call> Requests { get; } = [];

        /// <summary>The calls that change something: the permission check is a POST that only reads.</summary>
        public IEnumerable<Call> Writes => Requests.Where(r => r.Method != HttpMethod.Get && !r.Path.EndsWith("/_apis/security/permissionevaluationbatch"));
        public bool[]? ManagePermissions { get; init; }
        public bool[]? RenamePermissions { get; init; }
        public HttpStatusCode PermissionStatus { get; init; } = HttpStatusCode.OK;
        public string? PermissionError { get; init; }
        public HttpStatusCode GraphStatus { get; init; } = HttpStatusCode.OK;
        public string[] ExtraRepositories { get; init; } = [];
        public string? RefuseDenyFor { get; init; }
        public bool ThrowOnDeny { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var auth = Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!));
            Requests.Add(new Call(request.Method, uri.Host, uri.AbsolutePath, Uri.UnescapeDataString(uri.Query), body, auth));
            var path = uri.AbsolutePath;
            var query = Uri.UnescapeDataString(uri.Query);

            if (path.EndsWith("/_apis/security/permissionevaluationbatch"))
            {
                if (PermissionStatus != HttpStatusCode.OK) return Answer(PermissionStatus, PermissionError ?? "");
                var asked = JsonNode.Parse(body!)!["evaluations"]!.AsArray();
                var answer = asked[0]!["permissions"]!.GetValue<int>() == 1024 ? RenamePermissions : ManagePermissions;
                // Answered in reverse, as nothing promises the order.
                var evaluations = asked.Select((e, i) => new
                {
                    securityNamespaceId = e!["securityNamespaceId"]!.GetValue<string>(),
                    token = e["token"]!.GetValue<string>(),
                    permissions = e["permissions"]!.GetValue<int>(),
                    value = answer?[i] ?? true,
                }).Reverse();
                return Answer(HttpStatusCode.OK, JsonSerializer.Serialize(new { alwaysAllowAdministrators = false, evaluations }));
            }
            if (path.Contains("/_apis/graph/"))
            {
                if (GraphStatus != HttpStatusCode.OK) return Answer(GraphStatus, "");
                if (path.Contains("/graph/descriptors/")) return Answer(HttpStatusCode.OK, """{"value":"scp.sales"}""");
                if (path.EndsWith("/graph/groups"))
                {
                    query.Should().Contain("scopeDescriptor=scp.sales");
                    return Answer(HttpStatusCode.OK, """
                        {"value":[
                          {"descriptor":"vssgp.contributors","principalName":"[Sales]\\Contributors"},
                          {"descriptor":"vssgp.readers","principalName":"[Sales]\\Readers"}]}
                        """);
                }
                if (path.EndsWith("/graph/users"))
                {
                    return Answer(HttpStatusCode.OK, """
                        {"value":[
                          {"descriptor":"svc.build","principalName":"9a3c1d2e-0000-4000-8000-000000000001","domain":"Build","displayName":"Sales Build Service (cronus)"},
                          {"descriptor":"svc.other","principalName":"9a3c1d2e-0000-4000-8000-000000000002","domain":"AgentPool","displayName":"Some other service"}]}
                        """);
                }
            }
            if (path.Contains("/_apis/identities"))
            {
                var map = new Dictionary<string, string>
                {
                    ["vssgp.contributors"] = "Microsoft.TeamFoundation.Identity;contributors",
                    ["vssgp.readers"] = "Microsoft.TeamFoundation.Identity;readers",
                    ["svc.build"] = "Microsoft.TeamFoundation.ServiceIdentity;build",
                };
                var asked = query.Split("subjectDescriptors=")[1].Split('&')[0].Split(',');
                asked.Should().NotContain("svc.other", "only Build Service identities are locked out");
                return Answer(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    value = asked.Where(map.ContainsKey).Select(a => new { descriptor = map[a], subjectDescriptor = a }),
                }));
            }
            if (path.Contains("/_apis/accesscontrolentries/"))
            {
                if (ThrowOnDeny) throw new InvalidOperationException("Something nobody expected.");
                if (RefuseDenyFor is { } refused && body!.Contains($"/{refused}\"")) return Answer(HttpStatusCode.Forbidden, "");
                return Answer(HttpStatusCode.OK, """{"count":0,"value":[]}""");
            }
            if (request.Method == HttpMethod.Patch && path.Contains("/_apis/git/repositories/"))
            {
                return Answer(HttpStatusCode.OK, "{}");
            }
            if (path.EndsWith("/_apis/git/repositories"))
            {
                var listed = new[] { ("r1", "cronus-base"), ("r2", "cronus-payroll") }
                    .Concat(ExtraRepositories.Select((n, i) => ($"x{i}", n)));
                return Answer(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    value = listed.Select(r => new { id = r.Item1, name = r.Item2, defaultBranch = "refs/heads/main", project = new { id = ProjectId } }),
                }));
            }
            return Answer(HttpStatusCode.NotFound, "");
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
