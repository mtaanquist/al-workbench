namespace ALDevToolbox.Services.Activity;

/// <summary>How someone used AL Workbench on one day (or in one week of a long range).</summary>
public enum UsageDayKind : byte
{
    None = 0,
    Web = 1,
    Both = 2,
    Mcp = 3,
}

/// <summary>The time ranges the usage pages offer, in days.</summary>
public static class UsageRanges
{
    public static readonly IReadOnlyList<int> All = new[] { 7, 30, 90, 365 };
    public const int Default = 30;

    /// <summary>The offered range nearest to <paramref name="days"/>; the default for anything else.</summary>
    public static int Normalise(int? days) => days is { } d && All.Contains(d) ? d : Default;

    public static string Label(int days) => days == 365 ? "12 months" : $"{days} days";
}

/// <summary>The headline figures over a range.</summary>
/// <param name="Active">People (or organisations) with any use in the range.</param>
/// <param name="Total">People (or organisations) there are to be active.</param>
/// <param name="MedianActiveDays">Median days with any use, over those active.</param>
/// <param name="Pages">Pages opened in the range.</param>
/// <param name="PagesBefore">Pages opened in the range of the same length just before it.</param>
/// <param name="Calls">Assistant tool calls in the range.</param>
/// <param name="CallSubjects">People (or organisations) who made any assistant call.</param>
/// <param name="TopCall">What the most-called assistant tool does, or null with no calls.</param>
public sealed record UsageTotals(
    int Active, int Total, int MedianActiveDays, long Pages, long PagesBefore,
    long Calls, int CallSubjects, string? TopCall);

/// <summary>One bar of the "active per day" chart: how many were active, split by how.</summary>
public sealed record UsageBin(DateOnly Start, int WebOnly, int Both, int McpOnly)
{
    public int Total => WebOnly + Both + McpOnly;
}

/// <summary>One person (or organisation) in the table.</summary>
/// <param name="Strip">The last 30 days, oldest first.</param>
/// <param name="TopArea">The area they opened most pages in, or null with none.</param>
public sealed record UsageRow(
    int Id, string Name, string? Sub, DateTime? LastAt, int ActiveDays,
    IReadOnlyList<UsageDayKind> Strip, long Pages, long Calls, string? TopArea);

/// <summary>The overview page: headline figures, the chart, and one row per person or organisation.</summary>
/// <param name="BinDays">Days per bar: 1, or 7 for the 12-month range.</param>
public sealed record UsageOverview(
    int Days, DateOnly From, DateOnly To, UsageTotals Totals,
    IReadOnlyList<UsageBin> Bins, int BinDays, IReadOnlyList<UsageRow> Rows);

/// <summary>A grid of counts: one row per person (or organisation), one column per area.</summary>
public sealed record UsageMatrix(IReadOnlyList<string> Columns, IReadOnlyList<UsageMatrixRow> Rows)
{
    public long Max => Rows.Count == 0 ? 0 : Rows.Max(r => r.Values.Count == 0 ? 0 : r.Values.Max());
}

public sealed record UsageMatrixRow(int Id, string Name, IReadOnlyList<long> Values);

/// <summary>A labelled count, for the per-area and per-tool lists.</summary>
/// <param name="Hint">A sentence on what it is, shown on hover; null for none.</param>
public sealed record UsageCount(string Label, string? Group, long Count, string? Hint = null);

/// <summary>One person's figures, for their drill-down and for their own Account page.</summary>
/// <param name="Calendar">The last 365 days, oldest first.</param>
public sealed record UsagePerson(
    int UserId, string Name, string? Sub, DateTime? LastAt, int ActiveDays, long Pages, long Calls,
    IReadOnlyList<(DateOnly Day, UsageDayKind Kind)> Calendar,
    IReadOnlyList<UsageCount> Areas, IReadOnlyList<UsageCount> Tools);

/// <summary>The organisation-wide figures shown while per-person recording is off.</summary>
public sealed record UsageOrganizationTotals(long Pages, long PagesBefore, long Calls, IReadOnlyList<UsageCount> Areas, IReadOnlyList<UsageCount> Tools);
