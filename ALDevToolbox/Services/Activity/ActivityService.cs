using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.Activity;

/// <summary>
/// Reads the usage tables back for the Usage pages, and switches per-person recording
/// on and off. Organisation admins see the people in their own organisation; a
/// SiteAdmin sees one row per organisation and never a person from another one. See
/// <c>.design/usage.md</c>.
/// </summary>
public sealed class ActivityService
{
    /// <summary>How many days the table's small strip shows.</summary>
    public const int StripDays = 30;

    /// <summary>How many days a person's calendar shows.</summary>
    public const int CalendarDays = 365;

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly TimeProvider _clock;
    private readonly ILogger<ActivityService> _logger;

    public ActivityService(AppDbContext db, IOrganizationContext orgContext, TimeProvider clock, ILogger<ActivityService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _clock = clock;
        _logger = logger;
    }

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organization in scope; usage read outside an authenticated request.");

    /// <summary>True when the current organisation records usage per person.</summary>
    public async Task<bool> IsRecordingPerPersonAsync(CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        return await _db.OrganizationSettings.AsNoTracking()
            .Where(s => s.OrganizationId == orgId)
            .Select(s => s.RecordUserActivity)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Switches per-person recording on or off for the current organisation. Switching
    /// it off also deletes every per-person figure already recorded, so "off" means
    /// nothing about any one person is kept. The organisation-wide counts are not
    /// touched. Audited through the interceptor like the other settings columns.
    /// </summary>
    public async Task SetRecordPerPersonAsync(bool enabled, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        // Waits for a flush that has already locked this row FOR SHARE to commit, so
        // the delete below sees the per-person rows it inserted; a flush that comes
        // later waits for this one and then reads "off" (ActivityWriter.FlushAsync).
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM organization_settings WHERE organization_id = {orgId} FOR UPDATE", ct);
        var row = await _db.OrganizationSettings.FirstOrDefaultAsync(s => s.OrganizationId == orgId, ct);
        if (row is null)
        {
            row = new OrganizationSettings { OrganizationId = orgId };
            _db.OrganizationSettings.Add(row);
        }
        if (row.RecordUserActivity == enabled) return;
        row.RecordUserActivity = enabled;
        row.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(ct);
        var deleted = 0;
        if (!enabled)
        {
            deleted = await _db.UserActivityDays.Where(d => d.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        }
        await tx.CommitAsync(ct);
        _logger.LogInformation(
            "Org {OrgId} set record_user_activity = {Enabled}; deleted {Deleted} per-person usage row(s).",
            orgId, enabled, deleted);
    }

    // ---------------------------------------------------------------- org admin

    /// <summary>The overview for the current organisation's people. Empty rows while recording is off.</summary>
    public async Task<UsageOverview> GetPeopleOverviewAsync(int days, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var subjects = await PeopleAsync(orgId, ct);
        return await BuildOverviewAsync(UserFacts(orgId), subjects, days, ct);
    }

    /// <summary>The people-by-area grid for the current organisation.</summary>
    public async Task<UsageMatrix> GetPeopleMatrixAsync(int days, ActivityChannel channel, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var subjects = await PeopleAsync(orgId, ct);
        return await BuildMatrixAsync(UserFacts(orgId), subjects, days, channel, ct);
    }

    /// <summary>
    /// One person in the current organisation, or null when there is no such person
    /// here. The query filter keeps a person in another organisation out, and the
    /// predicate names this organisation as well.
    /// </summary>
    public async Task<UsagePerson?> GetPersonAsync(int userId, int days, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var person = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId && u.OrganizationId == orgId)
            .Select(u => new { u.Id, u.DisplayName, u.Email, u.Role })
            .FirstOrDefaultAsync(ct);
        if (person is null) return null;
        return await BuildPersonAsync(
            UserFacts(orgId).Where(f => f.Subject == userId),
            person.Id, Name(person.DisplayName, person.Email), person.Role.ToString(), days, ct);
    }

    /// <summary>The signed-in person's own figures, for Account.</summary>
    public async Task<UsagePerson?> GetMyActivityAsync(int days, CancellationToken ct = default)
    {
        var userId = _orgContext.CurrentUserId
            ?? throw new InvalidOperationException("No user in scope; usage read outside an authenticated request.");
        return await GetPersonAsync(userId, days, ct);
    }

    /// <summary>The organisation-wide totals, shown to an admin while per-person recording is off.</summary>
    public async Task<UsageOrganizationTotals> GetOrganizationTotalsAsync(int days, CancellationToken ct = default)
    {
        var orgId = RequireOrganizationId();
        var facts = _db.OrganizationActivityDays.AsNoTracking()
            .Where(d => d.OrganizationId == orgId)
            .Select(d => new Fact { Subject = d.OrganizationId, Day = d.Day, Channel = d.Channel, Area = d.Area, Count = d.Count, LastAt = d.LastAt });
        var (from, to) = Range(days);
        var before = from.AddDays(-days);
        var byChannel = await facts.Where(f => f.Day >= before && f.Day <= to)
            .GroupBy(f => new { f.Channel, Current = f.Day >= from })
            .Select(g => new { g.Key.Channel, g.Key.Current, Count = g.Sum(f => f.Count) })
            .ToListAsync(ct);
        var areas = await AreaCountsAsync(facts, from, to, ct);
        return new UsageOrganizationTotals(
            byChannel.Where(c => c.Channel == ActivityChannel.Web && c.Current).Sum(c => c.Count),
            byChannel.Where(c => c.Channel == ActivityChannel.Web && !c.Current).Sum(c => c.Count),
            byChannel.Where(c => c.Channel == ActivityChannel.Mcp && c.Current).Sum(c => c.Count),
            WebCounts(areas), ToolCounts(areas));
    }

    // ---------------------------------------------------------------- site admin

    /// <summary>The overview with one row per organisation. SiteAdmin only.</summary>
    public async Task<UsageOverview> GetOrganizationsOverviewAsync(int days, CancellationToken ct = default)
    {
        _orgContext.RequireSiteAdmin();
        var subjects = await OrganizationsAsync(ct);
        return await BuildOverviewAsync(AllOrganizationFacts(), subjects, days, ct);
    }

    /// <summary>The organisations-by-area grid. SiteAdmin only.</summary>
    public async Task<UsageMatrix> GetOrganizationsMatrixAsync(int days, ActivityChannel channel, CancellationToken ct = default)
    {
        _orgContext.RequireSiteAdmin();
        var subjects = await OrganizationsAsync(ct);
        return await BuildMatrixAsync(AllOrganizationFacts(), subjects, days, channel, ct);
    }

    /// <summary>
    /// Every organisation's counts. These rows name no person: the SiteAdmin view
    /// never reads the per-person table across organisations.
    /// </summary>
    private IQueryable<Fact> AllOrganizationFacts()
    {
        _orgContext.RequireSiteAdmin();
        // Fence category 2 (SiteAdmin cross-org console): RequireSiteAdmin() above; organisation-level counts only.
        return _db.OrganizationActivityDays.IgnoreQueryFilters().AsNoTracking()
            .Select(d => new Fact { Subject = d.OrganizationId, Day = d.Day, Channel = d.Channel, Area = d.Area, Count = d.Count, LastAt = d.LastAt });
    }

    private async Task<List<Subject>> OrganizationsAsync(CancellationToken ct) =>
        await _db.Organizations.AsNoTracking()
            .OrderBy(o => o.Name)
            .Select(o => new Subject(o.Id, o.Name, null))
            .ToListAsync(ct);

    // ---------------------------------------------------------------- shared

    private sealed class Fact
    {
        public int Subject { get; set; }
        public DateOnly Day { get; set; }
        public ActivityChannel Channel { get; set; }
        public string Area { get; set; } = string.Empty;
        public long Count { get; set; }
        public DateTime LastAt { get; set; }
    }

    private sealed record Subject(int Id, string Name, string? Sub);

    private IQueryable<Fact> UserFacts(int orgId) =>
        _db.UserActivityDays.AsNoTracking()
            .Where(d => d.OrganizationId == orgId)
            .Select(d => new Fact { Subject = d.UserId, Day = d.Day, Channel = d.Channel, Area = d.Area, Count = d.Count, LastAt = d.LastAt });

    private async Task<List<Subject>> PeopleAsync(int orgId, CancellationToken ct)
    {
        var users = await _db.Users.AsNoTracking()
            .Where(u => u.OrganizationId == orgId && u.Status != UserStatus.Pending)
            .Select(u => new { u.Id, u.DisplayName, u.Email, u.Role, u.Status })
            .ToListAsync(ct);
        return users
            .Select(u => new Subject(u.Id, Name(u.DisplayName, u.Email),
                u.Status == UserStatus.Disabled ? "Disabled" : u.Role.ToString()))
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string Name(string displayName, string email) =>
        string.IsNullOrWhiteSpace(displayName) ? email : displayName;

    private (DateOnly From, DateOnly To) Range(int days)
    {
        var to = Today;
        return (to.AddDays(-(days - 1)), to);
    }

    private sealed record DayTotal(int Subject, DateOnly Day, ActivityChannel Channel, long Count, DateTime LastAt);

    private sealed record AreaTotal(int Subject, ActivityChannel Channel, string Area, long Count);

    private static async Task<List<DayTotal>> DayTotalsAsync(IQueryable<Fact> facts, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await facts.Where(f => f.Day >= from && f.Day <= to)
            .GroupBy(f => new { f.Subject, f.Day, f.Channel })
            .Select(g => new { g.Key.Subject, g.Key.Day, g.Key.Channel, Count = g.Sum(f => f.Count), LastAt = g.Max(f => f.LastAt) })
            .ToListAsync(ct);
        return rows.Select(r => new DayTotal(r.Subject, r.Day, r.Channel, r.Count, r.LastAt)).ToList();
    }

    private static async Task<List<AreaTotal>> AreaTotalsAsync(IQueryable<Fact> facts, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await facts.Where(f => f.Day >= from && f.Day <= to)
            .GroupBy(f => new { f.Subject, f.Channel, f.Area })
            .Select(g => new { g.Key.Subject, g.Key.Channel, g.Key.Area, Count = g.Sum(f => f.Count) })
            .ToListAsync(ct);
        return rows.Select(r => new AreaTotal(r.Subject, r.Channel, r.Area, r.Count)).ToList();
    }

    private static async Task<List<AreaTotal>> AreaCountsAsync(IQueryable<Fact> facts, DateOnly from, DateOnly to, CancellationToken ct) =>
        (await AreaTotalsAsync(facts, from, to, ct))
            .GroupBy(a => new { a.Channel, a.Area })
            .Select(g => new AreaTotal(0, g.Key.Channel, g.Key.Area, g.Sum(a => a.Count)))
            .ToList();

    private static List<UsageCount> WebCounts(IEnumerable<AreaTotal> areas) =>
        areas.Where(a => a.Channel == ActivityChannel.Web)
            .GroupBy(a => a.Area)
            .Select(g => new UsageCount(ActivityAreas.WebLabel(g.Key), null, g.Sum(a => a.Count)))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Label)
            .ToList();

    private static List<UsageCount> ToolCounts(IEnumerable<AreaTotal> areas) =>
        areas.Where(a => a.Channel == ActivityChannel.Mcp)
            .GroupBy(a => a.Area)
            .Select(g => new UsageCount(ActivityAreas.McpLabel(g.Key), ActivityAreas.McpGroup(g.Key), g.Sum(a => a.Count), ActivityAreas.McpHint(g.Key)))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Label)
            .ToList();

