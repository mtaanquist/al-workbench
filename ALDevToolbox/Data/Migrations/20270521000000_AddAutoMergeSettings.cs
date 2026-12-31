using Microsoft.EntityFrameworkCore.Migrations;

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
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "auto_merge_version_updates",
            table: "organization_settings");

        migrationBuilder.DropColumn(
            name: "auto_merge_workspace_files",
            table: "organization_settings");
    }
}
