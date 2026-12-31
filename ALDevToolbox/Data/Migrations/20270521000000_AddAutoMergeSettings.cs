using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ALDevToolbox.Data.Migrations;

/// <inheritdoc />
public partial class AddAutoMergeSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "auto_merge_version_updates",
            table: "organization_settings",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "auto_merge_workspace_files",
            table: "organization_settings",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "github_workbench_branch_heads",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                organization_id = table.Column<int>(type: "integer", nullable: false),
                repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                branch = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                pull_request_number = table.Column<int>(type: "integer", nullable: false),
                head_sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                trusted = table.Column<bool>(type: "boolean", nullable: false),
                updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_github_workbench_branch_heads", x => x.id);
                table.ForeignKey(
                    name: "FK_github_workbench_branch_heads_organizations_organization_id",
                    column: x => x.organization_id,
                    principalTable: "organizations",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ux_github_workbench_branch_heads_org_repo_branch",
            table: "github_workbench_branch_heads",
            columns: new[] { "organization_id", "repository", "branch" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "github_workbench_branch_heads");

        migrationBuilder.DropColumn(
            name: "auto_merge_version_updates",
            table: "organization_settings");

        migrationBuilder.DropColumn(
            name: "auto_merge_workspace_files",
            table: "organization_settings");
    }
}
