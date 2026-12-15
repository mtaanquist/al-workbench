using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Activity;
using ALDevToolbox.Services.Workers;
using ALDevToolbox.Tests.Auth;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Activity;

/// <summary>
/// Usage figures end to end against a real database (.design/usage.md): what the
/// writer stores for an organisation with and without per-person recording, what
/// switching it off deletes, what the pages read back, and that a SiteAdmin sees
/// organisations but an org admin never sees another organisation's people.
/// </summary>
public sealed class ActivityTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now.UtcDateTime);

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly ActivityBuffer _buffer;
    private ServiceProvider? _services;

    public ActivityTests()
    {
        _buffer = new ActivityBuffer(_clock);
    }

    public void Dispose()
    {
        _services?.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task Organisation_counts_are_always_stored_and_person_counts_only_when_recording_is_on()
    {
        var anna = await SeedUserAsync("anna@cronus.example", TestDb.DefaultOrgId);
        _buffer.Record(TestDb.DefaultOrgId, anna, ActivityChannel.Web, "ObjectExplorer");
        _buffer.Record(TestDb.DefaultOrgId, anna, ActivityChannel.Web, "ObjectExplorer");
        _buffer.Record(TestDb.DefaultOrgId, anna, ActivityChannel.Mcp, "search_objects");

        (await NewWriter().FlushAsync(CancellationToken.None)).Should().Be(2);

        await using var ctx = _db.NewContext();
        var orgRows = await ctx.OrganizationActivityDays.AsNoTracking().OrderBy(r => r.Channel).ToListAsync();
        orgRows.Select(r => (r.Day, r.Channel, r.Area, r.Count)).Should().Equal(
            (Today, ActivityChannel.Web, "ObjectExplorer", 2L),
            (Today, ActivityChannel.Mcp, "search_objects", 1L));
        (await ctx.UserActivityDays.CountAsync()).Should().Be(0, "per-person recording is off by default");
    }

    [Fact]
    public async Task Writes_add_up_across_batches_and_people_once_recording_is_on()
    {
        var anna = await SeedUserAsync("anna@cronus.example", TestDb.DefaultOrgId);
        var jonas = await SeedUserAsync("jonas@cronus.example", TestDb.DefaultOrgId);
        await NewService().SetRecordPerPersonAsync(true);
        var writer = NewWriter();

        _buffer.Record(TestDb.DefaultOrgId, anna, ActivityChannel.Web, "Translator");
        _buffer.Record(TestDb.DefaultOrgId, jonas, ActivityChannel.Web, "Translator");
        await writer.FlushAsync(CancellationToken.None);
        _buffer.Record(TestDb.DefaultOrgId, anna, ActivityChannel.Web, "Translator");
        await writer.FlushAsync(CancellationToken.None);

        await using var ctx = _db.NewContext();
        (await ctx.OrganizationActivityDays.SingleAsync()).Count.Should().Be(3, "two people in one batch, then one more");
        var people = await ctx.UserActivityDays.AsNoTracking().ToDictionaryAsync(r => r.UserId, r => r.Count);
        people.Should().BeEquivalentTo(new Dictionary<int, long> { [anna] = 2, [jonas] = 1 });
    }

    [Fact]
    public async Task A_person_counted_under_an_organisation_they_do_not_belong_to_is_not_stored_against_it()
    {
        await NewService().SetRecordPerPersonAsync(true);
        var outsider = await SeedUserAsync("someone@other.example", TestDb.OtherOrgId);
        _buffer.Record(TestDb.DefaultOrgId, outsider, ActivityChannel.Web, "Home");

        await NewWriter().FlushAsync(CancellationToken.None);

        await using var ctx = _db.NewContext();
        (await ctx.UserActivityDays.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Switching_recording_off_deletes_the_per_person_figures_and_keeps_the_totals()
    {
        var anna = await SeedUserAsync("anna@cronus.example", TestDb.DefaultOrgId);
        var service = NewService();
        await service.SetRecordPerPersonAsync(true);
        _buffer.Record(TestDb.DefaultOrgId, anna, ActivityChannel.Web, "Home");
        await NewWriter().FlushAsync(CancellationToken.None);

        await NewService().SetRecordPerPersonAsync(false);

        await using var ctx = _db.NewContext();
        (await ctx.UserActivityDays.CountAsync()).Should().Be(0);
        (await ctx.OrganizationActivityDays.CountAsync()).Should().Be(1);
        (await NewService().IsRecordingPerPersonAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_write_keeps_the_counts_for_the_next_one()
    {
        _buffer.Record(TestDb.DefaultOrgId, await SeedUserAsync("anna@cronus.example", TestDb.DefaultOrgId), ActivityChannel.Web, "Home");
        var writer = NewWriter();
        // An area longer than the column makes the database refuse the batch.
        _buffer.Return(new[] { new ActivityCount(new ActivityKey(TestDb.DefaultOrgId, 1, Today, ActivityChannel.Web, new string('x', 101)), 1, Now.UtcDateTime) });

        (await writer.FlushAsync(CancellationToken.None)).Should().Be(0);

        _buffer.Pending.Should().Be(2);
    }

    [Fact]
    public async Task The_sweep_deletes_rows_past_their_retention_only()
    {
        var anna = await SeedUserAsync("anna@cronus.example", TestDb.DefaultOrgId);
        await using (var ctx = _db.NewContext())
        {
            foreach (var age in new[] { ActivityWriter.UserRetentionDays + 1, ActivityWriter.UserRetentionDays, ActivityWriter.OrganizationRetentionDays + 1 })
            {
                var day = Today.AddDays(-age);
                ctx.UserActivityDays.Add(new UserActivityDay { OrganizationId = TestDb.DefaultOrgId, UserId = anna, Day = day, Channel = ActivityChannel.Web, Area = "Home", Count = 1, LastAt = Now.UtcDateTime });
                ctx.OrganizationActivityDays.Add(new OrganizationActivityDay { OrganizationId = TestDb.DefaultOrgId, Day = day, Channel = ActivityChannel.Web, Area = "Home", Count = 1, LastAt = Now.UtcDateTime });
            }
            await ctx.SaveChangesAsync();
        }

        await NewWriter().SweepAsync(CancellationToken.None);

        await using var check = _db.NewContext();
        (await check.UserActivityDays.Select(r => r.Day).ToListAsync())
            .Should().Equal(Today.AddDays(-ActivityWriter.UserRetentionDays));
        (await check.OrganizationActivityDays.Select(r => r.Day).OrderBy(d => d).ToListAsync())
            .Should().Equal(Today.AddDays(-ActivityWriter.UserRetentionDays - 1), Today.AddDays(-ActivityWriter.UserRetentionDays));
    }

    [Fact]
    public async Task The_overview_counts_active_days_and_splits_them_by_browser_and_assistant()
    {
        var anna = await SeedUserAsync("anna@cronus.example", TestDb.DefaultOrgId, "Anna Holm");
        var jonas = await SeedUserAsync("jonas@cronus.example", TestDb.DefaultOrgId, "Jonas Berg");
        await SeedUserAsync("idle@cronus.example", TestDb.DefaultOrgId, "Ida Kjaer");
        await NewService().SetRecordPerPersonAsync(true);
        await SeedUserRowsAsync(
            (anna, Today, ActivityChannel.Web, "ObjectExplorer", 5),
            (anna, Today, ActivityChannel.Mcp, "search_objects", 3),
            (anna, Today.AddDays(-1), ActivityChannel.Web, "Translator", 2),
            (jonas, Today, ActivityChannel.Mcp, "find_references", 4),
            // Outside a 7-day range, inside the range before it.
            (jonas, Today.AddDays(-8), ActivityChannel.Web, "Home", 10));

        var overview = await NewService().GetPeopleOverviewAsync(7);

        overview.Totals.Active.Should().Be(2);
        overview.Totals.Total.Should().BeGreaterThanOrEqualTo(3);
        overview.Totals.Pages.Should().Be(7);
        overview.Totals.PagesBefore.Should().Be(10);
        overview.Totals.Calls.Should().Be(7);
        overview.Totals.CallSubjects.Should().Be(2);
        overview.Bins.Should().HaveCount(7);
        overview.Bins[^1].Should().Be(new UsageBin(Today, 0, 1, 1), "Anna used both today, Jonas only an assistant");
        overview.Bins[^2].Should().Be(new UsageBin(Today.AddDays(-1), 1, 0, 0));
        var annaRow = overview.Rows.Single(r => r.Id == anna);
        annaRow.ActiveDays.Should().Be(2);
        annaRow.TopArea.Should().Be("Object Explorer");
        annaRow.Strip[^1].Should().Be(UsageDayKind.Both);
        overview.Rows.Single(r => r.Name == "Ida Kjaer").LastAt.Should().BeNull();
    }

    [Fact]
    public async Task The_year_chart_ends_on_a_whole_week_and_Home_is_never_the_area_used_most()
    {
        var anna = await SeedUserAsync("anna.year@cronus.example", TestDb.DefaultOrgId, "Anna Year");
        await NewService().SetRecordPerPersonAsync(true);
        await SeedUserRowsAsync(
            (anna, Today, ActivityChannel.Web, "Home", 50),
            (anna, Today.AddDays(-6), ActivityChannel.Web, "Translator", 1));

        var overview = await NewService().GetPeopleOverviewAsync(365);

        overview.BinDays.Should().Be(7);
        overview.Bins[^1].Start.Should().Be(Today.AddDays(-6), "the newest bar covers the last seven days");
        overview.Bins[^1].WebOnly.Should().Be(1);
        overview.Rows.Single(r => r.Id == anna).TopArea.Should().Be("Translator");
    }

    [Fact]
    public async Task The_grid_has_a_column_per_area_used_and_a_row_per_person()
    {
        var anna = await SeedUserAsync("anna@cronus.example", TestDb.DefaultOrgId, "Anna Holm");
        await NewService().SetRecordPerPersonAsync(true);
        await SeedUserRowsAsync(
            (anna, Today, ActivityChannel.Mcp, "search_objects", 3),
            (anna, Today, ActivityChannel.Mcp, "find_references", 2),
            (anna, Today, ActivityChannel.Mcp, "search_recipes", 1));

        var grid = await NewService().GetPeopleMatrixAsync(30, ActivityChannel.Mcp);

        grid.Columns.Should().Equal("Object Explorer", "Cookbook");
        grid.Rows.Single(r => r.Id == anna).Values.Should().Equal(5L, 1L);
    }

    [Fact]
    public async Task An_admin_cannot_read_a_person_from_another_organisation()
    {
        await NewService().SetRecordPerPersonAsync(true);
        var outsider = await SeedUserAsync("someone@other.example", TestDb.OtherOrgId);

        (await NewService().GetPersonAsync(outsider, 30)).Should().BeNull();
    }

    [Fact]
    public async Task The_site_admin_view_has_one_row_per_organisation_and_needs_a_site_admin()
    {
        await using (var ctx = _db.NewContext())
        {
            ctx.OrganizationActivityDays.Add(new OrganizationActivityDay { OrganizationId = TestDb.DefaultOrgId, Day = Today, Channel = ActivityChannel.Web, Area = "Home", Count = 4, LastAt = Now.UtcDateTime });
            ctx.OrganizationActivityDays.Add(new OrganizationActivityDay { OrganizationId = TestDb.OtherOrgId, Day = Today, Channel = ActivityChannel.Mcp, Area = "search_objects", Count = 9, LastAt = Now.UtcDateTime });
            await ctx.SaveChangesAsync();
        }

        var orgAdmin = NewService();
        await orgAdmin.Invoking(s => s.GetOrganizationsOverviewAsync(30)).Should().ThrowAsync<InvalidOperationException>();

        _db.OrgContext.IsSiteAdmin = true;
        var overview = await NewService().GetOrganizationsOverviewAsync(30);
        overview.Rows.Single(r => r.Id == TestDb.DefaultOrgId).Pages.Should().Be(4);
        overview.Rows.Single(r => r.Id == TestDb.OtherOrgId).Calls.Should().Be(9);
        overview.Totals.Active.Should().Be(2);
    }

    [Fact]
    public void Page_addresses_map_to_areas_and_never_carry_the_address()
    {
        ActivityAreas.ForPath("/").Should().Be(ActivityAreas.Home);
        ActivityAreas.ForPath("/solutions/42/environments").Should().Be("Projects");
        ActivityAreas.ForPath("/object-explorer/releases/7").Should().Be("ObjectExplorer");
        ActivityAreas.ForPath("/admin/templates").Should().Be(ActivityAreas.Admin);
        ActivityAreas.ForPath("/site-admin/logs").Should().Be(ActivityAreas.SiteAdmin);
        ActivityAreas.ForPath("/account/security").Should().Be(ActivityAreas.Account);
        ActivityAreas.ForPath("/something-new").Should().Be(ActivityAreas.Other);
        ActivityAreas.WebLabel("Projects").Should().Be("Solutions");
        ActivityAreas.McpLabel("find_references").Should().Be("Find references");
    }

    [Fact]
    public void The_tally_drops_new_keys_once_full_but_keeps_counting_held_ones()
    {
        var buffer = new ActivityBuffer(_clock);
        buffer.Return(Enumerable.Range(1, ActivityBuffer.MaxKeys)
            .Select(i => new ActivityCount(new ActivityKey(1, i, Today, ActivityChannel.Web, "Home"), 1, Now.UtcDateTime)));

        buffer.Record(1, 1, ActivityChannel.Web, "Home");
        buffer.Record(1, ActivityBuffer.MaxKeys + 1, ActivityChannel.Web, "Home");

        buffer.Pending.Should().Be(ActivityBuffer.MaxKeys);
        buffer.Dropped.Should().Be(1);
        buffer.TakeAll().Single(c => c.Key.UserId == 1).Count.Should().Be(2);
    }

    private ActivityWriter NewWriter()
    {
        if (_services is null)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IOrganizationContext>(new AmbientOrganizationContext());
            services.AddDbContext<AppDbContext>(opts => opts.UseNpgsql(_db.ConnectionString));
            _services = services.BuildServiceProvider();
        }
        return new ActivityWriter(_buffer, _services, _clock, NullLogger<ActivityWriter>.Instance, new WorkerHeartbeatRegistry());
    }

    private ActivityService NewService() =>
        new(_db.NewContext(), _db.OrgContext, _clock, NullLogger<ActivityService>.Instance);

    private async Task<int> SeedUserAsync(string email, int organizationId, string name = "Alex Hansen")
    {
        await using var ctx = _db.NewContext();
        var user = new User
        {
            OrganizationId = organizationId, Email = email, DisplayName = name, PasswordHash = "x",
            Role = UserRole.User, Status = UserStatus.Active, CreatedAt = Now.UtcDateTime,
        };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        return user.Id;
    }

    private async Task SeedUserRowsAsync(params (int User, DateOnly Day, ActivityChannel Channel, string Area, long Count)[] rows)
    {
        await using var ctx = _db.NewContext();
        foreach (var r in rows)
        {
            ctx.UserActivityDays.Add(new UserActivityDay
            {
                OrganizationId = TestDb.DefaultOrgId, UserId = r.User, Day = r.Day, Channel = r.Channel,
                Area = r.Area, Count = r.Count, LastAt = r.Day.ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc),
            });
        }
        await ctx.SaveChangesAsync();
    }
}
