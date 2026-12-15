namespace ALDevToolbox.Domain.Entities;

/// <summary>Where a counted use of AL Workbench came from.</summary>
public enum ActivityChannel
{
    /// <summary>A page opened in the browser.</summary>
    Web = 0,

    /// <summary>A tool call from an AI assistant over MCP.</summary>
    Mcp = 1,
}

/// <summary>
/// One organisation's use of one area (a page area, or an MCP tool) on one UTC day:
/// how many pages were opened or tool calls made. Always recorded, whatever the
/// organisation's per-person setting, because it names nobody; it backs the SiteAdmin
/// usage view and an organisation's own totals. See <c>.design/usage.md</c>.
/// </summary>
public class OrganizationActivityDay
{
    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    /// <summary>The UTC calendar day the uses fell on.</summary>
    public DateOnly Day { get; set; }

    public ActivityChannel Channel { get; set; }

    /// <summary>
    /// For <see cref="ActivityChannel.Web"/>, an area key from <c>ActivityAreas</c>
    /// (a tool name such as <c>ObjectExplorer</c>, or <c>Admin</c>, <c>Home</c>...);
    /// for <see cref="ActivityChannel.Mcp"/>, the MCP tool's wire name. Never a URL.
    /// </summary>
    public string Area { get; set; } = string.Empty;

    public long Count { get; set; }

    /// <summary>The newest use counted in this row (UTC).</summary>
    public DateTime LastAt { get; set; }
}

/// <summary>
/// The same count as <see cref="OrganizationActivityDay"/>, per person. Recorded only
/// while the organisation has "Record usage per person" on
/// (<see cref="OrganizationSettings.RecordUserActivity"/>), kept for 13 months, and
/// deleted with the user or when the setting is switched off. See <c>.design/usage.md</c>.
/// </summary>
public class UserActivityDay
{
    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    public int UserId { get; set; }
    public User? User { get; set; }

    /// <inheritdoc cref="OrganizationActivityDay.Day"/>
    public DateOnly Day { get; set; }

    public ActivityChannel Channel { get; set; }

    /// <inheritdoc cref="OrganizationActivityDay.Area"/>
    public string Area { get; set; } = string.Empty;

    public long Count { get; set; }

    /// <inheritdoc cref="OrganizationActivityDay.LastAt"/>
    public DateTime LastAt { get; set; }
}
