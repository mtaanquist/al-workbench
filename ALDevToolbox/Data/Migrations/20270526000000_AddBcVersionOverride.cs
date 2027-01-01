using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations;

/// <inheritdoc />
public partial class AddBcVersionOverride : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "bc_version_override",
            table: "oe_projects",
            type: "character varying(20)",
            maxLength: 20,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "project_id",
            table: "github_repository_drift",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ix_github_repository_drift_project_id",
            table: "github_repository_drift",
            column: "project_id");

        migrationBuilder.AddForeignKey(
            name: "FK_github_repository_drift_oe_projects_project_id",
            table: "github_repository_drift",
            column: "project_id",
            principalTable: "oe_projects",
            principalColumn: "id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_github_repository_drift_oe_projects_project_id",
            table: "github_repository_drift");

        migrationBuilder.DropIndex(
            name: "ix_github_repository_drift_project_id",
            table: "github_repository_drift");

        migrationBuilder.DropColumn(
            name: "bc_version_override",
            table: "oe_projects");

        migrationBuilder.DropColumn(
            name: "project_id",
            table: "github_repository_drift");
    }
}
