using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Data;

/// <summary>
/// Moves a database that ran the migrations squashed into <c>Baseline</c> onto the
/// baseline, so <c>MigrateAsync</c> treats it as already there instead of trying to
/// create every table again.
/// </summary>
/// <remarks>
/// Before v13 the schema was built by 204 migrations, <c>InitialCreate</c> to
/// <c>AddActivityDays</c> (v12.4). v13 replaces them with one <c>Baseline</c>
/// migration that creates the same schema. A database that ran all of them is
/// already at the baseline: only its <c>__EFMigrationsHistory</c> rows say so in
/// the old way. This swaps those rows for the baseline's one, in one transaction,
/// and changes nothing else. A database that stopped short of <c>AddActivityDays</c>
/// is refused: the migrations that would bring it forward are gone, so it has to
/// run v12.4 first. An empty or fresh database is left alone and gets the baseline
/// from <c>MigrateAsync</c>.
/// <para>
/// Runs before every <c>MigrateAsync</c> the app does: at startup and after a backup
/// restore. The CI <c>migration-forward-compat</c> job carries the same statement,
/// since <c>dotnet ef database update</c> does not run app code.
/// </para>
/// </remarks>
public static class MigrationBaseline
{
    /// <summary>The migration that replaced the squashed history.</summary>
    public const string BaselineMigrationId = "20270330000000_Baseline";

    /// <summary>The last squashed migration: the one v12.4 ended on.</summary>
    public const string LastSquashedMigrationId = "20270329000000_AddActivityDays";

    /// <summary>The version a refused database has to run first.</summary>
    public const string RequiredVersion = "v12.4";

    /// <summary>What a refused database or backup is told.</summary>
    public const string TooOldMessage =
        "This database was last updated by a version of AL Workbench older than " + RequiredVersion
        + ". This version cannot update it directly. Run " + RequiredVersion
        + ".x against it once so it applies its database updates, then start this version.";

    /// <summary>
    /// The adoption, as one statement. Takes the history table's lock first so two
    /// instances starting at once cannot both swap the rows. Every squashed id sorts
    /// before the baseline's, and every later migration after it, so the delete is a
    /// range rather than a list of 204 ids.
    /// </summary>
    internal const string AdoptSql = $$"""
        DO $adopt$
        BEGIN
            IF to_regclass('public."__EFMigrationsHistory"') IS NULL THEN
                RETURN;
            END IF;
            LOCK TABLE "__EFMigrationsHistory" IN EXCLUSIVE MODE;
            IF NOT EXISTS (SELECT 1 FROM "__EFMigrationsHistory") THEN
                RETURN;
            END IF;
            IF EXISTS (SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{{BaselineMigrationId}}') THEN
                RETURN;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{{LastSquashedMigrationId}}') THEN
                RAISE EXCEPTION '{{TooOldMessage}}';
            END IF;
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" < '{{BaselineMigrationId}}';
            INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
            VALUES ('{{BaselineMigrationId}}', '10.0.16');
        END
        $adopt$;
        """;

    /// <summary>
    /// Swaps a pre-v13 database's squashed history rows for the baseline's. Does
    /// nothing on a fresh database or one already on the baseline; throws on a
    /// database older than v12.4, with <see cref="TooOldMessage"/>.
    /// </summary>
    public static async Task AdoptAsync(DbContext db, CancellationToken ct)
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync(AdoptSql, ct);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "P0001")
        {
            throw new InvalidOperationException(TooOldMessage, ex);
        }
    }

    /// <summary>
    /// Whether a database with these history rows can be brought up to date by this
    /// version: empty, already on the baseline, or at the end of the squashed range.
    /// The backup restore asks this of a dump before it drops anything.
    /// </summary>
    public static bool CanUpgrade(IReadOnlyCollection<string> appliedMigrationIds) =>
        appliedMigrationIds.Count == 0
        || appliedMigrationIds.Contains(BaselineMigrationId)
        || appliedMigrationIds.Contains(LastSquashedMigrationId);
}
