using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations;

/// <inheritdoc />
public partial class AddPullRequestBuildBranches : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<List<string>>(
            name: "pull_request_build_branch_list",
            table: "organization_settings",
            type: "text[]",
            nullable: false,
            defaultValueSql: "'{}'::text[]");

        migrationBuilder.AddColumn<string>(
            name: "pull_request_build_branches",
            table: "organization_settings",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "All");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "pull_request_build_branch_list",
            table: "organization_settings");

        migrationBuilder.DropColumn(
            name: "pull_request_build_branches",
            table: "organization_settings");
    }
}
