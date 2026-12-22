using System.Text;
using System.Text.Json;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Tomlyn;
using Tomlyn.Serialization;

namespace ALDevToolbox.Services.Generation;

/// <summary>
/// Serialises a generated project's form-post shape to <c>workspace.aldt.toml</c>
/// and parses such a file back into a <see cref="ProjectPlan"/> or
/// <see cref="StandaloneExtensionPlan"/>. Lets users save a workspace's settings
/// alongside the generated ZIP and re-import them later — see Milestone P2.3 in
/// <c>.design/milestones.md</c>.
/// </summary>
/// <remarks>
/// The DB remains the source of truth: parsing validates the referenced template
/// against live rows, refusing a file that points at a deleted or missing one.
/// Module keys are kept as saved, deleted or not: the list records what the
/// workspace was generated with (#1328). Publisher is derived from the picked template's defaults
/// rather than persisted in the config file, so a reused workspace config always
/// reflects the current template setup.
/// </remarks>
public class WorkspaceConfigService
{
    /// <summary>Schema version baked into emitted files. Bump when the on-disk shape changes.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The kind value emitted for a workspace config.</summary>
    public const string WorkspaceKind = "workspace";

    /// <summary>The kind value emitted for a standalone-extension config.</summary>
    public const string ExtensionKind = "extension";

    /// <summary>Filename written into the generated ZIP and accepted by the import action.</summary>
    public const string FileName = "workspace.aldt.toml";

