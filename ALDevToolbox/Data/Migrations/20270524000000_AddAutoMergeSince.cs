using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations;

/// <inheritdoc />
public partial class _20270524000000_AddAutoMergeSince : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "auto_merge_version_updates_since",
            table: "organization_settings",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "auto_merge_workspace_files_since",
            table: "organization_settings",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "auto_merge_version_updates_since",
            table: "organization_settings");

        migrationBuilder.DropColumn(
            name: "auto_merge_workspace_files_since",
            table: "organization_settings");
    }
}
