namespace ALDevToolbox.Domain.Entities;

/// <summary>
/// Join row linking a <see cref="RuntimeTemplate"/> to one of the
/// organisation's always-included files. A template only emits the files in
/// this list. A file added on the Always-included files page is put on every
/// live template when it is saved; a template can untick it afterwards.
/// </summary>
public class RuntimeTemplateIncludedFile
{
    public int Id { get; set; }

    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    public int RuntimeTemplateId { get; set; }
    public RuntimeTemplate? RuntimeTemplate { get; set; }

    public int OrganizationFileId { get; set; }
    public OrganizationFile? OrganizationFile { get; set; }

    /// <summary>Position in the admin's reorderable list inside the template editor.</summary>
    public int Ordering { get; set; }

    /// <summary>
    /// This template's own body for the file, used instead of
    /// <see cref="OrganizationFile.Content"/> when set. Null means the template
    /// ships the shared body, so later edits to the shared file reach it. The
    /// path, scope and variables setting always come from the shared file: an
    /// override changes what the file says, not where it lands.
    /// </summary>
    public string? ContentOverride { get; set; }
}
