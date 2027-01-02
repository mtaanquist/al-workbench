using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Generation;
using ALDevToolbox.Services.Organizations;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.GitHub;

/// <summary>A file the organisation expects in a repository, and what it should hold.</summary>
/// <param name="IsWorkspaceSettings">
/// True for the <c>.code-workspace</c> file, whose <c>settings</c> are compared and merged
/// rather than the whole file: its folder list belongs to the repository.
/// </param>
internal sealed record ExpectedRepositoryFile(string Path, string Content, bool IsWorkspaceSettings = false);

/// <summary>A template a repository can be moved onto.</summary>
public sealed record RepositoryTemplateChoice(string Key, string Name);

/// <summary>What creating or updating a workspace files pull request did.</summary>
/// <param name="Refusal">Why nothing was opened, in words for the person who asked. Null when one was.</param>
/// <param name="IsUpToDate">True when there was nothing to change.</param>
/// <param name="IsRateLimited">True when GitHub refused because it is rate limiting the account.</param>
public sealed record WorkspaceFilesPullRequest(
    GitHubPullRequest? PullRequest, bool IsNewPullRequest, int FileCount, string? Refusal, bool IsUpToDate = false,
    bool IsRateLimited = false);

/// <summary>
/// Keeps the files the workbench manages in step across an organisation's repositories
/// (issue #1719, part 2): the repository standards, the always-included files a
/// repository's template opts into that are stored as-is, and the settings in its
/// <c>.code-workspace</c>. A check reads them from GitHub with the installation and
/// records what is missing or different; an update pull request writes what the
/// organisation has now, on <see cref="Branch"/>, with the person's own account.
///
/// <para>Files with placeholders (the README stub, each extension's app.json) are
/// starting points the team is expected to edit, so they are never compared. What the
/// generator would write is read out of the archive it builds, so this cannot come to
/// disagree with a new workspace. See <c>.design/github-integration-phase2.md</c>,
/// "Workspace files".</para>
/// </summary>
public sealed class RepositoryFilesService
{
    /// <summary>The branch the update pull request comes from. Reused while its pull request is open.</summary>
    public const string Branch = "aldt/workspace-files";

    private const string PullRequestTitle = "Update workspace files";

    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    private readonly AppDbContext _db;
    private readonly GitHubAppClient _github;
    private readonly GitHubConnectionService _connection;
    private readonly DependencyDriftService _drift;
    private readonly WorkspaceConfigService _configs;
    private readonly GenerationService _generation;
    private readonly IOrganizationContext _orgContext;
    private readonly TimeProvider _clock;
    private readonly DeferredRepositoryRechecks _deferred;
    private readonly ILogger<RepositoryFilesService> _logger;

    public RepositoryFilesService(
        AppDbContext db,
        GitHubAppClient github,
        GitHubConnectionService connection,
        DependencyDriftService drift,
        WorkspaceConfigService configs,
        GenerationService generation,
        IOrganizationContext orgContext,
        TimeProvider clock,
        DeferredRepositoryRechecks deferred,
        ILogger<RepositoryFilesService> logger)
    {
        _db = db;
        _github = github;
        _connection = connection;
        _drift = drift;
        _configs = configs;
        _generation = generation;
        _orgContext = orgContext;
        _clock = clock;
        _deferred = deferred;
        _logger = logger;
    }

    /// <summary>
    /// The organisation's scan gate, shared with <see cref="DependencyDriftService"/>. A test
    /// gives an instance a gate of its own, so test classes running side by side as the same
    /// organisation cannot take it from each other.
    /// </summary>
    internal ALDevToolbox.Services.Workers.KeyedGate<int> ScanGate { get; set; } = DependencyDriftService.ScanGate;

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organization in scope; the workspace files check ran outside an authenticated request.");

    private int RequireUserId() => _orgContext.CurrentUserId
        ?? throw new InvalidOperationException("No user in scope; a workspace files pull request was asked for outside an authenticated request.");

    /// <summary>
    /// Reads one repository's workspace files again and replaces what is stored about
    /// it. Only a repository on a solution this person may see.
    /// </summary>
    public async Task<RepositoryCheckOutcome> CheckRepositoryAsync(string repository, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var fullName = DependencyDriftService.ToFullName($"https://github.com/{repository}") ?? repository;
        if (!(await _drift.VisibleRepositoryNamesAsync(ct)).Contains(fullName)) return RepositoryCheckOutcome.NotTracked;

        // One reader per organisation at a time, shared with the drift scan, so two
        // people checking at once wait for each other rather than collide on the row.
        using var gate = await ScanGate.EnterAsync(orgId, ct);
        return await CheckRepositoryHoldingGateAsync(fullName, ct);
    }

    /// <summary>
    /// The body of <see cref="CheckRepositoryAsync"/> for a caller that already holds
    /// the organisation's scan gate and has no person to check visibility for.
    /// </summary>
    private async Task<RepositoryCheckOutcome> CheckRepositoryHoldingGateAsync(string fullName, CancellationToken ct)
    {
        var status = await _connection.GetStatusAsync(ct);
        if (status.InstallationId is not { } installationId || string.IsNullOrWhiteSpace(status.OrgLogin))
        {
            return RepositoryCheckOutcome.NotConnected;
        }
        var tracked = await _drift.TrackedRepositoryNamesAsync(status.OrgLogin!, ct);
        if (!tracked.Contains(fullName, StringComparer.OrdinalIgnoreCase)) return RepositoryCheckOutcome.NotTracked;

        var token = await _github.GetInstallationTokenAsync(installationId, ct);
        var parts = fullName.Split('/');
        if (await _github.GetRepositoryAsync(token, parts[0], parts[1], ct) is not { } repo)
        {
            return RepositoryCheckOutcome.NotReadable;
        }

        var check = await ReadAsync(token, repo, ct);
        await ReplaceAsync([check], fullName, ct);
        return RepositoryCheckOutcome.Checked;
    }

    /// <summary>
    /// Reads every tracked repository the installation can see and replaces what is
    /// stored for the whole organisation. A repository GitHub cannot answer about keeps
    /// nothing, so it reads as not checked rather than as up to date. Returns how many
    /// were read.
    /// </summary>
    public async Task<int> CheckAllAsync(CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        using var gate = await ScanGate.EnterAsync(orgId, ct);
        var status = await _connection.GetStatusAsync(ct);
        if (status.InstallationId is not { } installationId || string.IsNullOrWhiteSpace(status.OrgLogin)) return 0;

        var tracked = await _drift.TrackedRepositoryNamesAsync(status.OrgLogin!, ct);
        var token = await _github.GetInstallationTokenAsync(installationId, ct);
        var listing = await _github.ListInstallationRepositoriesAsync(token, ct);
        var installed = listing.Repositories.ToDictionary(r => r.FullName, StringComparer.OrdinalIgnoreCase);

        var checks = new List<GitHubRepositoryFileCheck>();
        foreach (var fullName in tracked)
        {
            ct.ThrowIfCancellationRequested();
            if (!installed.TryGetValue(fullName, out var repo)) continue;
            try
            {
                checks.Add(await ReadAsync(token, repo, ct));
            }
            catch (Exception ex) when (ex is GitHubApiException or HttpRequestException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                _logger.LogWarning(ex,
                    "Could not read the workspace files of {RepoFullName}; it is left out of this check.", repo.FullName);
            }
        }

        await ReplaceAsync(checks, repository: null, ct);
        _logger.LogInformation(
            "Checked the workspace files of {CheckedCount} of {TrackedCount} repositories for organisation {OrgId}: {BehindCount} have files to update.",
            checks.Count, tracked.Count, orgId, checks.Count(c => c.MissingPaths.Count + c.ChangedPaths.Count > 0));
        return checks.Count;
    }