    private static readonly TomlSerializerOptions TomlOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false,
    };

    private readonly AppDbContext _db;

    public WorkspaceConfigService(AppDbContext db)
    {
        _db = db;
    }

    // ===== Build (no DB access) =====

    /// <summary>
    /// Serialises a workspace plan plus the identities (GUIDs, names, folders,
    /// id-ranges) of every generated extension. The identity block is what lets
    /// a later sibling-extension import declare real dependencies and avoid
    /// id-range collisions; pass an empty list when no identities are available
    /// (e.g. legacy callers). <paramref name="codeWorkspaceFileName"/> is the
    /// name the workspace's <c>.code-workspace</c> file was written under, so an
    /// extension added later rewrites that file rather than one named after the
    /// organisation's folder style as it stands then (#1615).
    /// </summary>
    public string BuildWorkspace(
        ProjectPlan plan, IReadOnlyList<WorkspaceExtensionIdentity> extensions, string? codeWorkspaceFileName = null)
    {
        var doc = new WorkspaceDoc
        {
            SchemaVersion = CurrentSchemaVersion,
            Kind = WorkspaceKind,
            Workspace = new WorkspaceSection
            {
                Template = plan.TemplateKey,
                Name = plan.WorkspaceName,
                ShortName = plan.ShortName ?? string.Empty,
                Brief = plan.Brief,
                Description = plan.Description,
                ApplicationVersion = plan.ApplicationVersion,
                RuntimeVersion = plan.RuntimeVersion,
                CoreIdRangeFrom = plan.CoreIdRangeFrom,
                CoreIdRangeTo = plan.CoreIdRangeTo,
                IncludeExamples = plan.IncludeExamples,
                ExtensionPrefix = plan.ExtensionPrefix,
                SelectedExtensions = plan.SelectedExtensionPaths.ToList(),
                Modules = plan.SelectedModuleKeys.ToList(),
                TenantId = plan.TenantId,
                CreateTestApps = plan.CreateTestApps,
                CodeWorkspace = codeWorkspaceFileName ?? string.Empty,
                Extensions = extensions
                    .Select(e => new ExtensionIdentitySection
                    {
                        Kind = e.Kind,
                        Key = e.Key ?? string.Empty,
                        Id = e.Id.ToString(),
                        Name = e.Name,
                        Folder = e.Folder,
                        Publisher = e.Publisher,
                        IdRangeFrom = e.IdRangeFrom,
                        IdRangeTo = e.IdRangeTo,
                        SourceRepository = e.SourceRepository,
                        SourceCommit = e.SourceCommit,
                    })
                    .ToList(),
            },
        };
        return PrependHeader(TomlSerializer.Serialize(doc, TomlOptions));
    }

    /// <summary>
    /// Serialises a standalone-extension plan to its <c>workspace.aldt.toml</c>
    /// form. Mirrors <see cref="BuildWorkspace"/> but uses the extension shape.
    /// </summary>
    public string BuildExtension(StandaloneExtensionPlan plan)
    {
        var doc = new ExtensionDoc
        {
            SchemaVersion = CurrentSchemaVersion,
            Kind = ExtensionKind,
            Extension = new ExtensionSection
            {
                Template = plan.TemplateKey,
                Name = plan.ExtensionName,
                Brief = plan.Brief,
                Description = plan.Description,
                Publisher = plan.Publisher,
                ApplicationVersion = plan.ApplicationVersion,
                RuntimeVersion = plan.RuntimeVersion,
                IdRangeFrom = plan.IdRangeFrom,
                IdRangeTo = plan.IdRangeTo,
                IncludeExamples = plan.IncludeExamples,
                Dependencies = plan.Dependencies
                    .Select(d => new DependencyConfig
                    {
                        Id = d.DepId,
                        Name = d.DepName,
                        Publisher = d.DepPublisher,
                        Version = d.DepVersion,
                    })
                    .ToList(),
            },
        };
        return PrependHeader(TomlSerializer.Serialize(doc, TomlOptions));
    }

    private static string PrependHeader(string body) =>
        new StringBuilder()
            .AppendLine("# AL Workbench project config.")
            .AppendLine("# Re-import this file from /templates/workspace or /templates/extension to recreate the")
            .AppendLine("# project with the same settings, or scaffold a sibling extension against the")
            .AppendLine("# same workspace shape.")
            .Append(body)
            .ToString();

    // ===== Parse (validates against the DB) =====

    /// <summary>
    /// Parses the supplied TOML and validates it against the live database.
    /// Returns whichever shape the file declared via its <c>kind</c> key. Throws
    /// <see cref="PlanValidationException"/> when the file is malformed, points
    /// at a missing/deleted template; the errors dictionary is keyed for inline
    /// display by the caller. Module keys that name no live module are kept as
    /// saved, not refused: see <c>BuildWorkspaceImportAsync</c>.
    /// </summary>
    public async Task<WorkspaceConfigImport> ParseAsync(string toml, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(toml))
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["File"] = "The file is empty.",
            });
        }

        UnionDoc doc;
        try
        {
            doc = TomlSerializer.Deserialize<UnionDoc>(toml, TomlOptions) ?? new UnionDoc();
        }
        catch (Tomlyn.TomlException tex)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["File"] = $"Failed to parse TOML: {tex.Message}",
            });
        }
        catch (Exception ex)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["File"] = $"Failed to parse TOML: {ex.Message}",
            });
        }

        if (doc.SchemaVersion != CurrentSchemaVersion)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["SchemaVersion"] = $"Unsupported schema_version '{doc.SchemaVersion}'. Expected {CurrentSchemaVersion}.",
            });
        }

        return doc.Kind switch
        {
            WorkspaceKind => new WorkspaceConfigImport(
                WorkspaceKind,
                await BuildWorkspaceImportAsync(doc, ct),
                null,
                ParseExtensions(doc.Workspace?.Extensions),
                ParseCodeWorkspaceFileName(doc.Workspace?.CodeWorkspace)),
            ExtensionKind => new WorkspaceConfigImport(
                ExtensionKind,
                null,
                await BuildExtensionImportAsync(doc, ct),
                Array.Empty<WorkspaceExtensionIdentity>()),
            _ => throw new PlanValidationException(new Dictionary<string, string>
            {
                ["Kind"] = $"Unknown kind '{doc.Kind}'. Expected '{WorkspaceKind}' or '{ExtensionKind}'.",
            }),
        };
    }

    /// <summary>
    /// Maps the persisted <c>[[workspace.extensions]]</c> rows into the public
    /// <see cref="WorkspaceExtensionIdentity"/> shape. Rows with malformed GUIDs
    /// are dropped silently — older configs without the section yield an empty
    /// list, and the sibling-extension import falls back to template defaults.
    /// </summary>
    private static IReadOnlyList<WorkspaceExtensionIdentity> ParseExtensions(IReadOnlyList<ExtensionIdentitySection>? rows)
    {
        if (rows is null || rows.Count == 0) return Array.Empty<WorkspaceExtensionIdentity>();

        var result = new List<WorkspaceExtensionIdentity>(rows.Count);
        foreach (var row in rows)
        {
            if (!Guid.TryParse(row.Id, out var id)) continue;
            result.Add(new WorkspaceExtensionIdentity(
                Kind: row.Kind,
                Key: string.IsNullOrEmpty(row.Key) ? null : row.Key,
                Id: id,
                Name: row.Name,
                Folder: row.Folder,
                Publisher: row.Publisher,
                IdRangeFrom: row.IdRangeFrom,
                IdRangeTo: row.IdRangeTo,
                SourceRepository: string.IsNullOrEmpty(row.SourceRepository) ? null : row.SourceRepository,
                SourceCommit: string.IsNullOrEmpty(row.SourceCommit) ? null : row.SourceCommit));
        }
        return result;
    }

    /// <summary>
    /// The saved <c>.code-workspace</c> file name, when it is a plain file name
    /// at the workspace root. The name is written back as a path in a ZIP and
    /// in a repository, so anything with a folder in it, a <c>..</c>, a control
    /// character, a character Windows refuses in a file name, or another
    /// extension is dropped rather than trusted, and the
    /// name is derived instead, as for a file saved before it was recorded.
    /// </summary>
    internal static string? ParseCodeWorkspaceFileName(string? saved)
    {
        if (string.IsNullOrWhiteSpace(saved)) return null;
        var name = saved.Trim();
        if (name.Length > 255
            || name.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*']) >= 0
            || name.StartsWith('.')
            || name.Any(char.IsControl)
            || !name.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return name;
    }

    private async Task<ProjectPlan> BuildWorkspaceImportAsync(UnionDoc doc, CancellationToken ct)
    {
        var section = doc.Workspace ?? throw new PlanValidationException(new Dictionary<string, string>
        {
            ["Workspace"] = "Missing [workspace] section.",
        });

        var errors = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(section.Template)) errors["Template"] = "Required.";

        // Validate template exists and is active.
        if (!string.IsNullOrWhiteSpace(section.Template))
        {
            var templateExists = await _db.RuntimeTemplates
                .AsNoTracking()
                .AnyAsync(t => t.DeletedAt == null && t.Key == section.Template, ct);
            if (!templateExists)
            {
                errors["Template"] = $"Template '{section.Template}' was not found or has been deleted.";
            }
        }

        // Module keys are not checked against the catalogue. The list records
        // what the workspace was generated with, and a module deleted since is
        // still in it; every caller reads the file back to add an extension
        // beside the existing ones, which needs only the template and the saved
        // extensions (#1328). Generating a new workspace refuses a key that
        // names no live module on its own.

        if (errors.Count > 0) throw new PlanValidationException(errors);

        return new ProjectPlan(
            TemplateKey: section.Template,
            WorkspaceName: section.Name,
            ShortName: section.ShortName,
            ExtensionPrefix: section.ExtensionPrefix,
            Brief: section.Brief,
            Description: section.Description,
            ApplicationVersion: section.ApplicationVersion,
            RuntimeVersion: section.RuntimeVersion,
            CoreIdRangeFrom: section.CoreIdRangeFrom,
            CoreIdRangeTo: section.CoreIdRangeTo,
            IncludeExamples: section.IncludeExamples,
            SelectedExtensionPaths: section.SelectedExtensions.ToList(),
            SelectedModuleKeys: section.Modules.ToList(),
            TenantId: section.TenantId,
            CreateTestApps: section.CreateTestApps);
    }

    private async Task<StandaloneExtensionPlan> BuildExtensionImportAsync(UnionDoc doc, CancellationToken ct)
    {
        var section = doc.Extension ?? throw new PlanValidationException(new Dictionary<string, string>
        {
            ["Extension"] = "Missing [extension] section.",
        });

        var errors = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(section.Template)) errors["Template"] = "Required.";

        if (!string.IsNullOrWhiteSpace(section.Template))
        {
            var templateExists = await _db.RuntimeTemplates
                .AsNoTracking()
                .AnyAsync(t => t.DeletedAt == null && t.Key == section.Template, ct);
            if (!templateExists)
            {
                errors["Template"] = $"Template '{section.Template}' was not found or has been deleted.";
            }
        }

        if (errors.Count > 0) throw new PlanValidationException(errors);

        var deps = section.Dependencies
            .Select(d => new DependencyEntry(
                DepId: d.Id,
                DepName: d.Name,
                DepPublisher: d.Publisher,
                DepVersion: d.Version))
            .ToList();

        return new StandaloneExtensionPlan(
            TemplateKey: section.Template,
            ExtensionName: section.Name,
            Brief: section.Brief,
            Description: section.Description,
            ApplicationVersion: section.ApplicationVersion,
            RuntimeVersion: section.RuntimeVersion,
            IdRangeFrom: section.IdRangeFrom,
            IdRangeTo: section.IdRangeTo,
            IncludeExamples: section.IncludeExamples,
            Publisher: section.Publisher,
            Dependencies: deps);
    }

    // ===== TOML POCOs =====

    /// <summary>Emitted shape for kind = "workspace".</summary>
    private class WorkspaceDoc
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string Kind { get; set; } = WorkspaceKind;
        public WorkspaceSection Workspace { get; set; } = new();
    }

    /// <summary>Emitted shape for kind = "extension".</summary>
    private class ExtensionDoc
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string Kind { get; set; } = ExtensionKind;
        public ExtensionSection Extension { get; set; } = new();
    }

    /// <summary>
    /// Permissive shape used when reading: both sub-tables are nullable so the
    /// deserializer doesn't need a kind-aware preflight pass. The kind field
    /// dispatches to the correct branch.
    /// </summary>
    private class UnionDoc
    {
        public int SchemaVersion { get; set; }
        public string Kind { get; set; } = string.Empty;
        public WorkspaceSection? Workspace { get; set; }
        public ExtensionSection? Extension { get; set; }
    }

    private class WorkspaceSection
    {
        public string Template { get; set; } = string.Empty;
        /// <summary>The customer's name, as typed on the form.</summary>
        public string Name { get; set; } = string.Empty;
        /// <summary>
        /// The customer's abbreviated name, used in the extension names.
        /// Empty on configs written before short names existed and on
        /// workspaces whose customer name needed no abbreviating; either way
        /// the reader falls back to <see cref="Name"/>.
        /// </summary>
        public string ShortName { get; set; } = string.Empty;
        public string Brief { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ApplicationVersion { get; set; } = string.Empty;
        public string RuntimeVersion { get; set; } = string.Empty;
        public int CoreIdRangeFrom { get; set; }
        public int CoreIdRangeTo { get; set; }
        public bool IncludeExamples { get; set; } = true;
        /// <summary>Whether a test app was generated beside each extension (#1889). False on older files.</summary>
        public bool CreateTestApps { get; set; }
        public string ExtensionPrefix { get; set; } = string.Empty;
        /// <summary>
        /// Paths of optional template-declared extensions the user ticked on
        /// the form (<c>WorkspaceExtension</c> entries with
        /// <c>required = false</c>). Always-required extensions are emitted
        /// regardless of this list.
        /// </summary>
        public List<string> SelectedExtensions { get; set; } = new();
        // Per-extension identity for Core + every module, captured at workspace
        // generation time. Populated when the workspace flow emits a config so
        // a sibling-extension import can see the actual GUIDs / id-ranges /
        // folder names rather than guessing. Optional on read — older configs
        // (and hand-written ones) lack the section and the import gracefully
        // falls back to template defaults.
        public List<ExtensionIdentitySection> Extensions { get; set; } = new();
        public List<string> Modules { get; set; } = new();
        /// <summary>
        /// Tenant GUID captured on the New Workspace form. Persisted so
        /// re-importing the file regenerates the workspace with the same
        /// <c>{{tenant_id}}</c> substitution. Empty on older configs;
        /// the reader falls back to the empty string.
        /// </summary>
        public string TenantId { get; set; } = string.Empty;
        /// <summary>
        /// The name the workspace's <c>.code-workspace</c> file was written
        /// under (#1615). Empty on older configs; the reader then derives it
        /// from the organisation's folder style.
        /// </summary>
        public string CodeWorkspace { get; set; } = string.Empty;
    }

    private class ExtensionSection
    {
        public string Template { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Brief { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public string ApplicationVersion { get; set; } = string.Empty;
        public string RuntimeVersion { get; set; } = string.Empty;
        public int IdRangeFrom { get; set; }
        public int IdRangeTo { get; set; }
        public bool IncludeExamples { get; set; } = true;
        public List<DependencyConfig> Dependencies { get; set; } = new();
    }

    private class DependencyConfig
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
    }

    /// <summary>
    /// Per-extension identity row inside a workspace config. <c>Kind</c> is
    /// <c>"core"</c> or <c>"module"</c>; <c>Key</c> is the module key
    /// (empty for Core); <c>Id</c> is the GUID stamped into the corresponding
    /// <c>app.json</c> at generation time.
    /// </summary>
    private class ExtensionIdentitySection
    {
        public string Kind { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Folder { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public int IdRangeFrom { get; set; }
        public int IdRangeTo { get; set; }

        /// <summary>The repository a module's copy came from (#1415); absent for everything else.</summary>
        public string? SourceRepository { get; set; }

        /// <summary>The commit that copy was made at.</summary>
        public string? SourceCommit { get; set; }
    }
}

/// <summary>
/// Identity of one extension inside a workspace, persisted in
/// <c>workspace.aldt.toml</c> and read back when the New Extension page
/// imports a workspace config. The GUID and id-range are stamped at the
/// original generation time so a sibling extension can declare a real
/// dependency on the existing extension and pick a non-colliding id range.
/// </summary>
public record WorkspaceExtensionIdentity(
    string Kind,
    string? Key,
    Guid Id,
    string Name,
    string Folder,
    string Publisher,
    int IdRangeFrom,
    int IdRangeTo,
    // For a module copied from a GitHub repository (#1415): which repository and
    // commit the workspace's copy came from. A record of where it started, not a
    // link; nothing reads it to fetch again.
    string? SourceRepository = null,
    string? SourceCommit = null)
{
    public const string CoreKind = "core";
    public const string ModuleKind = "module";

    /// <summary>A test app generated beside an extension (#1889).</summary>
    public const string TestKind = "test";

    /// <summary>An extension added to the workspace after it was generated, from New Extension.</summary>
    public const string AddedKind = "added";

    /// <summary>An extension moved in from another repository by Migrate Repositories (#1700).</summary>
    public const string MigratedKind = "migrated";
}

/// <summary>
/// Result of <see cref="WorkspaceConfigService.ParseAsync"/>. Exactly one of
/// <see cref="Workspace"/> / <see cref="Extension"/> is non-null, matching the
/// declared <see cref="Kind"/>. <see cref="Extensions"/> carries the per-
/// extension identity rows from a workspace config (GUIDs / names / id-ranges
/// for Core + every module) and is empty for extension-kind imports or for
/// older workspace configs that lack the section.
/// <see cref="CodeWorkspaceFileName"/> is the name the workspace's
/// <c>.code-workspace</c> file was written under; null on older configs.
/// </summary>
public record WorkspaceConfigImport(
    string Kind,
    ProjectPlan? Workspace,
    StandaloneExtensionPlan? Extension,
    IReadOnlyList<WorkspaceExtensionIdentity> Extensions,
    string? CodeWorkspaceFileName = null);
