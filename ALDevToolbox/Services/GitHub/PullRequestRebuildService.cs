using System.Text.Json;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>An open pull request on a solution repository, and how its newest build here went.</summary>
/// <param name="LastBuild">The newest build of this pull request for the repository's solution, or null when it has none.</param>
public sealed record RebuildablePullRequest(
    int Number,
    string Title,
    string AuthorLogin,
    string HtmlUrl,
    string HeadSha,
    RebuildablePullRequestBuild? LastBuild);

/// <param name="IsCurrentCommit">Whether the build was of the pull request's head as it is now.</param>
public sealed record RebuildablePullRequestBuild(
    string Status,
    DateTime StartedAt,
    DateTime? BuildingStartedAt,
    DateTime? FinishedAt,
    bool IsCurrentCommit);

/// <summary>
/// Builds a pull request again when its build never finished on GitHub: from
/// "Build again" on the Repositories list, and from a Re-run pressed on one of the
/// workbench's own checks on GitHub (<see cref="GitHubPullRequestBuildWorker"/>).
///
/// <para>Either way the pull request is read from GitHub again and goes through the
/// same reader as a webhook delivery (<see cref="GitHubPullRequestJobReader"/>), so a
/// pull request asked for again is built under exactly the rules of the delivery that
/// opened it: forks, the branch rule, "no extension changes" and the rest. Building it
/// stops whatever build of it is still running; a build of the same commit still
/// waiting for a worker steps aside when it starts. See
/// <c>.design/github-integration-phase2.md</c>, "Building a pull request again".</para>
/// </summary>
public sealed class PullRequestRebuildService
{
    /// <summary>The field key a refusal is reported under.</summary>
    public const string PullRequestField = "PullRequest";

    private readonly AppDbContext _db;
    private readonly ProjectAccess _access;
    private readonly GitHubConnectionService _connection;
    private readonly GitHubAppClient _github;
    private readonly GitHubWebhookQueue _queue;
    private readonly ILogger<PullRequestRebuildService> _logger;

    public PullRequestRebuildService(
        AppDbContext db,
        ProjectAccess access,
        GitHubConnectionService connection,
        GitHubAppClient github,
        GitHubWebhookQueue queue,
        ILogger<PullRequestRebuildService> logger)
    {
        _db = db;
        _access = access;
        _connection = connection;
        _github = github;
        _queue = queue;
        _logger = logger;
    }

    /// <summary>
    /// Which of <paramref name="repositoryIds"/> the caller may build pull requests of
    /// again: those on solutions they manage. Only decides what the Repositories list
    /// offers; <see cref="RebuildAsync"/> checks again.
    /// </summary>
    public async Task<HashSet<int>> RebuildableRepositoryIdsAsync(IReadOnlyCollection<int> repositoryIds, CancellationToken ct = default)
    {
        if (repositoryIds.Count == 0) return [];
        var snapshot = await _access.GetSnapshotAsync(ct);
        var manageable = await _db.OeProjects.AsNoTracking()
            .Where(ProjectAccess.ManageProjectPredicate(snapshot))
            .Where(p => p.DeletedAt == null)
            .Select(p => p.Id)
            .ToListAsync(ct);
        var ids = repositoryIds.ToList();
        return (await _db.OeProjectRepositories.AsNoTracking()
                .Where(r => ids.Contains(r.Id) && manageable.Contains(r.ProjectId))
                .Select(r => r.Id)
                .ToListAsync(ct))
            .ToHashSet();
    }

    /// <summary>
    /// The open pull requests on solution repository <paramref name="repositoryId"/>,
    /// each with its newest build here. For anyone who can see the solution.
    /// </summary>
    /// <exception cref="PlanValidationException">The repository or GitHub cannot be read, keyed <see cref="PullRequestField"/>.</exception>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public async Task<List<RebuildablePullRequest>> ListOpenAsync(int repositoryId, CancellationToken ct = default)
    {
        var (repository, installationId, owner, name) = await ResolveAsync(repositoryId, ct);
        await _access.EnsureCanViewAsync(repository.ProjectId, ct);

        var token = await _github.GetInstallationTokenAsync(installationId, ct);
        var pulls = await _github.ListOpenPullRequestsAsync(token, owner, name, ct);
        if (pulls.Count == 0) return [];

        var numbers = pulls.Select(p => p.Number).ToList();
        var builds = await _db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.ProjectId == repository.ProjectId
                        && b.Trigger == ProjectBuildTrigger.PullRequest
                        && b.PullRequestNumber != null && numbers.Contains(b.PullRequestNumber.Value)
                        // Builds from before the repository was recorded count for a
                        // solution's only repository, as the restart clean-up reads them.
                        && (b.HeadRepositoryId == repositoryId || b.HeadRepositoryId == null))
            .GroupBy(b => b.PullRequestNumber!.Value)
            .Select(g => g.OrderByDescending(b => b.Id).First())
            .Select(b => new { Number = b.PullRequestNumber!.Value, b.Status, b.StartedAt, b.BuildingStartedAt, b.FinishedAt, b.HeadSha })
            .ToListAsync(ct);
        var byNumber = builds.ToDictionary(b => b.Number);

