using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ALDevToolbox.Data.Migrations;

/// <inheritdoc />
public partial class _20270525000000_AddAutomaticWorkspaceFilesPullRequests : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<TimeOnly>(
            name: "repository_check_time",
            table: "organization_settings",
            type: "time without time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "auto_workspace_files_pull_requests",
            table: "oe_projects",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "github_workspace_files_offers",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                organization_id = table.Column<int>(type: "integer", nullable: false),
                repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                pull_request_number = table.Column<int>(type: "integer", nullable: false),
                is_automatic = table.Column<bool>(type: "boolean", nullable: false),
                offered_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_github_workspace_files_offers", x => x.id);
                table.ForeignKey(
                    name: "FK_github_workspace_files_offers_organizations_organization_id",
                    column: x => x.organization_id,
                    principalTable: "organizations",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ux_github_workspace_files_offers_org_repo_fingerprint",
            table: "github_workspace_files_offers",
            columns: new[] { "organization_id", "repository", "fingerprint" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "github_workspace_files_offers");

        migrationBuilder.DropColumn(
            name: "repository_check_time",
            table: "organization_settings");

        migrationBuilder.DropColumn(
            name: "auto_workspace_files_pull_requests",
            table: "oe_projects");
    }
}
