using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.GitHub;
using Microsoft.EntityFrameworkCore;
using ALDevToolbox.Services.Account;
using ALDevToolbox.Services.Generation;
using ALDevToolbox.Services.Templates;

namespace ALDevToolbox.Services.Migration;

/// <summary>
/// Migrate Repositories (issue #1698): moving a customer's Azure DevOps
/// repositories into one GitHub repository laid out by a workspace template.
/// It lists a project's repositories (#1699) and previews what a migration of
/// the chosen ones into a template would move and change (#1700), then
/// creates the repository, the solution and its pipelines from a preview (#1701).
///
/// <para>Admin only: the page carries <c>[Authorize(Roles = "Admin")]</c>, and
/// every call acts with the Admin's own Azure DevOps token, so it can only read
/// what that person can read in Azure DevOps.</para>
/// </summary>
public sealed class RepositoryMigrationService
{
    /// <summary>Field key for errors about the project address.</summary>
    public const string ProjectField = "Project";

    /// <summary>Field key for errors about which repositories were chosen.</summary>
    public const string RepositoriesField = "Repositories";

    /// <summary>Field key for errors about the template.</summary>
    public const string TemplateField = "TemplateKey";

    /// <summary>Field key for errors about the customer's name.</summary>
    public const string CustomerField = "CustomerName";

    /// <summary>Field key for errors about the customer's short name.</summary>
    public const string ShortNameField = "ShortName";

    /// <summary>Field key for errors about a folder name given on the preview (#1830).</summary>
    public const string FolderField = "FolderNames";

    /// <summary>The longest folder name the preview accepts for a moved extension.</summary>
    public const int MaxFolderLength = 100;

    /// <summary>Field key for errors about the solution that already has the customer's name.</summary>
    public const string SolutionField = "ReplaceSolution";

    /// <summary>Field key for errors about the new repository's name.</summary>
    public const string RepositoryNameField = GitHubWorkspaceRepositoryService.NameField;

    /// <summary>Field key for errors about locking the Azure DevOps repositories afterwards.</summary>
    public const string LockField = "LockSources";
    /// <summary>
    /// Field key for errors about the name of the companion repository for the
    /// source repository with Azure DevOps id <paramref name="sourceRepositoryId"/> (#1827).
    /// </summary>
    public static string CompanionField(string sourceRepositoryId) => "Companion:" + sourceRepositoryId;

    /// <summary>Field key for errors about GitHub, and about starting the migration.</summary>
    public const string RepositoryField = GitHubWorkspaceRepositoryService.RepositoryField;

    private readonly AzureDevOpsClient _azureDevOps;
    private readonly UserRepositoryTokenService _tokens;
    private readonly RepositoryMigrationQueue _queue;
    private readonly IOrganizationContext _org;
    private readonly TemplateService _templates;
    private readonly ApplicationVersionService _versions;
    private readonly GenerationService _generation;
    private readonly RepositoryMigrationPublisher _publisher;
    private readonly AzureDevOpsRepositoryLocker _locker;
    private readonly AppDbContext _db;
    private readonly ILogger<RepositoryMigrationService> _logger;

    public RepositoryMigrationService(
        AzureDevOpsClient azureDevOps,
        UserRepositoryTokenService tokens,
        RepositoryMigrationQueue queue,
        IOrganizationContext org,
        TemplateService templates,
        ApplicationVersionService versions,
        GenerationService generation,
        RepositoryMigrationPublisher publisher,
        AzureDevOpsRepositoryLocker locker,
        AppDbContext db,
        ILogger<RepositoryMigrationService> logger)
    {
        _locker = locker;
        _azureDevOps = azureDevOps;
        _tokens = tokens;
        _queue = queue;
        _org = org;
        _templates = templates;
        _versions = versions;
        _generation = generation;
        _publisher = publisher;
        _db = db;
        _logger = logger;
    }

    /// <summary>True when the acting person has an Azure DevOps token stored.</summary>
    public Task<bool> HasAzureDevOpsTokenAsync(CancellationToken ct = default) =>
        _tokens.HasTokenAsync(RepositoryProvider.AzureDevOps, ct);

