using ALDevToolbox.Data;
using ALDevToolbox.Services.Backups;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Tests.Migrations;

/// <summary>
/// Pins how a database from before v13 moves onto the <c>Baseline</c> migration
/// that replaced its 204 migrations, and that the baseline still creates what the
/// EF model cannot describe. See <see cref="MigrationBaseline"/>.
/// </summary>
public sealed class MigrationBaselineTests : IDisposable
{
    private const string FirstSquashedMigrationId = "20260510000000_InitialCreate";

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_database_created_from_the_baseline_is_left_alone()
    {
        var before = await HistoryAsync();

        await using (var ctx = _db.NewContext())
        {
            await MigrationBaseline.AdoptAsync(ctx, TestContext.Current.CancellationToken);
        }

        (await HistoryAsync()).Should().Equal(before);
        before.Should().Contain(MigrationBaseline.BaselineMigrationId);
    }

    [Fact]
    public async Task A_v12_4_database_is_recorded_as_on_the_baseline_keeps_its_old_history_and_has_nothing_pending()
    {
        var ct = TestContext.Current.CancellationToken;
        var later = await RewriteHistoryAsync(FirstSquashedMigrationId, MigrationBaseline.LastSquashedMigrationId);

        await using (var ctx = _db.NewContext())
        {
            await MigrationBaseline.AdoptAsync(ctx, ct);
            // Twice, as a restart would: the second finds the baseline and stops.
            await MigrationBaseline.AdoptAsync(ctx, ct);
            (await ctx.Database.GetPendingMigrationsAsync(ct)).Should().BeEmpty();
        }

        // The old rows stay, so v12.4 still recognises its schema after a rollback.
        (await HistoryAsync()).Should().Equal(
            [FirstSquashedMigrationId, MigrationBaseline.LastSquashedMigrationId, MigrationBaseline.BaselineMigrationId, .. later]);
    }

    [Fact]
    public async Task A_database_older_than_v12_4_is_refused_and_its_history_kept()
    {
        await RewriteHistoryAsync(FirstSquashedMigrationId);
        var before = await HistoryAsync();

        await using (var ctx = _db.NewContext())
        {
            var act = () => MigrationBaseline.AdoptAsync(ctx, TestContext.Current.CancellationToken);
            (await act.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("*older than v12.4*");
        }

        (await HistoryAsync()).Should().Equal(before);
    }

    [Fact]
    public async Task The_baseline_creates_the_indexes_and_check_the_model_cannot_describe()
    {
        await using var ctx = _db.NewContext();
        var names = await ctx.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = 'public'
            UNION ALL
            SELECT conname FROM pg_constraint WHERE connamespace = 'public'::regnamespace
            """).ToListAsync(TestContext.Current.CancellationToken);

        names.Should().Contain([
            "ix_oe_projects_org_name_active",
            "ix_oe_pipelines_project_name_active",
            "ix_oe_release_pipelines_project_name_active",
            "ix_teams_org_name_lower",
            "ix_recipes_search_trgm",
            "ck_workspace_extension_dependencies_one_ref",
        ]);
    }

    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { FirstSquashedMigrationId, MigrationBaseline.LastSquashedMigrationId }, true)]
    [InlineData(new[] { MigrationBaseline.BaselineMigrationId, "20270401000000_AddGateways" }, true)]
    [InlineData(new[] { FirstSquashedMigrationId, "20270328000000_AddMigrationSourceLock" }, false)]
    public void CanUpgrade_accepts_only_histories_this_version_can_bring_forward(string[] applied, bool expected) =>
        MigrationBaseline.CanUpgrade(applied).Should().Be(expected);

    [Fact]
    public void The_restore_reads_migration_ids_from_the_history_tables_copy_block()
    {
        var script = """
            --
            -- PostgreSQL database dump
            --
            SET statement_timeout = 0;
            COPY public."__EFMigrationsHistory" ("MigrationId", "ProductVersion") FROM stdin;
            20260510000000_InitialCreate	10.0.0
            20270329000000_AddActivityDays	10.0.15
            \.

            -- after the block
            """.Split('\n');

        BackupService.ReadMigrationIdsFromDump(script).Should().Equal(
            "20260510000000_InitialCreate",
            "20270329000000_AddActivityDays");
        BackupService.ReadMigrationIdsFromDump(["SET statement_timeout = 0;"]).Should().BeEmpty();
    }

    /// <summary>
    /// Puts the given squashed ids where the baseline's row was, as a database
    /// upgraded through the old migrations would have them. Returns the history
    /// rows after the baseline, which stay.
    /// </summary>
    private async Task<List<string>> RewriteHistoryAsync(params string[] squashedIds)
    {
        var later = (await HistoryAsync()).Where(id => id != MigrationBaseline.BaselineMigrationId).ToList();
        await using var ctx = _db.NewContext();
        await ctx.Database.ExecuteSqlRawAsync(
            """DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = {0}""",
            MigrationBaseline.BaselineMigrationId);
        foreach (var id in squashedIds)
        {
            await ctx.Database.ExecuteSqlRawAsync(
                """INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ({0}, '10.0.15')""",
                id);
        }
        return later;
    }

    private async Task<List<string>> HistoryAsync()
    {
        await using var ctx = _db.NewContext();
        return await ctx.Database.SqlQueryRaw<string>(
                """SELECT "MigrationId" AS "Value" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" """)
            .ToListAsync(TestContext.Current.CancellationToken);
    }
}