        return pulls
            .Select(p => new RebuildablePullRequest(
                p.Number, p.Title, p.AuthorLogin, p.HtmlUrl, p.HeadSha,
                byNumber.TryGetValue(p.Number, out var b)
                    ? new RebuildablePullRequestBuild(
                        b.Status, b.StartedAt, b.BuildingStartedAt, b.FinishedAt,
                        string.Equals(b.HeadSha, p.HeadSha, StringComparison.OrdinalIgnoreCase))
                    : null))
            .ToList();
    }

    /// <summary>
    /// Builds pull request <paramref name="number"/> on solution repository
    /// <paramref name="repositoryId"/> again, at its head as GitHub has it now. For
    /// people who may build the solution (the same rule as a manual build).
    /// </summary>
    /// <exception cref="PlanValidationException">The pull request cannot be built, keyed <see cref="PullRequestField"/>.</exception>
    /// <exception cref="ProjectAccessDeniedException">The caller may not build the solution.</exception>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    public async Task RebuildAsync(int repositoryId, int number, CancellationToken ct = default)
    {
        var (repository, installationId, owner, name) = await ResolveAsync(repositoryId, ct);
        await _access.EnsureCanManageAsync(repository.ProjectId, repository.Project!.CreatedByUserId, ct);

        var read = await ReadAsync(installationId, $"{owner}/{name}", number, deliveryId: "build-again", ct);
        var job = (read.Job ?? throw Refuse(read.Refusal!)) with { OnlyProjectId = repository.ProjectId };
        // This solution's builds of the pull request that have not finished: the ones
        // asking again replaces. Other solutions tracking the repository are not this
        // caller's to stop.
        var running = await _db.OeProjectBuilds.AsNoTracking()
            .Where(b => b.ProjectId == repository.ProjectId
                        && b.Trigger == ProjectBuildTrigger.PullRequest
                        && b.PullRequestNumber == number
                        && (b.Status == ProjectBuildStatus.Queued || b.Status == ProjectBuildStatus.Building)
                        && b.ReleaseId != null)
            .Select(b => b.ReleaseId!.Value)
            .ToListAsync(ct);
        if (!_queue.TryEnqueueRebuild(job, running))
        {
            throw Refuse("Not started: AL Workbench is busy with other pull requests. Try again in a minute.");
        }
        _logger.LogInformation(
            "Queued pull request {Repository}#{Number} at {HeadSha} to build again, asked for in the workbench.",
            job.RepositoryFullName, job.PullRequestNumber, job.HeadSha);
    }

    /// <summary>What reading a pull request again gave: a job to build, or why there is none.</summary>
    internal sealed record PullRequestRead(GitHubPullRequestJob? Job, string? Refusal);

    /// <summary>
    /// Reads pull request <paramref name="number"/> from GitHub on the installation
    /// token and turns it into a build job, or says why it cannot be built. Reads no
    /// tenant data, so the webhook worker calls it before it knows the organisation.
    /// </summary>
    /// <exception cref="GitHubApiException">GitHub refused the call.</exception>
    /// <exception cref="GitHubAppNotConfiguredException">No usable App registration on this deployment.</exception>
    internal Task<PullRequestRead> ReadAsync(
        long installationId, string repositoryFullName, int number, string deliveryId, CancellationToken ct) =>
        ReadAsync(_github, _logger, installationId, repositoryFullName, number, deliveryId, ct);

    /// <summary>
    /// <see cref="ReadAsync(long, string, int, string, CancellationToken)"/> for a caller
    /// with no request behind it (the restart clean-up in
    /// <see cref="GitHubWebhookRecoveryScheduler"/>), which has a client but no user to
    /// build this service for.
    /// </summary>
    internal static async Task<PullRequestRead> ReadAsync(
        GitHubAppClient github, ILogger log,
        long installationId, string repositoryFullName, int number, string deliveryId, CancellationToken ct)
    {
        if (repositoryFullName.Split('/') is not [var owner, var name])
        {
            return new(null, "Not started: the repository address is not one GitHub knows.");
        }
        var token = await github.GetInstallationTokenAsync(installationId, ct);
        using var document = await github.GetPullRequestDocumentAsync(token, owner, name, number, ct);
        if (document is null) return new(null, $"Not started: GitHub has no pull request #{number} on {repositoryFullName}.");

        var pullRequest = document.RootElement;
        if (pullRequest.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String
            && !string.Equals(state.GetString(), "open", StringComparison.OrdinalIgnoreCase))
        {
            return new(null, $"Not started: pull request #{number} is no longer open.");
        }
        if (!pullRequest.TryGetProperty("base", out var @base) || !@base.TryGetProperty("repo", out var repository))
        {
            return new(null, $"Not started: GitHub did not say which repository pull request #{number} is on.");
        }

        var job = GitHubPullRequestJobReader.Read(
            installationId, repository, pullRequest, deliveryId, log, isOpened: false, isRetarget: false);
        return job is null
            ? new(null, $"Not started: AL Workbench does not build pull request #{number}. It may come from a fork outside your organisation, or its branch name cannot be used.")
            : new(job, null);
    }

    private async Task<(OeProjectRepository Repository, long InstallationId, string Owner, string Name)> ResolveAsync(
        int repositoryId, CancellationToken ct)
    {
        var repository = await _db.OeProjectRepositories.AsNoTracking()
            .Include(r => r.Project)
            .FirstOrDefaultAsync(r => r.Id == repositoryId && r.Project!.DeletedAt == null, ct)
            ?? throw Refuse("This repository is no longer on a solution. Reload the page.");
        var fullName = repository.Provider == RepositoryProvider.GitHub
            ? DependencyDriftService.ToFullName(repository.Url)
            : null;
        if (fullName?.Split('/') is not [var owner, var name])
        {
            throw Refuse("Only GitHub repositories have pull requests AL Workbench builds.");
        }

        var status = await _connection.GetStatusAsync(ct);
        if (status.InstallationId is not long installationId)
        {
            throw Refuse("GitHub is not connected for your organisation in AL Workbench yet. An admin can connect it under Administration.");
        }
        return (repository, installationId, owner, name);
    }

    private static PlanValidationException Refuse(string message) =>
        new(new Dictionary<string, string> { [PullRequestField] = message });
}
