using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.Testing;

/// <summary>
/// Creating and changing test pipelines (v14). A test pipeline runs the test apps one
/// build pipeline compiles, on the Business Central version it names, when it says.
/// Runs themselves arrive with the test host; this is the setup and its lists. Anyone who
/// may manage the solution may change its test pipelines, as with its other pipelines.
/// See <c>.design/test-pipelines.md</c>.
/// </summary>
public sealed class TestPipelineService
{
    public const int MaxNameLength = 200;

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly ProjectAccess _access;
    private readonly TimeProvider _clock;
    private readonly ILogger<TestPipelineService> _logger;

    public TestPipelineService(AppDbContext db, IOrganizationContext orgContext, ProjectAccess access, TimeProvider clock, ILogger<TestPipelineService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _access = access;
        _clock = clock;
        _logger = logger;
    }

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organisation in scope; test pipeline changed outside an authenticated request.");

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The live test pipelines of one solution, or of every solution the caller can see
    /// when <paramref name="projectId"/> is null, ordered by solution and name. Archived
    /// ones are left out unless <paramref name="includeArchived"/>.
    /// </summary>
    public async Task<List<TestPipelineRow>> ListAsync(int? projectId = null, bool includeArchived = false, CancellationToken ct = default)
    {
        var query = _db.OeTestPipelines.AsNoTracking().Where(t => t.Project!.DeletedAt == null);
        if (projectId is { } pid)
        {
            await _access.EnsureCanViewAsync(pid, ct);
            query = query.Where(t => t.ProjectId == pid);
        }
        else
        {
            var visible = ProjectAccess.VisibleProjectPredicate(await _access.GetSnapshotAsync(ct));
            query = query.Where(t => _db.OeProjects.Where(visible).Any(v => v.Id == t.ProjectId));
        }
        if (!includeArchived) query = query.Where(t => t.ArchivedAt == null);

        return await query
            .OrderBy(t => t.Project!.Name).ThenBy(t => t.Name).ThenBy(t => t.Id)
            .Select(t => new TestPipelineRow(
                t.Id, t.ProjectId, t.Project!.Name, t.Name,
                t.BuildPipelineId, t.BuildPipeline!.Name, t.BuildPipeline.DeletedAt != null,
                t.BcVersion, t.RunsWhen, t.DisabledAt, t.ArchivedAt))
            .ToListAsync(ct);
    }