    /// <summary>
    /// Brings the Repositories list up to date after a pull request on
    /// <paramref name="repository"/> was merged or closed on GitHub (#1942), so a
    /// workspace files, template or update pull request the workbench opened stops
    /// showing as waiting the moment it lands rather than at the next check. Returns
    /// false, having done nothing, when <paramref name="number"/> is not one the
    /// workbench recorded: other pull requests are left to the nightly check.
    ///
    /// <para>Runs from the webhook worker under the organisation that connected the
    /// installation, with no person in scope, so nothing here is narrowed by who may
    /// see the solution: nothing is shown to anyone, and the rows written are the
    /// organisation's own. The pull request is marked closed straight away; the
    /// repository is then read again as "Check again" would, or, when a check of the
    /// organisation is running, left to <see cref="DependencyDriftScheduler"/> to read once
    /// it has finished (<see cref="DeferredRepositoryRechecks"/>).</para>
    /// </summary>
    public async Task<bool> RefreshAfterPullRequestClosedAsync(string repository, int number, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var fullName = DependencyDriftService.ToFullName($"https://github.com/{repository}") ?? repository;
        var key = fullName.ToLowerInvariant();

        var updatePullRequests = await _db.GitHubUpdatePullRequests
            .Where(p => p.Repository == key && p.PullRequestNumber == number && p.SupersededAt == null)
            .ToListAsync(ct);
        var fileCheck = await _db.GitHubRepositoryFileChecks
            .FirstOrDefaultAsync(c => c.Repository == key && c.PullRequestNumber == number, ct);
        if (updatePullRequests.Count == 0 && fileCheck is null) return false;

        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var record in updatePullRequests) record.SupersededAt = now;
        if (fileCheck is not null)
        {
            fileCheck.PullRequestNumber = null;
            fileCheck.PullRequestUrl = null;
        }
        await _db.SaveChangesAsync(ct);

        // A check of the organisation that is already running may have read this
        // repository before the close and would write the open pull request back, so
        // the repository is read again once it is done - but not here: this runs in the
        // webhook worker's one drain loop, and the nightly pass can hold the gate for many
        // minutes with every other delivery queued behind it. The scheduler picks it up.
        var gate = ScanGate.TryEnter(orgId);
        if (gate is null)
        {
            _deferred.Add(AmbientOrganizationScope.OrganizationIdentity.FromContext(_orgContext, "deferring a repository check"), fullName);
            _logger.LogInformation(
                "Pull request #{PullRequestNumber} on {RepoFullName} closed while organisation {OrgId} was being checked; it is marked closed, and the repository is read again once that check finishes.",
                number, fullName, orgId);
            return true;
        }