    /// <summary>How a day was used, from that day's per-channel totals.</summary>
    internal static UsageDayKind KindOf(bool web, bool mcp) =>
        (web, mcp) switch
        {
            (true, true) => UsageDayKind.Both,
            (true, false) => UsageDayKind.Web,
            (false, true) => UsageDayKind.Mcp,
            _ => UsageDayKind.None,
        };

    private async Task<UsageOverview> BuildOverviewAsync(IQueryable<Fact> facts, List<Subject> subjects, int days, CancellationToken ct)
    {
        days = UsageRanges.Normalise(days);
        var (from, to) = Range(days);
        var before = from.AddDays(-days);
        var stripFrom = to.AddDays(-(StripDays - 1));
        var readFrom = before < stripFrom ? before : stripFrom;

        var dayTotals = await DayTotalsAsync(facts, readFrom, to, ct);
        var areaTotals = await AreaTotalsAsync(facts, from, to, ct);
        var known = subjects.Select(s => s.Id).ToHashSet();
        dayTotals.RemoveAll(d => !known.Contains(d.Subject));
        areaTotals.RemoveAll(a => !known.Contains(a.Subject));

        var inRange = dayTotals.Where(d => d.Day >= from).ToList();
        // subject -> day -> kind, over everything read (range and strip).
        var kinds = dayTotals
            .GroupBy(d => (d.Subject, d.Day))
            .ToDictionary(g => g.Key, g => KindOf(
                g.Any(d => d.Channel == ActivityChannel.Web && d.Count > 0),
                g.Any(d => d.Channel == ActivityChannel.Mcp && d.Count > 0)));

        var rows = new List<UsageRow>(subjects.Count);
        foreach (var s in subjects)
        {
            var mine = inRange.Where(d => d.Subject == s.Id).ToList();
            var activeDays = mine.Select(d => d.Day).Distinct().Count();
            var strip = Enumerable.Range(0, StripDays)
                .Select(i => kinds.GetValueOrDefault((s.Id, stripFrom.AddDays(i))))
                .ToList();
            var topArea = areaTotals
                .Where(a => a.Subject == s.Id && a.Channel == ActivityChannel.Web
                    && a.Area is not (ActivityAreas.Home or ActivityAreas.Account))
                .OrderByDescending(a => a.Count).ThenBy(a => a.Area)
                .Select(a => ActivityAreas.WebLabel(a.Area))
                .FirstOrDefault();
            rows.Add(new UsageRow(
                s.Id, s.Name, s.Sub,
                mine.Count == 0 ? null : mine.Max(d => d.LastAt),
                activeDays, strip,
                mine.Where(d => d.Channel == ActivityChannel.Web).Sum(d => d.Count),
                mine.Where(d => d.Channel == ActivityChannel.Mcp).Sum(d => d.Count),
                topArea));
        }
        // A person last active before the range still shows when they were last seen.
        var lastSeen = await facts.GroupBy(f => f.Subject)
            .Select(g => new { Subject = g.Key, LastAt = g.Max(f => f.LastAt) })
            .ToListAsync(ct);
        var lastBySubject = lastSeen.ToDictionary(l => l.Subject, l => l.LastAt);
        rows = rows
            .Select(r => r.LastAt is null && lastBySubject.TryGetValue(r.Id, out var at) ? r with { LastAt = at } : r)
            .OrderByDescending(r => r.LastAt ?? DateTime.MinValue).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var active = rows.Where(r => r.ActiveDays > 0).ToList();
        var topCall = areaTotals.Where(a => a.Channel == ActivityChannel.Mcp)
            .GroupBy(a => a.Area)
            .OrderByDescending(g => g.Sum(a => a.Count)).ThenBy(g => g.Key)
            .Select(g => ActivityAreas.McpLabel(g.Key))
            .FirstOrDefault();
        var totals = new UsageTotals(
            active.Count, subjects.Count, Median(active.Select(r => r.ActiveDays).ToList()),
            rows.Sum(r => r.Pages),
            dayTotals.Where(d => d.Day >= before && d.Day < from && d.Channel == ActivityChannel.Web).Sum(d => d.Count),
            rows.Sum(r => r.Calls),
            rows.Count(r => r.Calls > 0),
            topCall);

        var binDays = days > 90 ? 7 : 1;
        var bins = new List<UsageBin>();
        // Counted back from the last day, so the newest bar is a whole week and any
        // short bin falls at the old end of the range.
        for (var end = to; end >= from; end = end.AddDays(-binDays))
        {
            var start = end.AddDays(1 - binDays) < from ? from : end.AddDays(1 - binDays);
            int web = 0, both = 0, mcp = 0;
            foreach (var s in subjects)
            {
                var hasWeb = false;
                var hasMcp = false;
                for (var d = start; d <= end && d <= to; d = d.AddDays(1))
                {
                    var k = kinds.GetValueOrDefault((s.Id, d));
                    hasWeb |= k is UsageDayKind.Web or UsageDayKind.Both;
                    hasMcp |= k is UsageDayKind.Mcp or UsageDayKind.Both;
                }
                switch (KindOf(hasWeb, hasMcp))
                {
                    case UsageDayKind.Web: web++; break;
                    case UsageDayKind.Both: both++; break;
                    case UsageDayKind.Mcp: mcp++; break;
                }
            }
            bins.Add(new UsageBin(start, web, both, mcp));
        }
        bins.Reverse();

        return new UsageOverview(days, from, to, totals, bins, binDays, rows);
    }

