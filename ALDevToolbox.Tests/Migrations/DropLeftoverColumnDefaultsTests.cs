using ALDevToolbox.Data.Migrations;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ALDevToolbox.Tests.Migrations;

/// <summary>
/// Pins that <see cref="DropLeftoverColumnDefaults"/> brings an upgraded database's
/// column defaults in line with a fresh one, and does nothing on a fresh one (#1850).
/// </summary>
public sealed class DropLeftoverColumnDefaultsTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_fresh_database_has_none_of_the_listed_defaults_and_the_migration_runs_again_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = _db.NewContext();

        (await DefaultedColumnsAsync(ctx, ct)).Should().BeEmpty(
            "the list holds only defaults the pre-v13 migrations left behind; a column the model now gives a default belongs out of it");
        await RunUpAsync(ctx, ct);
        (await DefaultedColumnsAsync(ctx, ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_defaults_an_upgraded_database_carries_are_dropped()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = _db.NewContext();
        // Stand in for the pre-v13 history: a default on every listed column, of the
        // kind AddColumn(defaultValue: ...) wrote. Only the type has to fit.
        var types = await ctx.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name || ' ' || data_type AS "Value"
            FROM information_schema.columns WHERE table_schema = 'public'
            """).ToListAsync(ct);
        foreach (var (table, column) in DropLeftoverColumnDefaults.Columns)
        {
            var type = types.Single(t => t.StartsWith($"{table}.{column} ", StringComparison.Ordinal))[($"{table}.{column} ").Length..];
            var value = type switch
            {
                "boolean" => "false",
                "text" or "character varying" => "''",
                "ARRAY" => "ARRAY[]::text[]",
                "time without time zone" => "'02:00:00'",
                _ => "0",
            };
            // Identifiers and literals come from the migration's own column list and the switch above, not input.
            var sql = $"ALTER TABLE {table} ALTER COLUMN {column} SET DEFAULT {value}";
            await ctx.Database.ExecuteSqlRawAsync(sql, ct);
        }
        (await DefaultedColumnsAsync(ctx, ct)).Should().HaveCount(DropLeftoverColumnDefaults.Columns.Length);

        await RunUpAsync(ctx, ct);

        (await DefaultedColumnsAsync(ctx, ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Every_listed_column_exists()
    {
        await using var ctx = _db.NewContext();
        var existing = await ctx.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name AS "Value"
            FROM information_schema.columns WHERE table_schema = 'public'
            """).ToListAsync(TestContext.Current.CancellationToken);

        existing.Should().Contain(DropLeftoverColumnDefaults.Columns.Select(c => $"{c.Table}.{c.Column}"));
    }

    private static async Task RunUpAsync(DbContext ctx, CancellationToken ct)
    {
        var migration = new DropLeftoverColumnDefaults { ActiveProvider = ctx.Database.ProviderName! };
        var commands = ctx.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations, ctx.Model);
        foreach (var command in commands)
        {
            await ctx.Database.ExecuteSqlRawAsync(command.CommandText, ct);
        }
    }

    private static Task<List<string>> DefaultedColumnsAsync(DbContext ctx, CancellationToken ct)
    {
        var names = DropLeftoverColumnDefaults.Columns.Select(c => $"{c.Table}.{c.Column}").ToArray();
        return ctx.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name AS "Value"
            FROM information_schema.columns
            WHERE table_schema = 'public' AND column_default IS NOT NULL
              AND table_name || '.' || column_name = ANY ({0})
            """, (object)names).ToListAsync(ct);
    }
}
