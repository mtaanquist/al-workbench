using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations;

/// <inheritdoc />
public partial class AddRepositoryCounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "branch_count",
            table: "github_repository_file_checks",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "open_pull_request_count",
            table: "github_repository_file_checks",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "branch_count",
            table: "github_repository_file_checks");

        migrationBuilder.DropColumn(
            name: "open_pull_request_count",
            table: "github_repository_file_checks");
    }
}
