using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ALDevToolbox.Services.Migration;

/// <summary>
/// The Azure DevOps calls that lock a migrated repository (issue #1829): the
/// same steps as the PowerShell script Admins ran by hand, through the REST API.
/// Graph and identity calls go to <see cref="VsspsHost"/>, Azure DevOps's own
/// identity host; everything else to <see cref="AzureDevOpsProject.Host"/>. Both
/// are fixed, so the Admin's token never goes anywhere else.
/// </summary>
public sealed partial class AzureDevOpsClient
{
    /// <summary>Azure DevOps's host for the graph and identity APIs.</summary>
    public const string VsspsHost = "vssps.dev.azure.com";

    /// <summary>
    /// The Git Repositories security namespace, as Microsoft's namespace reference
    /// gives it. A wrong id is not refused but answered 500 (TF205045), #1854.
    /// </summary>
    public const string GitRepositoriesNamespace = "2e9eb7ed-3c0a-47d4-87c1-0ffdd275fd87";

    /// <summary>The graph API's version: it is still a preview in 7.1.</summary>
    private const string GraphApiVersion = "7.1-preview.1";

    /// <summary>
    /// For each of <paramref name="securityTokens"/>, whether the token's owner
    /// holds every bit of <paramref name="permissions"/> in the Git Repositories namespace.
    /// </summary>
    public async Task<IReadOnlyList<bool>> HasPermissionsAsync(
        AzureDevOpsProject project, IReadOnlyList<string> securityTokens, int permissions, string token, string scope,
        CancellationToken ct = default)
    {
        // The batch evaluation, one entry per token, so nothing depends on how
        // a delimited query value is split.
        var path = $"/{Uri.EscapeDataString(project.Organization)}/_apis/security/permissionevaluationbatch?api-version={ApiVersion}";
        var payload = new
        {
            alwaysAllowAdministrators = false,
            evaluations = securityTokens.Select(t => new { securityNamespaceId = GitRepositoriesNamespace, token = t, permissions }).ToList(),
        };
        var body = await SendAsync<EvaluationBatch>(HttpMethod.Post, new Uri(path, UriKind.Relative), payload, token, scope,
            "check your permissions on the repositories", project, ct);
        var answers = body?.Evaluations ?? [];
        var result = new List<bool>(securityTokens.Count);
        foreach (var asked in securityTokens)
        {
            // Matched by token, not position: a missing answer is a refusal to guess.
            var answer = answers.FirstOrDefault(e => string.Equals(e.Token, asked, StringComparison.OrdinalIgnoreCase));
            if (answer?.Value is not { } allowed)
            {
                throw new AzureDevOpsApiException(AzureDevOpsFailure.Unavailable,
                    "Azure DevOps answered the permission check with something unexpected. Try again in a moment.");
            }
            result.Add(allowed);
        }
        return result;
    }

    /// <summary>The graph descriptor of the project with id <paramref name="projectId"/>.</summary>
    public async Task<string> GetScopeDescriptorAsync(
        AzureDevOpsProject project, string projectId, string token, string scope, CancellationToken ct = default)
    {
        var uri = Vssps(project, $"_apis/graph/descriptors/{Uri.EscapeDataString(projectId)}?api-version={GraphApiVersion}");
        var body = await SendAsync<SingleValue>(HttpMethod.Get, uri, null, token, scope, "look up the project", project, ct);
        return string.IsNullOrWhiteSpace(body?.Value)
            ? throw new AzureDevOpsApiException(AzureDevOpsFailure.Unavailable,
                "Azure DevOps answered the project lookup with something unexpected. Try again in a moment.")
            : body.Value;
    }

    /// <summary>Every group in the project with graph descriptor <paramref name="scopeDescriptor"/>, teams included.</summary>
    public Task<IReadOnlyList<AzureDevOpsSubject>> ListGroupsAsync(
        AzureDevOpsProject project, string scopeDescriptor, string token, string scope, CancellationToken ct = default) =>
        ListSubjectsAsync(project, $"_apis/graph/groups?scopeDescriptor={Uri.EscapeDataString(scopeDescriptor)}", token, scope,
            "list the project's groups", ct);

    /// <summary>
    /// The organisation's service identities: the Build Service accounts that
    /// pipelines push as are among them.
    /// </summary>
    public Task<IReadOnlyList<AzureDevOpsSubject>> ListServiceIdentitiesAsync(
        AzureDevOpsProject project, string token, string scope, CancellationToken ct = default) =>
        ListSubjectsAsync(project, "_apis/graph/users?subjectTypes=svc", token, scope, "list the build service accounts", ct);

