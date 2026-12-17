using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStorageCapacityBySource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "bc_storage_additional_kb",
                table: "oe_projects",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "bc_storage_default_kb",
                table: "oe_projects",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "bc_storage_user_licenses_kb",
                table: "oe_projects",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "bc_storage_additional_kb",
                table: "oe_projects");

            migrationBuilder.DropColumn(
                name: "bc_storage_default_kb",
                table: "oe_projects");

            migrationBuilder.DropColumn(
                name: "bc_storage_user_licenses_kb",
                table: "oe_projects");
        }
    }
}
