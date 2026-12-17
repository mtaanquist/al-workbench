using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <summary>
    /// Gives a database upgraded through the pre-v13 migrations the same object names
    /// and foreign-key indexes as one created from <c>Baseline</c>. Does nothing on a
    /// database created from the baseline.
    /// </summary>
    /// <remarks>
    /// The old migrations left a few names the model no longer produces: foreign keys
    /// and indexes cut at 63 characters by an older EF (no <c>~</c>), two self-referencing
    /// foreign keys named by hand, sequences and not-null constraints that kept the
    /// names of renamed tables (<c>oe_customers</c>, <c>snippets</c>) or columns, and
    /// three foreign-key indexes that were never created. Production worked, but a
    /// later migration that drops or renames one of these by its model name would fail
    /// on production only, and CI could no longer see it, because CI now builds its
    /// databases from the baseline. Renames only touch the catalogue; the three indexes
    /// are on small authoring tables. Column defaults the old migrations left behind are
    /// kept: nothing reads them by name, and removing one could break an insert that
    /// relies on it.
    /// </remarks>
    public partial class AlignUpgradedNamesWithBaseline : Migration
    {
        private static readonly (string Table, string From, string To)[] ForeignKeys =
        [
            ("module_extension_files", "FK_module_extension_files_module_extension_folders_module_exten", "FK_module_extension_files_module_extension_folders_module_exte~"),
            ("module_extension_folders", "FK_module_extension_folders_self_parent_folder_id", "FK_module_extension_folders_module_extension_folders_parent_fo~"),
            ("recipe_suggestion_files", "FK_recipe_suggestion_files_recipe_suggestions_recipe_suggestion", "FK_recipe_suggestion_files_recipe_suggestions_recipe_suggestio~"),
            ("runtime_template_default_modules", "FK_runtime_template_default_modules_organizations_organization_", "FK_runtime_template_default_modules_organizations_organization~"),
            ("runtime_template_default_modules", "FK_runtime_template_default_modules_runtime_templates_runtime_t", "FK_runtime_template_default_modules_runtime_templates_runtime_~"),
            ("runtime_templates", "FK_runtime_templates_application_versions_default_application_v", "FK_runtime_templates_application_versions_default_application_~"),
            ("workspace_extension_dependencies", "FK_workspace_extension_dependencies_workspace_extensions_worksp", "FK_workspace_extension_dependencies_workspace_extensions_works~"),
            ("workspace_extension_files", "FK_workspace_extension_files_workspace_extension_folders_worksp", "FK_workspace_extension_files_workspace_extension_folders_works~"),
            ("workspace_extension_folders", "FK_workspace_extension_folders_self_parent_folder_id", "FK_workspace_extension_folders_workspace_extension_folders_par~"),
            ("workspace_extension_folders", "FK_workspace_extension_folders_workspace_extensions_workspace_e", "FK_workspace_extension_folders_workspace_extensions_workspace_~"),
        ];

        private static readonly (string From, string To)[] Indexes =
        [
            ("IX_recipe_suggestion_files_organization_id_recipe_suggestion_id", "IX_recipe_suggestion_files_organization_id_recipe_suggestion_i~"),
            ("IX_runtime_template_default_modules_runtime_template_id_module_", "IX_runtime_template_default_modules_runtime_template_id_module~"),
            ("IX_runtime_template_default_modules_organization_id_runtime_tem", "IX_runtime_template_default_modules_organization_id_runtime_te~"),
            ("IX_workspace_extension_dependencies_workspace_extension_id_orde", "IX_workspace_extension_dependencies_workspace_extension_id_ord~"),
            ("IX_workspace_extension_files_workspace_extension_folder_id_orde", "IX_workspace_extension_files_workspace_extension_folder_id_ord~"),
            ("IX_workspace_extension_folders_workspace_extension_id_parent_fo", "IX_workspace_extension_folders_workspace_extension_id_parent_f~"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var (table, from, to) in ForeignKeys)
            {
                migrationBuilder.Sql($"""
                    DO $$
                    BEGIN
                        IF EXISTS (SELECT 1 FROM pg_constraint
                                   WHERE conrelid = 'public.{table}'::regclass AND conname = '{from}') THEN
                            ALTER TABLE {table} RENAME CONSTRAINT "{from}" TO "{to}";
                        END IF;
                    END $$;
                    """);
            }
            foreach (var (from, to) in Indexes)
            {
                migrationBuilder.Sql($"""ALTER INDEX IF EXISTS "{from}" RENAME TO "{to}";""");
            }

            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_module_dependencies_module_id" ON module_dependencies (module_id);""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_recipe_files_recipe_id" ON recipe_files (recipe_id);""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_recipe_suggestion_files_recipe_suggestion_id" ON recipe_suggestion_files (recipe_suggestion_id);""");

            // Sequences owned by a column take <table>_<column>_seq, as a fresh
            // CREATE TABLE names them.
            migrationBuilder.Sql("""
                DO $$
                DECLARE r record;
                BEGIN
                    FOR r IN
                        SELECT s.relname AS seq, t.relname || '_' || a.attname || '_seq' AS wanted
                        FROM pg_class s
                        JOIN pg_depend d ON d.objid = s.oid AND d.classid = 'pg_class'::regclass
                                         AND d.refclassid = 'pg_class'::regclass AND d.deptype IN ('a', 'i')
                        JOIN pg_class t ON t.oid = d.refobjid
                        JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = d.refobjsubid
                        WHERE s.relkind = 'S' AND s.relnamespace = 'public'::regnamespace
                    LOOP
                        IF r.seq <> r.wanted AND length(r.wanted) <= 63
                           AND to_regclass('public.' || quote_ident(r.wanted)) IS NULL THEN
                            EXECUTE format('ALTER SEQUENCE %I RENAME TO %I', r.seq, r.wanted);
                        END IF;
                    END LOOP;
                END $$;
                """);

            // Not-null constraints take <table>_<column>_not_null, as PostgreSQL names
            // them when it creates a table.
            migrationBuilder.Sql("""
                DO $$
                DECLARE r record;
                BEGIN
                    FOR r IN
                        SELECT t.relname AS tbl, c.conname AS con, t.relname || '_' || a.attname || '_not_null' AS wanted
                        FROM pg_constraint c
                        JOIN pg_class t ON t.oid = c.conrelid
                        JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = c.conkey[1]
                        WHERE c.contype = 'n' AND c.connamespace = 'public'::regnamespace
                    LOOP
                        IF r.con <> r.wanted AND length(r.wanted) <= 63
                           AND NOT EXISTS (SELECT 1 FROM pg_constraint x
                                           WHERE x.conrelid = ('public.' || quote_ident(r.tbl))::regclass
                                             AND x.conname = r.wanted) THEN
                            EXECUTE format('ALTER TABLE %I RENAME CONSTRAINT %I TO %I', r.tbl, r.con, r.wanted);
                        END IF;
                    END LOOP;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Names only, and the old ones were never meant; nothing to put back.
        }
    }
}