        using (gate)
        {
            var (files, drift) = await CheckAgainHoldingGateAsync(fullName, ct);
            _logger.LogInformation(
                "Pull request #{PullRequestNumber} on {RepoFullName} closed; checked the repository again for organisation {OrgId} (workspace files {FilesOutcome}, app.json {DriftOutcome}).",
                number, fullName, orgId, files, drift);
        }
        return true;
    }

    /// <summary>
    /// The re-read <see cref="RefreshAfterPullRequestClosedAsync"/> left for later because a
    /// check of the organisation was running. Runs from <see cref="DependencyDriftScheduler"/>
    /// under the organisation's ambient scope. False, having done nothing, while the gate
    /// is still taken: the scheduler asks again on its next poll.
    /// </summary>
    internal async Task<bool> CheckAgainIfFreeAsync(string fullName, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        using var gate = ScanGate.TryEnter(orgId);
        if (gate is null) return false;
        var (files, drift) = await CheckAgainHoldingGateAsync(fullName, ct);
        _logger.LogInformation(
            "Checked {RepoFullName} again for organisation {OrgId} after a pull request closed during a check (workspace files {FilesOutcome}, app.json {DriftOutcome}).",
            fullName, orgId, files, drift);
        return true;
    }

    private async Task<(RepositoryCheckOutcome? Files, RepositoryCheckOutcome? Drift)> CheckAgainHoldingGateAsync(
        string fullName, CancellationToken ct)
    {
        // Each read on its own: GitHub failing one leaves the other worth doing.
        var files = await TryCheckAsync(() => CheckRepositoryHoldingGateAsync(fullName, ct), "workspace files", fullName, ct);
        var drift = await TryCheckAsync(() => _drift.CheckRepositoryHoldingGateAsync(fullName, ct), "app.json", fullName, ct);
        return (files, drift);
    }

    private async Task<RepositoryCheckOutcome?> TryCheckAsync(
        Func<Task<RepositoryCheckOutcome>> check, string what, string fullName, CancellationToken ct)
    {
        try
        {
            return await check();
        }
        catch (Exception ex) when (ex is GitHubApiException or HttpRequestException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Could not read the {What} of {RepoFullName} again after a pull request closed.", what, fullName);
            return null;
        }
    }

    /// <summary>
    /// Opens a pull request that brings <paramref name="repository"/>'s workspace files
    /// in step, or adds to the one already open, with the person's own GitHub account.
    /// Refusals come back as an answer rather than an exception, as the row shows them.
    /// </summary>
    public Task<WorkspaceFilesPullRequest> OpenPullRequestAsync(string repository, CancellationToken ct = default) =>
        WriteAsync(repository, "update the workspace files of", (token, repo) => OpenAsync(token, repo, savedSettings: null, ct), ct);

    /// <summary>
    /// Opens or adds to the workspace files pull request on each of the solution's GitHub
    /// repositories whose last check found files to update, on the standing of the person
    /// who turned the solution's automatic pull requests on and with the credential
    /// <see cref="DependencyDriftService.ResolveAutomaticWriteAsync"/> gives - the nightly pass of
    /// <see cref="DependencyDriftScheduler"/>, when the solution has
    /// <see cref="Domain.Entities.ObjectExplorer.OeProject.AutoWorkspaceFilesPullRequests"/> on.
    ///
    /// <para>A proposal the workbench already made to a repository
    /// (<see cref="GitHubWorkspaceFilesOffer"/>) is not proposed again, so a pull request
    /// somebody closed stays closed until the organisation's files change. Writes keep
    /// the pace <paramref name="pace"/> carries, and the run stops at the first sign that
    /// GitHub is rate limiting the writes.</para>
    /// </summary>
    public async Task<AutomaticUpdatePullRequests> OpenAutomaticPullRequestsAsync(
        int projectId, GitHubWritePace? pace = null, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var userId = RequireUserId();
        var project = await _db.OeProjects.AsNoTracking()
            .Where(p => p.Id == projectId && p.DeletedAt == null)
            .Select(p => new
            {
                p.Id,
                p.CreatedByUserId,
                p.AutoWorkspaceFilesPullRequests,
                Urls = p.Repositories.Where(r => r.Provider == RepositoryProvider.GitHub).Select(r => r.Url).ToList(),
                Confirmed = p.Repositories
                    .Where(r => r.Provider == RepositoryProvider.GitHub && r.AccessConfirmedAt != null)
                    .Select(r => r.Url).ToList(),
            })
            .FirstOrDefaultAsync(ct);
        if (project is null || !project.AutoWorkspaceFilesPullRequests) return new AutomaticUpdatePullRequests(0, null);
        if (!await _drift.CanManageProjectAsync(project.Id, project.CreatedByUserId, ct))
        {
            return new AutomaticUpdatePullRequests(0, DependencyDriftService.AutomaticNoAccessMessage);
        }

        var keys = project.Urls
            .Select(u => DependencyDriftService.ToFullName(u)?.ToLowerInvariant())
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var due = (await _db.GitHubRepositoryFileChecks.AsNoTracking()
                .Where(c => keys.Contains(c.Repository))
                .Select(c => new { c.Repository, c.MissingPaths, c.ChangedPaths })
                .ToListAsync(ct))
            .Where(c => c.MissingPaths.Count + c.ChangedPaths.Count > 0)
            .Select(c => c.Repository)
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToList();
        if (due.Count == 0)
        {
            _logger.LogInformation(
                "Automatic workspace files pull requests for solution {ProjectId}: none of its {RepoCount} GitHub repositories has files to update.",
                projectId, keys.Count);
            return new AutomaticUpdatePullRequests(0, null);
        }

        var confirmed = project.Confirmed
            .Select(DependencyDriftService.ToFullName).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _drift.UsePace(pace ?? new GitHubWritePace());
        var opened = 0;
        var updated = 0;
        var left = 0;
        string? blocked = null;
        var rateLimited = false;
        var noAccess = new List<string>();
        foreach (var repository in due)
        {
            ct.ThrowIfCancellationRequested();
            // Asked per repository, right before anything is written to it (#1990).
            var write = await _drift.ResolveAutomaticWriteAsync(userId, repository, confirmed.Contains(repository), ct);
            if (write.Unanswered) return new AutomaticUpdatePullRequests(opened, null, Unanswered: true);
            if (write.Blocked is not null) return new AutomaticUpdatePullRequests(opened, write.Blocked);
            if (write.NoAccess)
            {
                noAccess.Add(repository);
                continue;
            }
            var authoriser = write.AsInstallation ? await _drift.AutomaticAuthoriserLineAsync(ct) : null;
            var result = await WriteAsync(repository, "automatically update the workspace files of",
                (writeToken, repo) => OpenAsync(writeToken, repo, savedSettings: null, ct, automatic: true, authoriser), ct,
                write.Token);
            if (result.PullRequest is not null)
            {
                if (result.IsNewPullRequest) opened++;
                else if (result.IsUpToDate) left++;
                else updated++;
            }
            else if (result.IsRateLimited)
            {
                rateLimited = true;
                _logger.LogWarning(
                    "GitHub is rate limiting writes, so the automatic workspace files pull requests of solution {ProjectId} (turned on by user {UserId}) stopped at {RepoFullName}.",
                    projectId, userId, repository);
                break;
            }
            else if (!result.IsUpToDate)
            {
                // One repository's trouble does not stop the others; the first one is
                // what the solution shows, and the next night tries again.
                blocked ??= $"{repository} — {result.Refusal}";
            }
            else
            {
                left++;
            }
        }
        var all = project.Urls.Select(DependencyDriftService.ToFullName).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        blocked = await _drift.AutomaticNoAccessReasonAsync(userId, noAccess, all, confirmed, ct) ?? blocked;

        _logger.LogInformation(
            "Automatic workspace files pull requests for solution {ProjectId} as user {UserId}: {DueCount} repositories with files to update, {OpenedCount} pull requests opened, {UpdatedCount} open ones updated, {LeftCount} left alone because the same changes were already proposed (open or closed) or nothing was left to write.",
            projectId, userId, due.Count, opened, updated, left);
        return new AutomaticUpdatePullRequests(opened, blocked, rateLimited);
    }

    /// <summary>
    /// The template <paramref name="repository"/>'s saved settings name on its default
    /// branch, or null when it has none the workbench can read (no settings file, or one
    /// made for a single extension). A refusal says why it could not be read at all.
    /// </summary>
    public async Task<(string? TemplateKey, string? Refusal)> GetTemplateAsync(string repository, CancellationToken ct = default)
    {
        var (target, refusal) = await ResolveWriteTargetAsync(repository, ct);
        if (target is not { } t) return (null, refusal);
        try
        {
            var repo = await OpenRepositoryAsync(t.Token, t.FullName, ct);
            // Where a change would land: a template change already waiting in the
            // open pull request is the one to show, so it can be changed again or undone.
            var (branch, open) = await ChooseBranchAsync(t.Token, repo, ct);
            var saved = await _github.GetFileAsync(t.Token, repo.Owner, repo.Name, WorkspaceConfigService.FileName,
                open is not null ? branch : repo.DefaultBranch, ct);
            return (saved is null ? null : WorkspaceConfigTemplate.Read(saved.Text), null);
        }
        catch (PlanValidationException ex)
        {
            return (null, ex.Errors.Values.FirstOrDefault());
        }
        catch (GitHubApiException ex) when (ex.IsRateLimited)
        {
            return (null, "GitHub is limiting how fast your account can make requests just now. Wait a few minutes, then try again.");
        }
        catch (GitHubApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            _logger.LogWarning(ex, "GitHub refused reading the saved settings of {RepoFullName}.", t.FullName);
            return (null, RefusalText(ex));
        }
    }

    /// <summary>
    /// Moves <paramref name="repository"/> onto another template: rewrites the template
    /// its saved settings name, and brings in that template's files, in the workspace
    /// files pull request (opened, or added to when one is open). The daily check
    /// compares against the new template once the pull request is merged. Only a live,
    /// non-deprecated template of the organisation, and only a repository whose saved
    /// settings describe a workspace.
    /// </summary>
    public Task<WorkspaceFilesPullRequest> ChangeTemplateAsync(string repository, string templateKey, CancellationToken ct = default) =>
        WriteAsync(repository, $"move to template {templateKey}", async (token, repo) =>
        {
            var key = templateKey?.Trim() ?? string.Empty;
            var live = await _db.RuntimeTemplates.AsNoTracking()
                .AnyAsync(t => t.Key == key && t.DeletedAt == null && !t.Deprecated, ct);
            if (!live) throw Refuse("Pick one of your organisation's templates.");

            // Read from where the change will land, so an edit already in the open pull
            // request is kept rather than overwritten.
            var (branch, open) = await ChooseBranchAsync(token, repo, ct);
            var at = open is not null ? branch : repo.DefaultBranch;
            var saved = await _github.GetFileAsync(token, repo.Owner, repo.Name, WorkspaceConfigService.FileName, at, ct)
                ?? throw Refuse("This repository has no AL Workbench settings file, so there is no template to change. It was not made or migrated with AL Workbench.");
            var rewritten = WorkspaceConfigTemplate.Write(saved.Text, key)
                ?? throw Refuse($"AL Workbench could not find the workspace template line in {WorkspaceConfigService.FileName}, so nothing was changed. It may describe a single extension, or have been edited by hand.");
            if ((await _configs.ParseAsync(rewritten, ct)).Workspace is null)
            {
                throw Refuse("This repository's AL Workbench settings describe a single extension, not a workspace, so there is no template to change.");
            }
            return await OpenAsync(token, repo, rewritten, ct);
        }, ct);

    /// <summary>The templates a repository can be moved onto, by name: live and not deprecated.</summary>
    public async Task<List<RepositoryTemplateChoice>> TemplateChoicesAsync(CancellationToken ct = default) =>
        await _db.RuntimeTemplates.AsNoTracking()
            .Where(t => t.DeletedAt == null && !t.Deprecated)
            .OrderBy(t => t.Name).ThenBy(t => t.Key)
            .Select(t => new RepositoryTemplateChoice(t.Key, t.Name))
            .ToListAsync(ct);

    /// <summary>
    /// Runs one write against a repository with the person's own GitHub account: the
    /// checks that it is theirs to write, then <paramref name="write"/>, then the row's
    /// record of the pull request. Refusals come back as an answer.
    /// </summary>
    /// <param name="automaticToken">
    /// The credential the nightly run already settled for this repository
    /// (<see cref="DependencyDriftService.ResolveAutomaticWriteAsync"/>), used in place of
    /// the person's own token. Null for a write a person asked for.
    /// </param>
    private async Task<WorkspaceFilesPullRequest> WriteAsync(
        string repository, string what,
        Func<string, GitHubRepositorySummary, Task<WorkspaceFilesPullRequest>> write, CancellationToken ct,
        string? automaticToken = null)
    {
        var userId = RequireUserId();
        var (target, refusal) = await ResolveWriteTargetAsync(repository, ct, automaticToken);
        if (target is not { } t) return new WorkspaceFilesPullRequest(null, false, 0, refusal);
        var fullName = t.FullName;

        try
        {
            var repo = await OpenRepositoryAsync(t.Token, fullName, ct);
            var result = await write(t.Token, repo);

            // What the row shows comes from the check, so it is read again from where the
            // pull request now leaves it.
            if (result.PullRequest is not null)
            {
                await RecordPullRequestAsync(fullName, result.PullRequest, ct);
            }
            _logger.LogInformation(
                "User {UserId} asked to {What} {RepoFullName}: {FileCount} files, pull request {PullRequestNumber}.",
                userId, what, fullName, result.FileCount, result.PullRequest?.Number);
            return result;
        }
        catch (GitHubApiException ex) when (ex.IsRateLimited)
        {
            _logger.LogWarning(ex, "GitHub rate limited the workspace files pull request on {RepoFullName}.", fullName);
            return new WorkspaceFilesPullRequest(null, false, 0,
                "GitHub is limiting how fast your account can make changes just now. Wait a few minutes, then try again.",
                IsRateLimited: true);
        }
        catch (PlanValidationException ex)
        {
            return new WorkspaceFilesPullRequest(null, false, 0,
                ex.Errors.Values.FirstOrDefault() ?? "The pull request was refused.");
        }
        catch (GitHubApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            // GitHub answered and said no. Saying so beats "could not reach GitHub",
            // which sent people looking for an outage that was a permission all along.
            // A 5xx is an outage, and keeps the page's try-again answer.
            _logger.LogWarning(ex, "GitHub refused the workspace files pull request on {RepoFullName}.", fullName);
            return new WorkspaceFilesPullRequest(null, false, 0, RefusalText(ex));
        }
    }

    /// <summary>
    /// The person's write token and the repository's full name, or why they may not
    /// write to it: it must be on a solution they can see, confirmed, and in the
    /// connected GitHub organisation.
    /// </summary>
    private async Task<((string Token, string FullName)? Target, string? Refusal)> ResolveWriteTargetAsync(
        string repository, CancellationToken ct, string? automaticToken = null)
    {
        RequireOrganizationId();
        var userId = RequireUserId();
        var fullName = DependencyDriftService.ToFullName($"https://github.com/{repository}") ?? repository;
        if (!(await _drift.VisibleRepositoryNamesAsync(ct)).Contains(fullName))
        {
            return (null, "This repository is not on a solution you can see.");
        }

        var token = automaticToken;
        if (token is null)
        {
            (token, var readiness) = await _drift.ResolveWriteTokenAsync(userId, ct);
            if (token is null) return (null, DependencyDriftService.ReadinessRefusal(readiness));
        }

        // The same repositories a check reads: confirmed, and in the connected GitHub
        // organisation. Anything else is not the organisation's to write its standards into.
        var status = await _connection.GetStatusAsync(ct);
        var tracked = string.IsNullOrWhiteSpace(status.OrgLogin)
            ? []
            : await _drift.TrackedRepositoryNamesAsync(status.OrgLogin!, ct);
        if (!tracked.Contains(fullName, StringComparer.OrdinalIgnoreCase))
        {
            return (null,
                "Nobody has confirmed AL Workbench may use this repository, or it is outside your organisation's GitHub. Open the solution's Repositories tab to confirm it.");
        }
        return ((token, fullName), null);
    }

    private async Task<GitHubRepositorySummary> OpenRepositoryAsync(string token, string fullName, CancellationToken ct)
    {
        var parts = fullName.Split('/');
        return await _github.GetRepositoryAsync(token, parts[0], parts[1], ct)
            ?? throw Refuse("Your GitHub account cannot open this repository. Ask its owner to give you write access.");
    }

    /// <summary>What to tell the person when GitHub refused a write, in words they can act on.</summary>
    private static string RefusalText(GitHubApiException ex) => ex.StatusCode switch
    {
        System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound =>
            "GitHub did not allow the change. Check that your GitHub account can write to this repository "
            + "and that AL Workbench's GitHub App has access to it, then try again. Nothing was changed.",
        _ => $"GitHub refused the change: {ex.Message.TrimEnd('.')}. Nothing was changed.",
    };

    // ===== Reading =====

    private async Task<GitHubRepositoryFileCheck> ReadAsync(string token, GitHubRepositorySummary repo, CancellationToken ct)
    {
        // Read once here: both the template the list shows and the files it expects come from it.
        var saved = (await _github.GetFileAsync(
            token, repo.Owner, repo.Name, WorkspaceConfigService.FileName, repo.DefaultBranch, ct))?.Text;
        var expected = await ExpectedFilesAsync(token, repo, saved, ct);
        var missing = new List<string>();
        var changed = new List<string>();
        foreach (var file in expected)
        {
            ct.ThrowIfCancellationRequested();
            var actual = await _github.GetFileAsync(token, repo.Owner, repo.Name, file.Path, repo.DefaultBranch, ct);
            if (actual is null)
            {
                missing.Add(file.Path);
            }
            else if (Updated(file, actual.Text) is not null)
            {
                changed.Add(file.Path);
            }
        }

        var open = await FindOpenAsync(token, repo, ct);
        var (openPullRequests, branches) = await CountAsync(token, repo.Owner, repo.Name, ct);
        return new GitHubRepositoryFileCheck
        {
            OrganizationId = RequireOrganizationId(),
            Repository = repo.FullName.ToLowerInvariant(),
            MissingPaths = missing,
            ChangedPaths = changed,
            PullRequestNumber = open?.Number,
            PullRequestUrl = open?.HtmlUrl,
            OpenPullRequestCount = openPullRequests,
            BranchCount = branches,
            TemplateKey = (saved is null ? null : WorkspaceConfigTemplate.Read(saved)?.Trim()) ?? string.Empty,
            CheckedAt = _clock.GetUtcNow().UtcDateTime,
        };
    }

    /// <summary>
    /// The open pull requests and branches of a repository, for the Repositories list's
    /// two count columns (#1944). Either is null when GitHub would not say: a count is
    /// a convenience, so it never fails the check it rides along with.
    /// </summary>
    private async Task<(int? OpenPullRequests, int? Branches)> CountAsync(
        string token, string owner, string name, CancellationToken ct)
    {
        // Each on its own: GitHub refusing one is no reason to forget the other.
        var openPullRequests = await TryCountAsync(() => _github.CountOpenPullRequestsAsync(token, owner, name, ct), "pull requests", owner, name, ct);
        var branches = await TryCountAsync(() => _github.CountBranchesAsync(token, owner, name, ct), "branches", owner, name, ct);
        return (openPullRequests, branches);
    }

    private async Task<int?> TryCountAsync(Func<Task<int?>> count, string what, string owner, string name, CancellationToken ct)
    {
        try
        {
            return await count();
        }
        catch (Exception ex) when (ex is GitHubApiException or HttpRequestException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Could not count the {What} of {Owner}/{Repo}.", what, owner, name);
            return null;
        }
    }

    /// <summary>
    /// Reads <paramref name="repository"/>'s open pull request and branch counts again and
    /// stores them on its row, leaving the rest of the row as the last check found it.
    /// Called from the webhook worker when a delivery says either changed: a pull request
    /// opened, reopened or closed, or a branch created or deleted (#1944). A repository
    /// with no row yet is left alone: the next check writes the whole row.
    ///
    /// <para>Runs under the organisation that connected the installation with no person
    /// in scope; nothing is shown to anyone, and the row written is the organisation's own.</para>
    /// </summary>
    public async Task RecountAsync(string repository, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var fullName = DependencyDriftService.ToFullName($"https://github.com/{repository}") ?? repository;
        var key = fullName.ToLowerInvariant();
        if (!await _db.GitHubRepositoryFileChecks.AsNoTracking().AnyAsync(c => c.Repository == key, ct)) return;

        var status = await _connection.GetStatusAsync(ct);
        if (status.InstallationId is not { } installationId) return;
        var token = await _github.GetInstallationTokenAsync(installationId, ct);
        var parts = fullName.Split('/');
        var (openPullRequests, branches) = await CountAsync(token, parts[0], parts[1], ct);
        if (openPullRequests is null && branches is null) return;

        // An update rather than a read-modify-write, so a check replacing the row at the
        // same moment simply wins. A whole-organisation check that read this repository
        // before now can still write older counts back when it finishes; the next
        // delivery or check corrects them, which is all a count on a list needs.
        await _db.GitHubRepositoryFileChecks
            .Where(c => c.Repository == key)
            .ExecuteUpdateAsync(set => set
                .SetProperty(c => c.OpenPullRequestCount, c => openPullRequests ?? c.OpenPullRequestCount)
                .SetProperty(c => c.BranchCount, c => branches ?? c.BranchCount), ct);
    }

    /// <summary>
    /// What <paramref name="current"/> should become to match <paramref name="file"/>,
    /// or null when it already does. Line endings and trailing blank lines are not a
    /// difference: Git and editors change both without anybody meaning anything by it.
    /// </summary>
    internal static string? Updated(ExpectedRepositoryFile file, string current)
    {
        if (!file.IsWorkspaceSettings)
        {
            return Normalise(current) == Normalise(file.Content) ? null : file.Content;
        }

        JsonObject? actual;
        try
        {
            actual = JsonNode.Parse(current, documentOptions: JsoncOptions) as JsonObject;
        }
        catch (JsonException)
        {
            // A settings file somebody broke by hand is theirs to fix; overwriting it
            // would take whatever else they had in it with it.
            return null;
        }
        if (actual is null) return null;
        if (JsonNode.Parse(file.Content)?["settings"] is not JsonObject wanted) return null;
        HideOwnFoldersUnderRoot(actual, wanted);

        var settings = actual["settings"] as JsonObject;
        if (settings is not null && Contains(settings, wanted)) return null;

        if (settings is null)
        {
            settings = new JsonObject();
            actual["settings"] = settings;
        }
        Merge(settings, wanted);
        return actual.ToJsonString(IndentedOptions) + "\n";
    }

    /// <summary>
    /// Asks for the repository's own extension folders to be hidden under its workspace
    /// root, the way a generated workspace hides its own. Only when the file lists the
    /// root (<c>"."</c>), and never for a folder whose name carries glob characters.
    /// </summary>
    private static void HideOwnFoldersUnderRoot(JsonObject actual, JsonObject wanted)
    {
        if (actual["folders"] is not JsonArray folders) return;
        var paths = folders
            .Select(f => f is JsonObject o && o["path"] is JsonValue v && v.TryGetValue<string>(out var p) ? p : null)
            .ToList();
        if (!paths.Contains(".")) return;

        var own = paths.Where(p => !string.IsNullOrEmpty(p) && p != "." && p.IndexOfAny(GlobCharacters) < 0).ToList();
        if (own.Count == 0) return;
        if (wanted["files.exclude"] is not JsonObject exclude)
        {
            exclude = new JsonObject();
            wanted["files.exclude"] = exclude;
        }
        foreach (var path in own) exclude[path!] = true;
    }

    private static readonly char[] GlobCharacters = ['*', '?', '[', ']', '{', '}', '!'];

    private static string Normalise(string text) => text.Replace("\r\n", "\n").TrimEnd();

    /// <summary>Whether every value in <paramref name="wanted"/> is in <paramref name="actual"/>; extra keys are the team's own.</summary>
    private static bool Contains(JsonObject actual, JsonObject wanted)
    {
        foreach (var (key, value) in wanted)
        {
            if (!actual.TryGetPropertyValue(key, out var have)) return false;
            if (value is JsonObject wantedChild)
            {
                if (have is not JsonObject haveChild || !Contains(haveChild, wantedChild)) return false;
            }
            else if (!JsonNode.DeepEquals(have, value))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Writes every value in <paramref name="wanted"/> into <paramref name="target"/>, keeping keys it does not name.</summary>
    private static void Merge(JsonObject target, JsonObject wanted)
    {
        foreach (var (key, value) in wanted)
        {
            if (value is JsonObject wantedChild && target[key] is JsonObject targetChild)
            {
                Merge(targetChild, wantedChild);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }

    /// <summary>
    /// The files the organisation expects in a repository: its standards, and - when the
    /// repository carries the workbench's saved settings - the always-included files its
    /// template opts into that have no placeholders, plus its workspace settings. A
    /// standard at the same path as an always-included file wins, as it does when the
    /// workbench creates a repository.
    /// <para><paramref name="savedSettings"/> stands in for the saved settings on the
    /// default branch, for a template change that has not been merged yet.</para>
    /// </summary>
    internal async Task<List<ExpectedRepositoryFile>> ExpectedFilesAsync(
        string token, GitHubRepositorySummary repo, string? savedSettings, CancellationToken ct)
    {
        var byPath = new Dictionary<string, ExpectedRepositoryFile>(StringComparer.Ordinal);
        foreach (var file in await WorkspaceFilesAsync(token, repo, savedSettings, ct)) byPath[file.Path] = file;

        var standards = await _db.GitHubRepositoryStandardFiles.AsNoTracking()
            .OrderBy(f => f.Ordering).ThenBy(f => f.Id)
            .Select(f => new { f.Path, f.Content })
            .ToListAsync(ct);
        foreach (var standard in standards) byPath[standard.Path] = new ExpectedRepositoryFile(standard.Path, standard.Content);

        return byPath.Values.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
    }

    private async Task<List<ExpectedRepositoryFile>> WorkspaceFilesAsync(
        string token, GitHubRepositorySummary repo, string? savedSettings, CancellationToken ct)
    {
        savedSettings ??= (await _github.GetFileAsync(
            token, repo.Owner, repo.Name, WorkspaceConfigService.FileName, repo.DefaultBranch, ct))?.Text;
        if (savedSettings is null) return [];

        WorkspaceConfigImport import;
        try
        {
            import = await _configs.ParseAsync(savedSettings, ct);
        }
        catch (PlanValidationException ex)
        {
            _logger.LogInformation(
                "The saved settings in {RepoFullName} could not be read, so only its standards are compared: {Errors}",
                repo.FullName, string.Join("; ", ex.Errors.Select(e => $"{e.Key}: {e.Value}")));
            return [];
        }
        if (import.Workspace is not { } plan) return [];

        var template = await _db.RuntimeTemplates.AsNoTracking()
            .Where(t => t.Key == plan.TemplateKey && t.DeletedAt == null)
            .Select(t => new { t.Id })
            .FirstOrDefaultAsync(ct);
        if (template is null) return [];

        var included = await _db.RuntimeTemplateIncludedFiles.AsNoTracking()
            .Where(j => j.RuntimeTemplateId == template.Id)
            .Select(j => j.OrganizationFile!)
            .Where(f => !f.MustacheEnabled && f.Scope == OrganizationFileScope.WorkspaceRoot)
            .Select(f => f.Path)
            .ToListAsync(ct);

        // Only what is the same for every workspace off this template: no optional
        // extensions, no catalogue modules, no examples. The files compared do not
        // depend on them, and the archive is built in memory.
        var bare = plan with { SelectedExtensionPaths = [], SelectedModuleKeys = [], IncludeExamples = false };
        Dictionary<string, string> generated;
        try
        {
            generated = await GeneratedFilesAsync(bare, ct);
        }
        catch (PlanValidationException ex)
        {
            _logger.LogInformation(
                "The workspace in {RepoFullName} could not be generated again, so only its standards are compared: {Errors}",
                repo.FullName, string.Join("; ", ex.Errors.Select(e => $"{e.Key}: {e.Value}")));
            return [];
        }

        var files = included
            .Where(path => !string.Equals(path, PlatformOrganizationFiles.AppJsonPath, StringComparison.OrdinalIgnoreCase))
            .Where(generated.ContainsKey)
            .Select(path => new ExpectedRepositoryFile(path, generated[path]))
            .ToList();

        var codeWorkspace = generated.Keys.FirstOrDefault(p => !p.Contains('/') && p.EndsWith(".code-workspace", StringComparison.Ordinal));
        if (codeWorkspace is not null)
        {
            // The name it was written under when the repository was made, which the
            // organisation's folder style may no longer produce (#1615).
            // Only a workspace file at the root: the saved settings are the repository's
            // own text, and must not point the merge at some other JSON file.
            var savedName = import.CodeWorkspaceFileName;
            var path = !string.IsNullOrWhiteSpace(savedName) && !savedName.Contains('/') && !savedName.Contains('\\')
                && savedName.EndsWith(".code-workspace", StringComparison.Ordinal)
                ? savedName
                : codeWorkspace;
            var current = await _github.GetFileAsync(token, repo.Owner, repo.Name, path, repo.DefaultBranch, ct);
            // Only compared when the repository has one: a workspace saved under a name
            // nobody can work out is not one to plant a second copy beside.
            if (current is not null) files.Add(new ExpectedRepositoryFile(path, WithoutFolderExclusions(generated[codeWorkspace]), IsWorkspaceSettings: true));
        }
        return files;
    }

    /// <summary>
    /// The generated <c>.code-workspace</c> without the <c>files.exclude</c> keys that only
    /// hide its own extension folders under the workspace root. Those follow the folder
    /// list, which belongs to the repository: a repository whose extensions are not the
    /// template's (a migrated one, say) would otherwise be told to hide folders it does not
    /// have (#1881). <see cref="Updated"/> asks for the repository's own folders instead.
    /// What the organisation or template excludes on purpose is still compared; a key that
    /// happens to share an extension folder's name is the generator's to set either way.
    /// </summary>
    internal static string WithoutFolderExclusions(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root
            || root["folders"] is not JsonArray folders
            || root["settings"] is not JsonObject settings
            || settings["files.exclude"] is not JsonObject exclude)
        {
            return json;
        }

        var paths = folders
            .Select(f => f is JsonObject o && o["path"] is JsonValue v && v.TryGetValue<string>(out var p) ? p : null)
            .Where(p => p is not null && p != ".")
            .ToHashSet(StringComparer.Ordinal);
        foreach (var key in exclude.Select(p => p.Key).Where(paths.Contains).ToList()) exclude.Remove(key);
        if (exclude.Count == 0) settings.Remove("files.exclude");
        return root.ToJsonString(IndentedOptions);
    }

    /// <summary>The generated workspace's files by repository-relative path.</summary>
    private async Task<Dictionary<string, string>> GeneratedFilesAsync(ProjectPlan plan, CancellationToken ct)
    {
        var archive = await _generation.GenerateWorkspaceAsync(plan, ct);
        await using var stream = archive.Stream;
        stream.Position = 0;
        var root = Path.GetFileNameWithoutExtension(archive.FileName) + "/";
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var path = entry.FullName.StartsWith(root, StringComparison.Ordinal) ? entry.FullName[root.Length..] : entry.FullName;
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            files[path] = await reader.ReadToEndAsync(ct);
        }
        return files;
    }

    // ===== Writing =====

    /// <summary>
    /// Writes what differs into the workspace files pull request. With
    /// <paramref name="savedSettings"/>, the settings file is written too and the files
    /// expected are the ones those settings ask for (a template change).
    /// </summary>
    /// <param name="automatic">
    /// True for the nightly run: a set of changes already proposed to this repository is
    /// left alone, and every write waits out the run's pace.
    /// </param>
    /// <param name="authoriser">
    /// The line naming who turned the automatic run on, added to the body of a pull
    /// request the GitHub App opens; null when the person's own account opens it.
    /// </param>
    private async Task<WorkspaceFilesPullRequest> OpenAsync(
        string token, GitHubRepositorySummary repo, string? savedSettings, CancellationToken ct, bool automatic = false,
        string? authoriser = null)
    {
        var (branch, open) = await ChooseBranchAsync(token, repo, ct);
        var parent = open is not null
            ? await _github.GetBranchHeadShaAsync(token, repo.Owner, repo.Name, branch, ct)
                ?? throw Refuse($"Pull request #{open.Number} says it comes from {branch}, but that branch is gone. Close the pull request on GitHub, then try again.")
            : await _github.GetBranchHeadShaAsync(token, repo.Owner, repo.Name, repo.DefaultBranch, ct)
                ?? throw Refuse($"'{repo.FullName}' has no commits on {repo.DefaultBranch} yet, so there is nothing to update.");

        // An open pull request may already carry a template change: compare against the
        // template it names, or this would write the old template's files back into it.
        var settingsChanged = savedSettings is not null;
        if (savedSettings is null && open is not null)
        {
            savedSettings = (await _github.GetFileAsync(token, repo.Owner, repo.Name, WorkspaceConfigService.FileName, parent, ct))?.Text;
        }

        var expected = await ExpectedFilesAsync(token, repo, savedSettings, ct);
        var fingerprint = Fingerprint(expected, settingsChanged ? savedSettings : null);
        if (automatic && await IsOfferedAsync(repo.FullName, fingerprint, ct))
        {
            // Already proposed: open and waiting for review, or closed, which is the
            // team's answer until the organisation's files change.
            return new WorkspaceFilesPullRequest(open, false, 0, null, IsUpToDate: true);
        }

        // Only the nightly run keeps a pace; a person pressing the button is waiting.
        async Task PaceAsync()
        {
            if (automatic) await _drift.PaceWriteAsync(ct);
        }

        var blobs = new List<(string Path, string BlobSha)>();
        var written = new List<string>();
        if (settingsChanged && savedSettings is not null)
        {
            var current = await _github.GetFileAsync(token, repo.Owner, repo.Name, WorkspaceConfigService.FileName, parent, ct);
            if (current?.Text != savedSettings)
            {
                blobs.Add((WorkspaceConfigService.FileName,
                    await _github.CreateBlobAsync(token, repo.Owner, repo.Name, Encoding.UTF8.GetBytes(savedSettings), ct)));
                written.Add(WorkspaceConfigService.FileName);
            }
        }
        foreach (var file in expected)
        {
            ct.ThrowIfCancellationRequested();
            var current = await _github.GetFileAsync(token, repo.Owner, repo.Name, file.Path, parent, ct);
            var content = current is null
                ? file.IsWorkspaceSettings ? null : file.Content
                : Updated(file, current.Text);
            if (content is null) continue;
            await PaceAsync();
            blobs.Add((file.Path, await _github.CreateBlobAsync(token, repo.Owner, repo.Name, Encoding.UTF8.GetBytes(content), ct)));
            written.Add(file.Path);
        }

        if (blobs.Count == 0)
        {
            // Nothing left to write, whether the open pull request already carries it or
            // what differs is something never written (a missing workspace settings file):
            // remember that, so the nightly run stops reading the repository for it.
            await RecordOfferAsync(repo.FullName, fingerprint, open?.Number, automatic, ct);
            return new WorkspaceFilesPullRequest(open, false, 0,
                open is null ? "Every workspace file here already matches. Check again to refresh what the list shows." : null,
                IsUpToDate: true);
        }

        var baseTree = await _github.GetCommitTreeShaAsync(token, repo.Owner, repo.Name, parent, ct);
        await PaceAsync();
        var tree = await GuardWorkflowsAsync(() => _github.CreateTreeAsync(token, repo.Owner, repo.Name, baseTree, blobs, ct), written);
        await PaceAsync();
        var commit = await _github.CreateCommitAsync(token, repo.Owner, repo.Name, PullRequestTitle, tree, parent, ct: ct);

        if (open is null)
        {
            await PaceAsync();
            if (!await GuardWorkflowsAsync(() => _github.CreateBranchAsync(token, repo.Owner, repo.Name, branch, commit, ct), written))
            {
                throw Refuse($"Branch {branch} appeared on '{repo.FullName}' while this was being prepared. Try again and the workbench will pick the next name.");
            }
            await PaceAsync();
            var created = await _github.CreatePullRequestAsync(
                token, repo.Owner, repo.Name,
                title: PullRequestTitle,
                head: branch,
                baseBranch: repo.DefaultBranch,
                body: Body(written) + (authoriser is null ? string.Empty : "\n\n" + authoriser),
                ct);
            // So the workbench can later tell its own commit from anybody else's (#1938).
            await WorkbenchPullRequestMergeService.RecordPushAsync(
                _db, RequireOrganizationId(), repo.FullName, branch, created.Number, parent, commit,
                fromDefaultBranch: true, _clock.GetUtcNow().UtcDateTime, ct);
            await RecordOfferAsync(repo.FullName, fingerprint, created.Number, automatic, ct);
            return new WorkspaceFilesPullRequest(created, true, written.Count, null);
        }

        await PaceAsync();
        if (!await GuardWorkflowsAsync(() => _github.UpdateBranchAsync(token, repo.Owner, repo.Name, branch, commit, ct), written))
        {
            throw Refuse($"Branch {branch} on '{repo.FullName}' moved on while this was being prepared, so nothing was committed. Try again.");
        }
        await WorkbenchPullRequestMergeService.RecordPushAsync(
            _db, RequireOrganizationId(), repo.FullName, branch, open.Number, parent, commit,
            fromDefaultBranch: false, _clock.GetUtcNow().UtcDateTime, ct);
        await RecordOfferAsync(repo.FullName, fingerprint, open.Number, automatic, ct);
        return new WorkspaceFilesPullRequest(open, false, written.Count, null);
    }

    /// <summary>
    /// What a proposal amounts to, as a <see cref="GitHubWorkspaceFilesOffer.Fingerprint"/>:
    /// every file the organisation expects in the repository with the content it wants
    /// there, plus <paramref name="savedSettings"/> for a template change. What the
    /// repository has is left out, so fixing or editing one of its own files does not make
    /// a closed proposal new again; only a change on the organisation's side does.
    /// </summary>
    internal static string Fingerprint(IReadOnlyList<ExpectedRepositoryFile> expected, string? savedSettings)
    {
        var text = new StringBuilder();
        foreach (var file in expected.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            text.Append(file.Path).Append('\0').Append(Normalise(file.Content)).Append('\0');
        }
        if (savedSettings is not null)
        {
            text.Append(WorkspaceConfigService.FileName).Append('\0').Append(Normalise(savedSettings)).Append('\0');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private Task<bool> IsOfferedAsync(string fullName, string fingerprint, CancellationToken ct)
    {
        var key = fullName.ToLowerInvariant();
        return _db.GitHubWorkspaceFilesOffers.AsNoTracking()
            .AnyAsync(o => o.Repository == key && o.Fingerprint == fingerprint, ct);
    }

    /// <summary>
    /// Remembers that <paramref name="fingerprint"/> went into pull request
    /// <paramref name="number"/>, or needed none. The first record of a proposal is kept: offering it again
    /// is the same offer, and a record written by someone else at the same moment wins.
    /// </summary>
    private async Task RecordOfferAsync(string fullName, string fingerprint, int? number, bool automatic, CancellationToken ct)
    {
        var orgId = RequireOrganizationId();
        var key = fullName.ToLowerInvariant();
        if (await IsOfferedAsync(key, fingerprint, ct)) return;
        var offer = new GitHubWorkspaceFilesOffer
        {
            OrganizationId = orgId,
            Repository = key,
            Fingerprint = fingerprint,
            PullRequestNumber = number,
            IsAutomatic = automatic,
            OfferedAt = _clock.GetUtcNow().UtcDateTime,
        };
        _db.GitHubWorkspaceFilesOffers.Add(offer);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            _db.Entry(offer).State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Runs one write, turning GitHub's refusal to take a change to a workflow file into
    /// the permission that is missing. GitHub refuses a tree that adds or changes a file
    /// under <c>.github/workflows/</c> unless the GitHub App may write workflow files, with
    /// a bare 403 "Resource not accessible by integration". The default standards include
    /// <c>refresh-test.yml</c>, so this is the refusal an organisation meets first, while
    /// an app.json pull request goes through on the same account. The branch moves are
    /// guarded too, as GitHub has been seen to check there instead.
    /// </summary>
    private static async Task<T> GuardWorkflowsAsync<T>(Func<Task<T>> write, IReadOnlyList<string> written)
    {
        try
        {
            return await write();
        }
        catch (GitHubApiException ex) when (!ex.IsRateLimited && IsWorkflowRefusal(ex, written))
        {
            var workflows = written.Where(IsWorkflowFile).ToList();
            throw Refuse(
                $"GitHub will not let AL Workbench change workflow files ({string.Join(", ", workflows)}). "
                + "Ask whoever set up GitHub for AL Workbench to give its GitHub App permission to write workflow files, "
                + "and an owner of your GitHub organisation to accept the new permission, then try again.");
        }
    }

    private static bool IsWorkflowFile(string path) =>
        path.StartsWith(".github/workflows/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub says "refusing to allow a GitHub App to create or update workflow ... without
    /// `workflows` permission" when it names the cause; a plain 403 or 404 on a commit that
    /// carries a workflow file has no other likely reason.
    /// </summary>
    private static bool IsWorkflowRefusal(GitHubApiException ex, IReadOnlyList<string> written) =>
        written.Any(IsWorkflowFile)
        && (ex.Message.Contains("workflow", StringComparison.OrdinalIgnoreCase)
            || ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound);

    private const int MaxBranchAttempts = 5;

    /// <summary>
    /// The branch the update belongs on: <see cref="Branch"/>, then <c>-2</c>, <c>-3</c>...
    /// until one has a pull request open (join it) or does not exist (start it). A branch
    /// with no open pull request is somebody's - a closed review kept for more work, say -
    /// so it is stepped past, never reset.
    /// </summary>
    private async Task<(string Branch, GitHubPullRequest? Open)> ChooseBranchAsync(
        string token, GitHubRepositorySummary repo, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxBranchAttempts; attempt++)
        {
            var branch = attempt == 1 ? Branch : $"{Branch}-{attempt}";
            if (await _github.FindOpenPullRequestAsync(token, repo.Owner, repo.Name, branch, ct) is { } open)
            {
                return (branch, open);
            }
            if (await _github.GetBranchHeadShaAsync(token, repo.Owner, repo.Name, branch, ct) is null)
            {
                return (branch, null);
            }
        }
        throw Refuse(
            $"'{repo.FullName}' already has branches named {Branch} through {Branch}-{MaxBranchAttempts}, and none of them has a pull request open. Tidy those up on GitHub, then try again.");
    }

    /// <summary>The open workspace files pull request, on whichever branch name it ended up.</summary>
    private async Task<GitHubPullRequest?> FindOpenAsync(string token, GitHubRepositorySummary repo, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxBranchAttempts; attempt++)
        {
            var branch = attempt == 1 ? Branch : $"{Branch}-{attempt}";
            if (await _github.FindOpenPullRequestAsync(token, repo.Owner, repo.Name, branch, ct) is { } open) return open;
            if (await _github.GetBranchHeadShaAsync(token, repo.Owner, repo.Name, branch, ct) is null) return null;
        }
        return null;
    }

    private static string Body(IReadOnlyList<string> paths)
    {
        var body = new StringBuilder();
        body.AppendLine("Brings the files AL Workbench manages in line with what your organisation has set up now:");
        body.AppendLine();
        foreach (var path in paths) body.AppendLine($"- `{path}`");
        body.AppendLine();
        body.AppendLine("Workspace settings are merged: settings this repository added itself are kept, and comments in the file are not.");
        body.AppendLine();
        body.Append("Opened by AL Workbench.");
        return body.ToString();
    }

    private async Task RecordPullRequestAsync(string fullName, GitHubPullRequest pullRequest, CancellationToken ct)
    {
        var key = fullName.ToLowerInvariant();
        var row = await _db.GitHubRepositoryFileChecks.FirstOrDefaultAsync(c => c.Repository == key, ct);
        if (row is null) return;
        row.PullRequestNumber = pullRequest.Number;
        row.PullRequestUrl = pullRequest.HtmlUrl;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReplaceAsync(IReadOnlyList<GitHubRepositoryFileCheck> checks, string? repository, CancellationToken ct)
    {
        var key = repository?.ToLowerInvariant();
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var existing = await _db.GitHubRepositoryFileChecks
            .Where(c => key == null || c.Repository == key)
            .ToListAsync(ct);
        // A count GitHub would not give this time (a rate limit, an error) keeps the last
        // one it did, as RecountAsync does: a check is no reason to forget it (#1944).
        var previous = existing.ToDictionary(c => c.Repository, StringComparer.Ordinal);
        foreach (var check in checks)
        {
            if (!previous.TryGetValue(check.Repository, out var before)) continue;
            check.OpenPullRequestCount ??= before.OpenPullRequestCount;
            check.BranchCount ??= before.BranchCount;
        }
        _db.GitHubRepositoryFileChecks.RemoveRange(existing);
        await _db.SaveChangesAsync(ct);
        _db.GitHubRepositoryFileChecks.AddRange(checks
            .GroupBy(c => c.Repository, StringComparer.Ordinal)
            .Select(g => g.First()));
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static PlanValidationException Refuse(string message) =>
        new(new Dictionary<string, string> { ["GitHubRepository"] = message });
}
