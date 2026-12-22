using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTestPipelines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "test_container_concurrency",
                table: "system_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "oe_test_pipelines",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    build_pipeline_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    bc_version = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    runs_when = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    disabled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    archived_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_test_pipelines", x => x.id);
                    table.CheckConstraint("ck_oe_test_pipelines_archived_is_disabled", "archived_at IS NULL OR disabled_at IS NOT NULL");
                    table.ForeignKey(
                        name: "FK_oe_test_pipelines_oe_pipelines_build_pipeline_id",
                        column: x => x.build_pipeline_id,
                        principalTable: "oe_pipelines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_oe_test_pipelines_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_test_pipelines_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_test_pipelines_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_pipelines_build_pipeline_id",
                table: "oe_test_pipelines",
                column: "build_pipeline_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_pipelines_created_by_user_id",
                table: "oe_test_pipelines",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_pipelines_organization_id",
                table: "oe_test_pipelines",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_pipelines_project_id",
                table: "oe_test_pipelines",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ux_oe_test_pipelines_project_name",
                table: "oe_test_pipelines",
                columns: new[] { "project_id", "name" },
                unique: true,
                filter: "archived_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "oe_test_pipelines");

            migrationBuilder.DropColumn(
                name: "test_container_concurrency",
                table: "system_settings");
        }
    }
}
