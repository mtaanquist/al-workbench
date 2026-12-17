using ALDevToolbox.Domain.Tools;
using ALDevToolbox.Endpoints;

namespace ALDevToolbox.Services.Activity;

/// <summary>
/// Turns a page address into the area it is counted under, and an area or MCP tool
/// into the words the usage pages show. Only the area is ever stored: an address
/// carries customer names and ids, which usage figures have no need for. See
/// <c>.design/usage.md</c>.
/// </summary>
public static class ActivityAreas
{
    public const string Home = "Home";
    public const string Admin = "Admin";
    public const string SiteAdmin = "SiteAdmin";
    public const string Account = "Account";
    public const string Other = "Other";

    /// <summary>Longest area key stored; matches the column.</summary>
    public const int MaxLength = 100;

    /// <summary>
    /// The area a page belongs to: the tool whose pages live under the address (the
    /// same match that switches a tool's pages off), else one of the fixed areas.
    /// </summary>
    public static string ForPath(PathString path)
    {
        if (!path.HasValue || path.Value == "/") return Home;
        var tools = ToolAccessGate.MatchTools(path);
        if (tools.Count > 0) return tools[0].ToString();
        if (path.StartsWithSegments("/site-admin", StringComparison.OrdinalIgnoreCase)) return SiteAdmin;
        if (path.StartsWithSegments("/admin", StringComparison.OrdinalIgnoreCase)) return Admin;
        if (path.StartsWithSegments("/account", StringComparison.OrdinalIgnoreCase)) return Account;
        return Other;
    }

    /// <summary>The page areas in the order the usage pages list them.</summary>
    public static IReadOnlyList<string> WebAreas { get; } =
        Enum.GetValues<ToolKey>().Select(k => k.ToString())
            .Concat(new[] { Home, Account, Admin, SiteAdmin, Other })
            .ToArray();

    /// <summary>What the usage pages call a page area.</summary>
    public static string WebLabel(string area) => area switch
    {
        Home => "Home",
        Admin => "Admin",
        SiteAdmin => "Site admin",
        Account => "Account",
        Other => "Other",
        _ when Enum.TryParse<ToolKey>(area, out var key) => ToolCatalog.Describe(key).Name,
        _ => area,
    };

    /// <summary>The assistant tool groups in the order the usage pages list them.</summary>
    public static IReadOnlyList<string> McpGroups { get; } =
        McpToolCatalog.Groups.Concat(new[] { Other }).ToArray();

    /// <summary>The group an assistant tool is listed under; <see cref="Other"/> for a name the catalogue no longer knows.</summary>
    public static string McpGroup(string toolName) => McpToolCatalog.Find(toolName)?.Group ?? Other;

    /// <summary>
    /// A readable name for an assistant tool: its wire name in words, so
    /// <c>find_references</c> reads "Find references".
    /// </summary>
    public static string McpLabel(string toolName)
    {
        var words = toolName.Replace('_', ' ').Trim();
        return words.Length == 0 ? toolName : char.ToUpperInvariant(words[0]) + words[1..];
    }

    /// <summary>One line on what an assistant tool does, or null for a name the catalogue no longer knows.</summary>
    public static string? McpHint(string toolName) => McpToolCatalog.Find(toolName)?.Blurb;
}