    private static int Median(List<int> values)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (int)Math.Round((values[mid - 1] + values[mid]) / 2.0, MidpointRounding.AwayFromZero);
    }

    private async Task<UsageMatrix> BuildMatrixAsync(IQueryable<Fact> facts, List<Subject> subjects, int days, ActivityChannel channel, CancellationToken ct)
    {
        days = UsageRanges.Normalise(days);
        var (from, to) = Range(days);
        var areas = (await AreaTotalsAsync(facts, from, to, ct)).Where(a => a.Channel == channel).ToList();
        // Columns: page areas, or assistant tool groups. Only those anybody used,
        // in the fixed order, so the grid stays narrow.
        Func<string, string> column = channel == ActivityChannel.Web ? a => a : ActivityAreas.McpGroup;
        var order = channel == ActivityChannel.Web ? ActivityAreas.WebAreas : ActivityAreas.McpGroups;
        var used = areas.Where(a => a.Count > 0).Select(a => column(a.Area)).ToHashSet();
        var columns = order.Where(used.Contains).ToList();
        var index = columns.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);
        var rows = subjects.Select(s =>
        {
            var values = new long[columns.Count];
            foreach (var a in areas.Where(a => a.Subject == s.Id))
            {
                if (index.TryGetValue(column(a.Area), out var i)) values[i] += a.Count;
            }
            return new UsageMatrixRow(s.Id, s.Name, values);
        }).ToList();
        var labels = channel == ActivityChannel.Web ? columns.Select(ActivityAreas.WebLabel).ToList() : columns;
        return new UsageMatrix(labels, rows);
    }

    private async Task<UsagePerson> BuildPersonAsync(IQueryable<Fact> facts, int userId, string name, string? sub, int days, CancellationToken ct)
    {
        days = UsageRanges.Normalise(days);
        var (from, to) = Range(days);
        var calendarFrom = to.AddDays(-(CalendarDays - 1));
        var readFrom = from < calendarFrom ? from : calendarFrom;
        var dayTotals = await DayTotalsAsync(facts, readFrom, to, ct);
        var kinds = dayTotals.GroupBy(d => d.Day).ToDictionary(g => g.Key, g => KindOf(
            g.Any(d => d.Channel == ActivityChannel.Web && d.Count > 0),
            g.Any(d => d.Channel == ActivityChannel.Mcp && d.Count > 0)));
        var calendar = Enumerable.Range(0, CalendarDays)
            .Select(i => calendarFrom.AddDays(i))
            .Select(d => (d, kinds.GetValueOrDefault(d)))
            .ToList();
        var inRange = dayTotals.Where(d => d.Day >= from).ToList();
        var areas = await AreaTotalsAsync(facts, from, to, ct);
        var lastAt = await facts.Select(f => (DateTime?)f.LastAt).MaxAsync(ct);
        return new UsagePerson(
            userId, name, sub, lastAt,
            inRange.Select(d => d.Day).Distinct().Count(),
            inRange.Where(d => d.Channel == ActivityChannel.Web).Sum(d => d.Count),
            inRange.Where(d => d.Channel == ActivityChannel.Mcp).Sum(d => d.Count),
            calendar, WebCounts(areas), ToolCounts(areas));
    }
}
