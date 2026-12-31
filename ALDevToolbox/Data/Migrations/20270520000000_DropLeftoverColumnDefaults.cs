using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <summary>
    /// Drops the column defaults that the pre-v13 migrations' <c>AddColumn(defaultValue: ...)</c>
    /// calls left on upgraded databases, so they match a database created from <c>Baseline</c>
    /// (#1850). On a database created from the baseline these columns have no default, and
    /// <c>DROP DEFAULT</c> on such a column does nothing, so no guard is needed.
    /// </summary>
    /// <remarks>
    /// The list is the difference between a database built with the v12.4.1 migrations and
    /// upgraded, and one built fresh from the baseline. Nothing relied on these defaults: EF
    /// writes every mapped column, the only raw inserts go elsewhere, and CI and the tests
    /// already run without them. Left in place, code that started relying on one would work
    /// on production and fail everywhere else. Down restores nothing: a default the model does
    /// not declare is the drift this migration removes.
    /// </remarks>
    public partial class DropLeftoverColumnDefaults : Migration
    {
        /// <summary>The upgraded-only defaults, as (table, column).</summary>
        internal static readonly (string Table, string Column)[] Columns =
        [
            ("modules", "extension_name"),
            ("oe_environment_upgrade_actions", "package_confirmation_due"),
            ("oe_module_variables", "column_end"),
            ("oe_module_variables", "column_start"),
            ("oe_module_variables", "line_number"),
            ("oe_pipelines", "auto_version"),
            ("oe_pipelines", "changed_apps_only"),
            ("oe_pipelines", "name_is_custom"),
            ("oe_project_environments", "update_window_days"),
            ("oe_release_pipelines", "artifact_source"),
            ("oe_release_pipelines", "name_is_custom"),
            ("oe_release_pipelines", "prepare_release_on_new_build"),
            ("oe_release_pipelines", "restrict_branch"),
            ("organization_settings", "auto_join_verified_domain_users"),
            ("organization_settings", "cookbook_guidance"),
            ("organization_settings", "default_supported_countries"),
            ("organization_settings", "require_strong_auth"),
            ("password_reset_tokens", "purpose"),
            ("recipe_downloads", "source"),
            ("recipe_files", "relative_path"),
            ("recipe_suggestion_files", "relative_path"),
            ("recipe_suggestions", "type"),
            ("recipes", "type"),
            ("repository_migrations", "add_template_extensions"),
            ("repository_migrations", "source_repository_ids"),
            ("repository_migrations", "sources_locked"),
            ("repository_migrations", "sources_renamed"),
            ("system_settings", "backup_retention_count"),
            ("system_settings", "backup_schedule_enabled"),
            ("system_settings", "backup_schedule_time_utc"),
            ("system_settings", "index_size_multiplier"),
            ("system_settings", "mcp_enabled"),
            ("system_settings", "offsite_backup_enabled"),
            ("system_settings", "offsite_force_path_style"),
            ("system_settings", "offsite_provider"),
            ("system_settings", "offsite_retention_days"),
            ("system_settings", "per_tenant_backup_retention_count"),
            ("team_members", "manages_updates"),
            ("users", "is_site_admin"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var (table, column) in Columns)
            {
                migrationBuilder.Sql($"ALTER TABLE {table} ALTER COLUMN {column} DROP DEFAULT;");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
