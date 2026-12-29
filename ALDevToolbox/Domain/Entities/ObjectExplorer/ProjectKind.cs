namespace ALDevToolbox.Domain.Entities.ObjectExplorer;

/// <summary>
/// What a <see cref="OeProject"/> is for. Stored as text, like <see cref="ProjectVisibility"/>.
/// See <c>.design/shared-extensions.md</c>.
/// </summary>
public enum ProjectKind
{
    /// <summary>A customer's solution: their repositories, Business Central and deployments. The default.</summary>
    Customer,

    /// <summary>
    /// An extension other solutions depend on (ConsortioProfiles, a SharePoint
    /// connector). It has repositories, build pipelines, builds and symbols, but no
    /// customer, Business Central connection, environments or deployment pipelines:
    /// it reaches customers through their own deployments. Never Private, because a
    /// build only takes a dependency from a Public or Read-only solution.
    /// </summary>
    SharedExtension,
}