    /// <summary>The repositories in the Azure DevOps project at <paramref name="projectAddress"/>.</summary>
    /// <exception cref="PlanValidationException">
    /// The address does not name a project, the person has no token, or Azure DevOps
    /// refused; keyed to <see cref="ProjectField"/>.
    /// </exception>
    public async Task<SourceProjectListing> ListRepositoriesAsync(string? projectAddress, CancellationToken ct = default)
    {
        var project = ParseProject(projectAddress);
        var token = await RequireTokenAsync(ct);
        var repositories = await ListAsync(project, token, ct);
        return new SourceProjectListing(project, repositories);
    }

    /// <summary>
    /// Queues a preview of migrating the repositories with ids
    /// <paramref name="repositoryIds"/> from the project at <paramref name="projectAddress"/>.
    /// The repositories are listed from Azure DevOps again rather than taken from
    /// the page, so only a repository that really is in that project can be cloned.
    /// </summary>
    /// <exception cref="PlanValidationException">The address, the choice, the target, the token, or a busy server.</exception>
    public async Task<MigrationPreview> StartPreviewAsync(
        string? projectAddress, IReadOnlyCollection<string> repositoryIds, MigrationTargetInput target, CancellationToken ct = default)
    {
        var project = ParseProject(projectAddress);
        var chosen = (repositoryIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (chosen.Count == 0)
        {
            throw Refuse(RepositoriesField, "Choose at least one repository to move.");
        }
        var migrationTarget = await BuildTargetAsync(target, ct);

        var repositories = await ListChosenAsync(project, chosen, RepositoriesField,
            "Some of the chosen repositories are no longer in this project. Show the repositories again and choose again.", ct);
        var identity = RequireIdentity("starting a migration preview");

        var job = new MigrationPreviewJob(Guid.NewGuid(), identity, project, repositories, migrationTarget);
        var preview = _queue.TryStart(job, project.DisplayName, project.WebUrl, out var refusal);
        if (preview is null)
        {
            throw Refuse(RepositoriesField, refusal ?? "The preview could not be started. Try again in a few minutes.");
        }

        _logger.LogInformation(
            "Queued migration preview {PreviewId} of {RepositoryCount} repositories from {Project} for user {UserId}.",
            preview.Id, repositories.Count, project.DisplayName, identity.UserId);
        return preview;
    }

    /// <summary>The preview with id <paramref name="id"/>, when the acting person started it in this organisation.</summary>
    public MigrationPreview? GetPreview(Guid id) =>
        _org.CurrentOrganizationId is { } orgId && _org.CurrentUserId is { } userId
            ? _queue.Get(id, orgId, userId)
            : null;

    /// <summary>
    /// The solution that already has <paramref name="customerName"/>, and whether
    /// a migration joins it or may replace it. Null when the name is free. Step 3
    /// asks as the name is typed, so a clash shows before the preview runs (#1706);
    /// step 5 asks again for the preview's name.
    /// </summary>
    /// <param name="sharedExtension">Whether a shared extension is moving (#1875), which only joins a shared extension.</param>
    public Task<MigrationSolutionClash?> FindSolutionClashAsync(
        string? customerName, CancellationToken ct = default, bool sharedExtension = false) =>
        _publisher.FindSolutionClashAsync(customerName ?? string.Empty, ct,
            sharedExtension ? ProjectKind.SharedExtension : ProjectKind.Customer);

    /// <summary>Where the repository would go on GitHub, or what stops it being created.</summary>
    public Task<MigrationGitHubReadiness> CheckGitHubAsync(CancellationToken ct = default) =>
        _publisher.CheckGitHubAsync(ct);

    /// <summary>
    /// Queues the migration of what the finished preview <paramref name="previewId"/>
    /// read: the same repositories, template and customer. The run reads the
    /// repositories again and stops if a default branch moved since the preview, so what
    /// is created is what the Admin looked at. Everything that would refuse the
    /// creation before it starts (the name, GitHub, a solution of the same name) is
    /// checked here, on the request.
    /// </summary>
    /// <exception cref="PlanValidationException">
    /// Keyed to <see cref="RepositoryNameField"/>, <see cref="RepositoryField"/>,
    /// <see cref="SolutionField"/> or the target's own fields.
    /// </exception>
    public async Task<MigrationPreview> StartMigrationAsync(Guid previewId, MigrationCreateInput input, CancellationToken ct = default)
    {
        var preview = GetPreview(previewId);
        if (preview is not { CanCreate: true })
        {
            throw Refuse(RepositoryField, "This preview can't be migrated any more. Preview again, then create the repository from the new preview.");
        }

        var project = ParseProject(preview.ProjectUrl);
        // What the preview laid out, template included: an edit to the template
        // since then is not picked up, so what is created is what was looked at (#1706).
        var target = preview.Target
            ?? throw Refuse(RepositoryField, "This preview can't be migrated any more. Preview again, then create the repository from the new preview.");

        var repositories = await ListChosenAsync(project, preview.Repositories.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
            RepositoryField, "Some of the previewed repositories are no longer in the Azure DevOps project. Preview again.", ct);
        // Folder names chosen on the preview, and the commit check's messages, go
        // by repository name: one renamed since would quietly lay out differently.
        var renamed = repositories
            .Where(r => preview.Repositories.Any(p => string.Equals(p.Id, r.Id, StringComparison.OrdinalIgnoreCase) && p.Name != r.Name))
            .Select(r => r.Name)
            .ToList();
        if (renamed.Count > 0)
        {
            throw Refuse(RepositoryField, $"{string.Join(", ", renamed)} was renamed in Azure DevOps since the preview. Preview again.");
        }
        var kind = RepositoryMigrationPublisher.KindOf(target);
        var clash = await _publisher.FindSolutionClashAsync(target.CustomerName, ct, kind);
        var repositoryName = (input.RepositoryName ?? string.Empty).Trim();
        var request = new MigrationCreateRequest(
            repositoryName,
            input.IsPrivate,
            input.AddPipelines,
            input.ReplaceExistingSolution && clash is { CanReplace: true } ? clash.Id : null,
            preview.Repositories
                .Where(r => r.Commit is not null)
                .ToDictionary(r => r.Id, r => r.Commit!, StringComparer.OrdinalIgnoreCase),
            CompanionsFor(preview, repositoryName, input.CompanionRepositories),
            input.LockSources,
            input.LockSources && input.RenameSources);
        await _publisher.CheckAsync(target.CustomerName, request, ct, kind);

        // Said before anything is created, never discovered halfway (#1829).
        if (request.LockSources
            && await _locker.CheckAsync(project,
                ToLock(preview, repositories, request.CompanionRepositories.Select(c => c.SourceRepositoryId)),
                request.RenameSources, ct) is { } lockBlocker)
        {
            throw Refuse(LockField, lockBlocker);
        }
        var identity = RequireIdentity("starting a migration");

        var job = new MigrationPreviewJob(Guid.NewGuid(), identity, project, repositories, target, request);
        // One preview creates at most one repository, even from two tabs.
        if (!_queue.TryClaim(preview.Id, job.Id))
        {
            throw Refuse(RepositoryField, "This preview has already been used to start a migration. Preview again to start another.");
        }
        var run = _queue.TryStart(job, project.DisplayName, project.WebUrl, out var refusal);
        if (run is null)
        {
            _queue.Release(preview.Id, job.Id);
            throw Refuse(RepositoryField, refusal ?? "The migration could not be started. Try again in a few minutes.");
        }

        _logger.LogInformation(
            "Queued migration {RunId} of {RepositoryCount} repositories from {Project} into {RepositoryName} for user {UserId}.",
            run.Id, repositories.Count, project.DisplayName, request.RepositoryName, identity.UserId);
        return run;
    }

    /// <summary>
    /// Why the repositories the preview <paramref name="previewId"/> read could not
    /// be locked (and renamed, when <paramref name="rename"/>) after the migration,
    /// or null when they can. Asked as soon as the Admin turns locking on, so a
    /// missing scope or permission shows before they press Create (#1829). Only
    /// the repositories the run would lock count: those going into the main
    /// repository and the companions in <paramref name="companionIds"/>.
    /// </summary>
    public async Task<string?> CheckLockAsync(
        Guid previewId, bool rename, IReadOnlyCollection<string>? companionIds = null, CancellationToken ct = default)
    {
        var preview = GetPreview(previewId);
        if (preview is null) return "This preview is gone. Preview again.";
        try
        {
            var project = ParseProject(preview.ProjectUrl);
            var repositories = await ListChosenAsync(project, preview.Repositories.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
                LockField, "Some of the previewed repositories are no longer in the Azure DevOps project. Preview again.", ct);
            return await _locker.CheckAsync(project, ToLock(preview, repositories, companionIds ?? []), rename, ct);
        }
        catch (PlanValidationException ex)
        {
            return string.Join(" ", ex.Errors.Values);
        }
    }

    /// <summary>
    /// The repositories a run from <paramref name="preview"/> would lock: every one
    /// but those with no extension that are not getting a companion repository.
    /// </summary>
    private static List<AzureDevOpsRepository> ToLock(
        MigrationPreview preview, IReadOnlyList<AzureDevOpsRepository> repositories, IEnumerable<string> companionIds)
    {
        var withoutExtension = preview.CompanionRepositories.Select(c => c.RepositoryId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var companions = companionIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return repositories.Where(r => !withoutExtension.Contains(r.Id) || companions.Contains(r.Id)).ToList();
    }

    /// <summary>
    /// The companion repositories asked for, kept only for repositories the
    /// preview found with no extension in them: a page cannot have any other
    /// repository moved on its own. Each name must be one GitHub accepts, and
    /// differ from the main repository's and every other companion's.
    /// </summary>
    private static List<MigrationCompanionRequest> CompanionsFor(
        MigrationPreview preview, string repositoryName, IReadOnlyList<MigrationCompanionRequest> asked)
    {
        var found = preview.CompanionRepositories.Select(c => c.RepositoryId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var errors = new Dictionary<string, string>();
        var companions = new List<MigrationCompanionRequest>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { repositoryName };
        foreach (var companion in asked.Where(c => found.Contains(c.SourceRepositoryId)).DistinctBy(c => c.SourceRepositoryId, StringComparer.OrdinalIgnoreCase))
        {
            var field = CompanionField(companion.SourceRepositoryId);
            var name = (companion.RepositoryName ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                errors[field] = "Give the repository a name, or turn this off to leave the repository behind.";
            }
            else if (!CompanionNameRegex.IsMatch(name))
            {
                errors[field] = "GitHub repository names can only contain letters, digits, hyphens, underscores and full stops, "
                    + "and can be at most 100 characters long.";
            }
            else if (!taken.Add(name))
            {
                errors[field] = "Another repository in this migration already has that name. Pick a different one.";
            }
            companions.Add(companion with { RepositoryName = name });
        }
        if (errors.Count > 0) throw new PlanValidationException(errors);
        return companions;
    }

    private static readonly System.Text.RegularExpressions.Regex CompanionNameRegex = new(GitHubWorkspaceRepositoryService.NamePattern);

    /// <summary>How many earlier migrations the page lists at first, and adds on each Show more.</summary>
    public const int HistoryPageSize = 25;

    /// <summary>
    /// The organisation's migrations, newest first: the first <paramref name="take"/>
    /// of those whose customer, Azure DevOps project or GitHub repository contains
    /// <paramref name="search"/> (all of them when it is blank), and how many match in all.
    /// </summary>
    public async Task<RepositoryMigrationHistoryPage> ListHistoryAsync(
        string? search = null, int take = HistoryPageSize, CancellationToken ct = default)
    {
        var query = _db.RepositoryMigrations.AsNoTracking();
        var term = (search ?? string.Empty).Trim();
        if (term.Length > 0)
        {
            var pattern = $"%{ObjectExplorer.Explore.ObjectSearchService.EscapeLike(term)}%";
            query = query.Where(m => EF.Functions.ILike(m.CustomerName, pattern, "\\")
                || EF.Functions.ILike(m.SourceProject, pattern, "\\")
                || (m.RepositoryFullName != null && EF.Functions.ILike(m.RepositoryFullName, pattern, "\\")));
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(Math.Max(take, 1))
            .Select(m => new
            {
                m.Id, m.CreatedAt, m.CustomerName, m.ShortName, m.SourceProject, m.SourceProjectUrl, m.SourceRepositoryIds,
                m.TemplateKey, m.AddTemplateExtensions, m.SharedExtension, m.RepositoryFullName, m.RepositoryUrl, m.CompanionRepositories,
                SolutionId = m.Project != null && m.Project.DeletedAt == null ? m.ProjectId : null,
                SolutionSlug = m.Project != null && m.Project.DeletedAt == null ? m.Project.Slug : null,
                StartedBy = m.CreatedByUser != null ? (m.CreatedByUser.DisplayName != "" ? m.CreatedByUser.DisplayName : m.CreatedByUser.Email) : null,
                m.Succeeded, m.Message, m.SourcesLocked, m.SourcesRenamed,
            })
            .ToListAsync(ct);

        return new RepositoryMigrationHistoryPage(
            rows.Select(m => new RepositoryMigrationHistoryRow(
                m.Id, m.CreatedAt, m.CustomerName, m.SourceProject, m.SourceProjectUrl,
                m.RepositoryFullName, m.RepositoryUrl, m.SolutionId, m.SolutionSlug, m.StartedBy, m.Succeeded, m.Message,
                m.SourceRepositoryIds.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                m.ShortName, m.TemplateKey, m.AddTemplateExtensions,
                (m.CompanionRepositories ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                m.SourcesLocked, m.SourcesRenamed, m.SharedExtension))
                .ToList(),
            total);
    }

    /// <summary>
    /// The workspace plan a migration's template is generated from: the
    /// template's own defaults, the customer's name, no examples, and the
    /// template's modules only when its extensions are wanted. Validated the way
    /// New Workspace validates, so a bad template or name is refused here rather
    /// than after the repositories were cloned.
    /// </summary>
    private async Task<MigrationTarget> BuildTargetAsync(MigrationTargetInput input, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>();
        var key = (input.TemplateKey ?? string.Empty).Trim();
        var customer = (input.CustomerName ?? string.Empty).Trim();
        var shortName = (input.ShortName ?? string.Empty).Trim();
        var template = key.Length == 0 ? null : await _templates.GetByKeyAsync(key, ct);
        if (template is null || template.DeletedAt is not null)
        {
            errors[TemplateField] = key.Length == 0 ? "Choose the template the new repository is laid out by." : "That template no longer exists. Choose another.";
        }
        var shared = input.SharedExtension;
        if (customer.Length == 0)
        {
            errors[CustomerField] = shared
                ? "Enter the shared extension's name, for example SharePoint Site Connector."
                : "Enter the customer's name, for example CRONUS A/S.";
        }
        var folderNames = new Dictionary<string, string>(StringComparer.Ordinal);
        // A shared extension sits at the repository's root, so it has no folder to name.
        foreach (var (source, raw) in (shared ? null : input.FolderNames) ?? new Dictionary<string, string>())
        {
            var name = (raw ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(source) || name.Length == 0) continue; // blank puts the folder back to its own name
            if (FolderProblem(name) is { } problem)
            {
                errors[FolderField] = problem;
                break;
            }
            folderNames[source] = name;
        }
        if (errors.Count > 0) throw new PlanValidationException(errors);

        var versions = await _versions.GetActiveAsync(ct: ct);
        var (application, runtime) = TemplateDefaultsResolver.ResolveApplicationAndRuntime(template!, versions);
        var plan = new ProjectPlan(
            TemplateKey: template!.Key,
            WorkspaceName: customer,
            ShortName: shared ? string.Empty : shortName,
            ExtensionPrefix: string.Empty,
            Brief: string.Empty,
            Description: string.Empty,
            ApplicationVersion: application,
            RuntimeVersion: runtime,
            CoreIdRangeFrom: template.CoreIdRangeFrom,
            CoreIdRangeTo: template.CoreIdRangeTo,
            IncludeExamples: false,
            SelectedExtensionPaths: [],
            SelectedModuleKeys: input.AddTemplateExtensions && !shared
                ? await _templates.GetDefaultModuleKeysAsync(template.Key, ct)
                : [],
            // The customer's own tenant when their solution knows it, so the
            // launch configurations point at their environments; blank otherwise,
            // as New Workspace leaves it when nobody typed one.
            TenantId: shared ? string.Empty : await TenantIdAsync(customer, ct) ?? string.Empty);
        plan = plan with { ExtensionPrefix = await _generation.ResolveExtensionPrefixAsync(plan, ct) };

        var problems = await _generation.ValidateWorkspaceAsync(plan, ct);
        if (problems.Count > 0)
        {
            var mapped = new Dictionary<string, string>();
            foreach (var (field, message) in problems)
            {
                var target = field switch
                {
                    "WorkspaceName" => CustomerField,
                    "ShortName" => ShortNameField,
                    _ => TemplateField,
                };
                // The workspace's rules speak of a customer; a shared extension's name only names its solution.
                var said = shared && target == CustomerField
                    ? $"Enter a name of at most {CustomerNaming.MaxLength} characters, for example SharePoint Site Connector."
                    : message;
                mapped[target] = mapped.TryGetValue(target, out var before) ? before + " " + said : said;
            }
            throw new PlanValidationException(mapped);
        }

        if (shared)
        {
            // Laid out as New Extension lays one out (#1875). The template's app.json
            // is only the shape the moved one is rebuilt on: its id, name, version,
            // ranges and dependencies stay the extension's own. No production version
            // either: a shared extension runs on many customers' environments.
            var extensionPlan = new StandaloneExtensionPlan(
                TemplateKey: template.Key,
                ExtensionName: ScaffoldExtensionName(customer),
                Brief: string.Empty,
                Description: string.Empty,
                ApplicationVersion: application,
                RuntimeVersion: runtime,
                IdRangeFrom: template.CoreIdRangeFrom,
                IdRangeTo: template.CoreIdRangeTo,
                IncludeExamples: false,
                // The organisation's publisher wins when it has one; this is only the
                // fallback New Workspace uses too (GenerationNaming.ResolvePublisher).
                Publisher: template.Defaults.Publisher ?? string.Empty,
                Dependencies: []);
            var extensionProblems = await _generation.ValidateExtensionAsync(extensionPlan, ct: ct);
            if (extensionProblems.Count > 0)
            {
                throw new PlanValidationException(new Dictionary<string, string>
                {
                    [TemplateField] = string.Join(" ", extensionProblems.Values),
                });
            }
            return new MigrationTarget(template.Key, template.Name, customer, AddTemplateExtensions: false, plan)
            {
                ExtensionPlan = extensionPlan,
            };
        }

        return new MigrationTarget(template.Key, template.Name, customer, input.AddTemplateExtensions, plan,
            await ProductionVersionAsync(customer, ct))
        {
            FolderNames = folderNames,
        };
    }

    /// <summary>
    /// A name New Extension accepts, made from the shared extension's: letters, digits and
    /// spaces, starting with a letter. It only names the template's scaffold, which the
    /// moved extension replaces, so the Admin is never refused over a dash or a dot (#1875).
    /// </summary>
    internal static string ScaffoldExtensionName(string name)
    {
        var kept = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : ' ').ToArray());
        var cleaned = string.Join(' ', kept.Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimStart("0123456789 ".ToCharArray());
        if (cleaned.Length == 0) cleaned = "Shared Extension";
        return cleaned.Length > CustomerNaming.MaxExtensionNameLength ? cleaned[..CustomerNaming.MaxExtensionNameLength].TrimEnd() : cleaned;
    }

    private static readonly System.Text.RegularExpressions.Regex FolderPattern =
        new(@"^[\p{L}0-9][\p{L}0-9 ._-]*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ReservedFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Why <paramref name="name"/> can't be a moved extension's folder, or null
    /// when it can: one folder (no slashes), starting with a letter or digit, of
    /// letters, digits, spaces, dots, dashes and underscores, and a name Windows
    /// accepts too, since the team clones the repository there.
    /// </summary>
    internal static string? FolderProblem(string name)
    {
        if (name.Length > MaxFolderLength) return $"A folder name can be at most {MaxFolderLength} characters.";
        if (ReservedFolderNames.Contains(name.Split('.')[0].TrimEnd()))
        {
            return $"\"{name}\" is a name Windows keeps for itself, so the folder could not be cloned there. Choose another.";
        }
        if (!FolderPattern.IsMatch(name) || name.EndsWith('.'))
        {
            return $"\"{name}\" can't be a folder name. Start with a letter or digit, and use only letters, digits, spaces, dots, dashes and underscores.";
        }
        return null;
    }

    /// <summary>
    /// The customer's Entra tenant, when a solution of their name knows it: the
    /// one its Business Central connection is set up with, else the one its
    /// environments were read from.
    /// </summary>
    private async Task<string?> TenantIdAsync(string customer, CancellationToken ct)
    {
        var lower = customer.ToLowerInvariant();
        var solution = await _db.OeProjects.AsNoTracking()
            .Where(p => p.DeletedAt == null && p.Name.ToLower() == lower)
            .Select(p => new
            {
                p.BcTenantId,
                FromEnvironments = p.Environments
                    .Where(e => e.AadTenantId != null && e.MissingSince == null && e.SoftDeletedOn == null)
                    .Select(e => e.AadTenantId)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);
        return (solution?.BcTenantId ?? solution?.FromEnvironments)?.ToString();
    }

    /// <summary>
    /// The Business Central version the customer runs in production, when a
    /// solution of their name already exists and has seen its environments: the
    /// lowest, if it has several, since every app has to install on all of them.
    /// Null when there is no such solution or no production environment.
    /// </summary>
    private async Task<string?> ProductionVersionAsync(string customer, CancellationToken ct)
    {
        var lower = customer.ToLowerInvariant();
        var versions = await _db.OeProjectEnvironments.AsNoTracking()
            .Where(e => e.Project!.DeletedAt == null && e.Project.Name.ToLower() == lower
                && e.Type.ToLower() == "production" && e.MissingSince == null && e.SoftDeletedOn == null && e.Version != null)
            .Select(e => e.Version!)
            .ToListAsync(ct);
        return versions
            .Select(v => (Text: v, Parsed: Version.TryParse(v, out var parsed) ? parsed : null))
            .Where(v => v.Parsed is not null)
            .OrderBy(v => v.Parsed)
            .Select(v => v.Text)
            .FirstOrDefault();
    }

    /// <summary>
    /// The repositories with ids <paramref name="ids"/>, listed from Azure DevOps
    /// again rather than taken from the page, so only a repository that really is
    /// in the project is ever cloned.
    /// </summary>
    private async Task<List<AzureDevOpsRepository>> ListChosenAsync(
        AzureDevOpsProject project, IReadOnlySet<string> ids, string field, string missing, CancellationToken ct)
    {
        var token = await RequireTokenAsync(ct);
        var listed = await ListAsync(project, token, ct);
        var repositories = listed.Where(r => ids.Contains(r.Id)).ToList();
        if (repositories.Count != ids.Count) throw Refuse(field, missing);
        return repositories;
    }

    private AmbientOrganizationScope.OrganizationIdentity RequireIdentity(string what)
    {
        var identity = AmbientOrganizationScope.OrganizationIdentity.FromContext(_org, what);
        return identity.UserId is null
            ? throw new InvalidOperationException($"{what} needs a signed-in person.")
            : identity;
    }

    private static AzureDevOpsProject ParseProject(string? projectAddress)
    {
        if (string.IsNullOrWhiteSpace(projectAddress))
        {
            throw Refuse(ProjectField, "Enter the address of the Azure DevOps project.");
        }
        if (!AzureDevOpsProject.TryParse(projectAddress, out var project))
        {
            throw Refuse(ProjectField,
                "That isn't the address of an Azure DevOps project. Copy it from your browser while the project is open, "
                + "for example https://dev.azure.com/cronus/Sales.");
        }
        return project!;
    }

    private async Task<string> RequireTokenAsync(CancellationToken ct)
    {
        var token = await _tokens.ResolveTokenAsync(RepositoryProvider.AzureDevOps, ct);
        if (string.IsNullOrEmpty(token))
        {
            throw Refuse(ProjectField,
                "You don't have an Azure DevOps token yet. Add one with the Code (Read) scope under Account → Repository access.");
        }
        return token;
    }

    private async Task<IReadOnlyList<AzureDevOpsRepository>> ListAsync(AzureDevOpsProject project, string token, CancellationToken ct)
    {
        try
        {
            return await _azureDevOps.ListRepositoriesAsync(project, token, ct);
        }
        catch (AzureDevOpsApiException ex)
        {
            throw Refuse(ProjectField, ex.Message);
        }
    }

    private static PlanValidationException Refuse(string field, string message) =>
        new(new Dictionary<string, string> { [field] = message });
}

/// <summary>An Azure DevOps project and the repositories in it.</summary>
public sealed record SourceProjectListing(AzureDevOpsProject Project, IReadOnlyList<AzureDevOpsRepository> Repositories);

/// <summary>How the Admin wants the repository created, as the page sends it.</summary>
/// <param name="ReplaceExistingSolution">
/// Delete the solution that already has the customer's name first. Honoured only
/// when that solution came from an earlier migration whose repository is gone.
/// </param>
/// <param name="Companions">
/// A repository of its own for each listed repository with no extension (#1827),
/// by Azure DevOps id; one left out stays behind.
/// </param>
/// <param name="LockSources">Make the moved Azure DevOps repositories read-only once the GitHub repository holds the code (#1829).</param>
/// <param name="RenameSources">Also rename them to <c>&lt;name&gt;-ARCHIVED</c>; only with <paramref name="LockSources"/>.</param>
public sealed record MigrationCreateInput(
    string? RepositoryName,
    bool IsPrivate = true,
    bool AddPipelines = true,
    bool ReplaceExistingSolution = false,
    IReadOnlyList<MigrationCompanionRequest>? Companions = null,
    bool LockSources = false,
    bool RenameSources = false)
{
    /// <summary>The companions asked for; never null.</summary>
    public IReadOnlyList<MigrationCompanionRequest> CompanionRepositories => Companions ?? [];
}

/// <summary>One earlier migration, as the page lists it.</summary>
/// <param name="SolutionId">The solution it created, while that solution still exists.</param>
/// <param name="SourceRepositoryIds">
/// Azure DevOps's ids for the repositories it moved, so Migrate again can tick the
/// same ones. Empty on runs from before they were kept.
/// </param>
public sealed record RepositoryMigrationHistoryRow(
    int Id,
    DateTime CreatedAt,
    string CustomerName,
    string SourceProject,
    string SourceProjectUrl,
    string? RepositoryFullName,
    string? RepositoryUrl,
    int? SolutionId,
    string? SolutionSlug,
    string? StartedBy,
    bool Succeeded,
    string? Message,
    IReadOnlyList<string> SourceRepositoryIds,
    string? ShortName,
    string TemplateKey,
    bool AddTemplateExtensions,
    IReadOnlyList<string>? CompanionRepositories = null,
    bool SourcesLocked = false,
    bool SourcesRenamed = false,
    bool SharedExtension = false);

/// <summary>A page of earlier migrations, and how many match in all.</summary>
public sealed record RepositoryMigrationHistoryPage(IReadOnlyList<RepositoryMigrationHistoryRow> Rows, int Total);

/// <summary>What the Admin chose to move the repositories into, as the page sends it.</summary>
/// <param name="ShortName">Optional short form of the customer's name, as on New Workspace.</param>
/// <param name="AddTemplateExtensions">Whether the template's own extensions and modules come along too.</param>
/// <param name="FolderNames">
/// Folder names the Admin gave moved extensions on the preview, by
/// <see cref="MigrationExtension.Source"/> (#1830). A blank name puts the folder back to its own.
/// </param>
/// <param name="SharedExtension">
/// Move one extension on its own as a shared extension (#1875): <paramref name="CustomerName"/>
/// is then the extension's name, and the short name, folder names and template extensions are ignored.
/// </param>
public sealed record MigrationTargetInput(
    string? TemplateKey,
    string? CustomerName,
    string? ShortName = null,
    bool AddTemplateExtensions = false,
    IReadOnlyDictionary<string, string>? FolderNames = null,
    bool SharedExtension = false);
