using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectBuildDependencies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "oe_project_build_dependencies",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_build_id = table.Column<int>(type: "integer", nullable: false),
                    app_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    app_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    app_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    source_artifact_id = table.Column<int>(type: "integer", nullable: true),
                    source_project_id = table.Column<int>(type: "integer", nullable: true),
                    source_build_id = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_build_dependencies", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_build_dependencies_oe_project_build_artifacts_so~",
                        column: x => x.source_artifact_id,
                        principalTable: "oe_project_build_artifacts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_build_dependencies_oe_project_builds_project_bui~",
                        column: x => x.project_build_id,
                        principalTable: "oe_project_builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_build_dependencies_oe_projects_source_project_id",
                        column: x => x.source_project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_build_dependencies_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_dependencies_build",
                table: "oe_project_build_dependencies",
                column: "project_build_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_dependencies_organization_id",
                table: "oe_project_build_dependencies",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_dependencies_source_artifact",
                table: "oe_project_build_dependencies",
                column: "source_artifact_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_dependencies_source_project",
                table: "oe_project_build_dependencies",
                column: "source_project_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "oe_project_build_dependencies");
        }
    }
}