    /// <summary>
    /// The identity descriptors (the form the security API wants) of the subjects
    /// with graph descriptors <paramref name="subjectDescriptors"/>, by graph descriptor.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ResolveIdentityDescriptorsAsync(
        AzureDevOpsProject project, IReadOnlyList<string> subjectDescriptors, string token, string scope, CancellationToken ct = default)
    {
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        // Small batches keep the address well under any URL limit.
        foreach (var batch in subjectDescriptors.Chunk(40))
        {
            var uri = Vssps(project,
                $"_apis/identities?subjectDescriptors={Uri.EscapeDataString(string.Join(",", batch))}&queryMembership=None&api-version={ApiVersion}");
            var body = await SendAsync<ValueList<IdentityItem>>(HttpMethod.Get, uri, null, token, scope, "look up the groups' identities", project, ct);
            foreach (var identity in body?.Value ?? [])
            {
                if (!string.IsNullOrWhiteSpace(identity.SubjectDescriptor) && !string.IsNullOrWhiteSpace(identity.Descriptor))
                {
                    resolved[identity.SubjectDescriptor] = identity.Descriptor;
                }
            }
        }
        return resolved;
    }

    /// <summary>
    /// Denies <paramref name="deny"/> to each of <paramref name="identityDescriptors"/>
    /// on <paramref name="securityToken"/>, merged with whatever they already have.
    /// </summary>
    public async Task DenyAsync(
        AzureDevOpsProject project, string securityToken, IReadOnlyList<string> identityDescriptors, int deny, string token,
        string scope, CancellationToken ct = default)
    {
        var path = $"/{Uri.EscapeDataString(project.Organization)}/_apis/accesscontrolentries/{GitRepositoriesNamespace}?api-version={ApiVersion}";
        var payload = new
        {
            token = securityToken,
            merge = true,
            accessControlEntries = identityDescriptors
                .Select(d => new { descriptor = d, allow = 0, deny, extendedInfo = new { } })
                .ToList(),
        };
        await SendAsync<JsonElement>(HttpMethod.Post, new Uri(path, UriKind.Relative), payload, token, scope,
            "change the repository's permissions", project, ct);
    }

    /// <summary>Renames the repository with id <paramref name="repositoryId"/> to <paramref name="name"/>.</summary>
    public async Task RenameRepositoryAsync(
        AzureDevOpsProject project, string repositoryId, string name, string token, string scope, CancellationToken ct = default)
    {
        var path = $"/{Uri.EscapeDataString(project.Organization)}/{Uri.EscapeDataString(project.Project)}"
            + $"/_apis/git/repositories/{Uri.EscapeDataString(repositoryId)}?api-version={ApiVersion}";
        await SendAsync<JsonElement>(HttpMethod.Patch, new Uri(path, UriKind.Relative), new { name }, token, scope,
            "rename the repository", project, ct);
    }

    private async Task<IReadOnlyList<AzureDevOpsSubject>> ListSubjectsAsync(
        AzureDevOpsProject project, string pathAndQuery, string token, string scope, string what, CancellationToken ct)
    {
        var subjects = new List<AzureDevOpsSubject>();
        string? continuation = null;
        // A guard against a server that keeps handing out the same page.
        for (var page = 0; page < 100; page++)
        {
            var uri = Vssps(project, pathAndQuery
                + (continuation is null ? string.Empty : $"&continuationToken={Uri.EscapeDataString(continuation)}")
                + $"&api-version={GraphApiVersion}");
            var (body, next) = await SendWithContinuationAsync<ValueList<SubjectItem>>(uri, token, scope, what, project, ct);
            subjects.AddRange((body?.Value ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s.Descriptor))
                .Select(s => new AzureDevOpsSubject(s.Descriptor!, s.PrincipalName ?? s.DisplayName ?? s.Descriptor!, s.DisplayName, s.Domain)));
            if (string.IsNullOrEmpty(next) || next == continuation) break;
            continuation = next;
        }
        return subjects;
    }

    private static Uri Vssps(AzureDevOpsProject project, string pathAndQuery) =>
        new($"https://{VsspsHost}/{Uri.EscapeDataString(project.Organization)}/{pathAndQuery}");

    private async Task<T?> SendAsync<T>(
        HttpMethod method, Uri uri, object? payload, string token, string scope, string what, AzureDevOpsProject project,
        CancellationToken ct)
    {
        var (body, _) = await SendCoreAsync<T>(method, uri, payload, token, scope, what, project, ct);
        return body;
    }

    private Task<(T? Body, string? Continuation)> SendWithContinuationAsync<T>(
        Uri uri, string token, string scope, string what, AzureDevOpsProject project, CancellationToken ct) =>
        SendCoreAsync<T>(HttpMethod.Get, uri, null, token, scope, what, project, ct);

    /// <summary>
    /// One call, with the same reading of refusals as listing the repositories,
    /// but naming the scope this call needs so the Admin knows what to add.
    /// </summary>
    private async Task<(T? Body, string? Continuation)> SendCoreAsync<T>(
        HttpMethod method, Uri uri, object? payload, string token, string scope, string what, AzureDevOpsProject project,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (payload is not null) request.Content = JsonContent.Create(payload);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CallTimeout);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AzureDevOpsApiException(AzureDevOpsFailure.Unavailable,
                $"Azure DevOps did not answer in time when asked to {what}. Try again in a moment.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Could not reach Azure DevOps to {What} in {Project}.", what, project.DisplayName);
            throw new AzureDevOpsApiException(AzureDevOpsFailure.Unavailable,
                $"Could not reach Azure DevOps to {what}. Try again in a moment.", ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.NonAuthoritativeInformation
                || status is >= 300 and < 400)
            {
                throw new AzureDevOpsApiException(AzureDevOpsFailure.Unauthorized,
                    $"Azure DevOps would not let you {what}. Your token needs the {scope} scope (add one that has it under "
                    + "Account → Repository access), and you need permission to do that in the Azure DevOps project.");
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new AzureDevOpsApiException(AzureDevOpsFailure.NotFound,
                    $"Azure DevOps could not find what it needed to {what} in {project.DisplayName}.");
            }
            if (!response.IsSuccessStatusCode)
            {
                // Azure DevOps says why in the body; without it a 500 tells nobody anything.
                var reason = await ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
                _logger.LogWarning("Azure DevOps answered {Status} when asked to {What} in {Project}: {Reason}",
                    status, what, project.DisplayName, reason ?? "(no message)");
                throw new AzureDevOpsApiException(AzureDevOpsFailure.Unavailable, reason is null
                    ? $"Azure DevOps could not {what} (it answered {status}). Try again in a moment."
                    : $"Azure DevOps could not {what} (it answered {status}: {reason}). Try again in a moment.");
            }

            // The writes answer with what they changed, which nothing reads.
            if (typeof(T) == typeof(JsonElement)) return (default, null);

            var continuation = response.Headers.TryGetValues("X-MS-ContinuationToken", out var values)
                ? values.FirstOrDefault()
                : null;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                var body = await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: deadline.Token).ConfigureAwait(false);
                return (body, continuation);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Azure DevOps answered with something that is not JSON when asked to {What} in {Project}.", what, project.DisplayName);
                throw new AzureDevOpsApiException(AzureDevOpsFailure.Unavailable,
                    "Azure DevOps answered with something unexpected. Try again in a moment.", ex);
            }
        }
    }

    /// <summary>The <c>message</c> of an error answer, cut short, or null when there is none.</summary>
    private static async Task<string?> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var message = JsonSerializer.Deserialize<ErrorBody>(text)?.Message?.Trim();
            if (string.IsNullOrEmpty(message)) return null;
            return message.Length <= 300 ? message : message[..300] + "...";
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed class ValueList<T>
    {
        [JsonPropertyName("value")] public List<T>? Value { get; set; }
    }

    private sealed class EvaluationBatch
    {
        [JsonPropertyName("evaluations")] public List<Evaluation>? Evaluations { get; set; }
    }

    private sealed class Evaluation
    {
        [JsonPropertyName("token")] public string? Token { get; set; }
        [JsonPropertyName("value")] public bool? Value { get; set; }
    }

    /// <summary>The message Azure DevOps puts in the body of an error answer.</summary>
    private sealed class ErrorBody
    {
        [JsonPropertyName("message")] public string? Message { get; set; }
    }

    private sealed class SingleValue
    {
        [JsonPropertyName("value")] public string? Value { get; set; }
    }

    private sealed class SubjectItem
    {
        [JsonPropertyName("descriptor")] public string? Descriptor { get; set; }
        [JsonPropertyName("principalName")] public string? PrincipalName { get; set; }
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
        [JsonPropertyName("domain")] public string? Domain { get; set; }
    }

    private sealed class IdentityItem
    {
        [JsonPropertyName("descriptor")] public string? Descriptor { get; set; }
        [JsonPropertyName("subjectDescriptor")] public string? SubjectDescriptor { get; set; }
    }
}