    /// <summary>One test pipeline with its solution and build pipeline, or null when it doesn't exist in this organisation.</summary>
    public async Task<OeTestPipeline?> GetAsync(int id, CancellationToken ct = default)
    {
        var projectId = await _db.OeTestPipelines.AsNoTracking()
            .Where(t => t.Id == id && t.Project!.DeletedAt == null)
            .Select(t => (int?)t.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (projectId is null) return null;
        await _access.EnsureCanViewAsync(projectId.Value, ct);
        return await _db.OeTestPipelines.AsNoTracking()
            .Include(t => t.Project)
            .Include(t => t.BuildPipeline)
            .Include(t => t.CreatedByUser)
            .FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    /// <summary>Whether the caller may change <paramref name="id"/>: they may manage its solution. False when it doesn't exist.</summary>
    public async Task<bool> CanManageAsync(int id, CancellationToken ct = default)
    {
        var owner = await _db.OeTestPipelines.AsNoTracking()
            .Where(t => t.Id == id && t.Project!.DeletedAt == null)
            .Select(t => new { t.ProjectId, OwnerId = t.Project!.CreatedByUserId })
            .FirstOrDefaultAsync(ct);
        return owner is not null && await _access.CanManageAsync(owner.ProjectId, owner.OwnerId, ct);
    }

    /// <summary>
    /// The build pipelines of <paramref name="projectId"/> a test pipeline may follow, with
    /// whether each compiles test apps, for the form to offer and explain.
    /// </summary>
    public async Task<List<TestableBuildPipeline>> ListBuildPipelinesAsync(int projectId, CancellationToken ct = default)
    {
        await _access.EnsureCanViewAsync(projectId, ct);
        return await _db.OePipelines.AsNoTracking()
            .Where(p => p.ProjectId == projectId && p.DeletedAt == null)
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Select(p => new TestableBuildPipeline(p.Id, p.Name, p.CompileTestApps))
            .ToListAsync(ct);
    }

    /// <summary>Creates a test pipeline under a solution. Returns its id.</summary>
    /// <exception cref="PlanValidationException">Keyed by Project, Name, BuildPipelineId, BcVersion or RunsWhen.</exception>
    public async Task<int> CreateAsync(TestPipelineInput input, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        await EnsureCanManageProjectAsync(input.ProjectId, ct);
        var name = await ValidateAsync(input, existingId: null, ct);

        var now = Now;
        var pipeline = new OeTestPipeline
        {
            OrganizationId = orgId,
            ProjectId = input.ProjectId,
            BuildPipelineId = input.BuildPipelineId,
            Name = name,
            BcVersion = input.BcVersion,
            RunsWhen = input.RunsWhen,
            CreatedByUserId = _orgContext.CurrentUserId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.OeTestPipelines.Add(pipeline);
        try
        {
            await SaveTranslatingNameClashAsync(ct);
        }
        catch
        {
            // The page keeps its DbContext: a refused insert must not ride along on the next save.
            _db.Entry(pipeline).State = EntityState.Detached;
            throw;
        }

        _logger.LogInformation("Created test pipeline {TestPipelineId} ({Name}) for solution {ProjectId}, following build pipeline {BuildPipelineId}.",
            pipeline.Id, name, input.ProjectId, input.BuildPipelineId);
        return pipeline.Id;
    }

    /// <summary>Changes a test pipeline's name, build pipeline, version and trigger. Its solution can't change.</summary>
    /// <exception cref="PlanValidationException">As <see cref="CreateAsync"/>, or on TestPipeline when it no longer exists or is archived.</exception>
    public async Task UpdateAsync(int id, TestPipelineInput input, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var pipeline = await LoadForWriteAsync(id, ct);
        if (pipeline.ArchivedAt is not null)
        {
            throw Validation("TestPipeline", "This test pipeline is archived. Restore it before changing it.");
        }
        var name = await ValidateAsync(input with { ProjectId = pipeline.ProjectId }, existingId: pipeline.Id, ct);

        pipeline.Name = name;
        pipeline.BuildPipelineId = input.BuildPipelineId;
        pipeline.BcVersion = input.BcVersion;
        pipeline.RunsWhen = input.RunsWhen;
        pipeline.UpdatedAt = Now;
        await SaveOrForgetAsync(pipeline, ct);
        _logger.LogInformation("Updated test pipeline {TestPipelineId} ({Name}).", pipeline.Id, name);
    }

    /// <summary>Stops or resumes a test pipeline starting runs. Doing it twice changes nothing.</summary>
    public async Task SetDisabledAsync(int id, bool disabled, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var pipeline = await LoadForWriteAsync(id, ct);
        if (!disabled && pipeline.ArchivedAt is not null)
        {
            throw Validation("TestPipeline", "This test pipeline is archived. Restore it before enabling it.");
        }
        if ((pipeline.DisabledAt is not null) == disabled) return;
        pipeline.DisabledAt = disabled ? Now : null;
        pipeline.UpdatedAt = Now;
        await SaveOrForgetAsync(pipeline, ct);
        _logger.LogInformation("{Action} test pipeline {TestPipelineId}.", disabled ? "Disabled" : "Enabled", id);
    }

    /// <summary>
    /// Archives or restores a test pipeline. Archiving also disables it and frees its name;
    /// restoring leaves it disabled, so nothing runs until someone enables it. Restoring
    /// refuses when another live test pipeline has taken the name since.
    /// </summary>
    public async Task SetArchivedAsync(int id, bool archived, CancellationToken ct = default)
    {
        RequireOrganizationId();
        var pipeline = await LoadForWriteAsync(id, ct);
        if ((pipeline.ArchivedAt is not null) == archived) return;
        var now = Now;
        if (archived)
        {
            pipeline.ArchivedAt = now;
            pipeline.DisabledAt ??= now;
        }
        else
        {
            pipeline.ArchivedAt = null;
        }
        pipeline.UpdatedAt = now;
        try
        {
            await SaveOrForgetAsync(pipeline, ct);
        }
        catch (PlanValidationException) when (!archived)
        {
            throw Validation("Name", "Another test pipeline in this solution has taken this name since. Rename or archive that one, then restore this one.");
        }
        _logger.LogInformation("{Action} test pipeline {TestPipelineId}.", archived ? "Archived" : "Restored", id);
    }

    private async Task<OeTestPipeline> LoadForWriteAsync(int id, CancellationToken ct)
    {
        var pipeline = await _db.OeTestPipelines
            .Include(t => t.Project)
            .FirstOrDefaultAsync(t => t.Id == id && t.Project!.DeletedAt == null, ct)
            ?? throw Validation("TestPipeline", "This test pipeline no longer exists.");
        await _access.EnsureCanManageAsync(pipeline.ProjectId, pipeline.Project!.CreatedByUserId, ct);
        return pipeline;
    }

    private async Task EnsureCanManageProjectAsync(int projectId, CancellationToken ct)
    {
        var owner = await _db.OeProjects.AsNoTracking()
            .Where(p => p.Id == projectId && p.DeletedAt == null)
            .Select(p => new { p.CreatedByUserId })
            .FirstOrDefaultAsync(ct)
            ?? throw Validation("Project", "Choose a solution for this test pipeline.");
        await _access.EnsureCanManageAsync(projectId, owner.CreatedByUserId, ct);
    }

    /// <summary>Checks every field and returns the trimmed name. Throws with every problem at once.</summary>
    private async Task<string> ValidateAsync(TestPipelineInput input, int? existingId, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>();
        var name = (input.Name ?? string.Empty).Trim();
        if (name.Length == 0) errors["Name"] = "Enter a name for this test pipeline.";
        else if (name.Length > MaxNameLength) errors["Name"] = $"Keep the name to {MaxNameLength} characters or fewer.";
        else if (await _db.OeTestPipelines.AsNoTracking().AnyAsync(
                     t => t.ProjectId == input.ProjectId && t.Name == name && t.ArchivedAt == null && t.Id != existingId, ct))
        {
            errors["Name"] = "Another test pipeline in this solution already has this name. Type a different name.";
        }

        var build = await _db.OePipelines.AsNoTracking()
            .Where(p => p.Id == input.BuildPipelineId && p.ProjectId == input.ProjectId && p.DeletedAt == null)
            .Select(p => new { p.Name, p.CompileTestApps })
            .FirstOrDefaultAsync(ct);
        if (build is null)
        {
            errors["BuildPipelineId"] = "Choose a build pipeline from this solution.";
        }
        else if (!build.CompileTestApps)
        {
            errors["BuildPipelineId"] = $"{build.Name} doesn't compile test apps. Turn on \"Compile test apps\" on that build pipeline first.";
        }

        if (!TestPipelineVersion.All.Contains(input.BcVersion)) errors["BcVersion"] = "Choose which Business Central version to test on.";
        if (!TestPipelineTrigger.All.Contains(input.RunsWhen)) errors["RunsWhen"] = "Choose when tests run.";

        if (errors.Count > 0) throw new PlanValidationException(errors);
        return name;
    }

    /// <summary>
    /// Saves, and on any failure forgets the pipeline's unsaved changes: a page keeps its
    /// DbContext between clicks, and the next action must read what is stored, not a
    /// change that was refused.
    /// </summary>
    private async Task SaveOrForgetAsync(OeTestPipeline pipeline, CancellationToken ct)
    {
        try
        {
            await SaveTranslatingNameClashAsync(ct);
        }
        catch
        {
            _db.Entry(pipeline).State = EntityState.Detached;
            throw;
        }
    }

    private async Task SaveTranslatingNameClashAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            throw Validation("Name", "Another test pipeline in this solution already has this name. Type a different name.");
        }
    }

    private static PlanValidationException Validation(string field, string message) =>
        new(new Dictionary<string, string> { [field] = message });
}

/// <summary>What the test pipeline form sends.</summary>
public sealed record TestPipelineInput(int ProjectId, string? Name, int BuildPipelineId, string BcVersion, string RunsWhen);

/// <summary>A test pipeline as lists show it.</summary>
public sealed record TestPipelineRow(
    int Id, int ProjectId, string ProjectName, string Name,
    int BuildPipelineId, string BuildPipelineName, bool BuildPipelineDeleted,
    string BcVersion, string RunsWhen, DateTime? DisabledAt, DateTime? ArchivedAt);

/// <summary>A build pipeline a test pipeline could follow.</summary>
public sealed record TestableBuildPipeline(int Id, string Name, bool CompileTestApps);
