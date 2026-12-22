using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSharedExtensionDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "install_shared_extensions",
                table: "oe_release_pipelines",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_shared_extension",
                table: "oe_project_delivery_results",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "shared_artifact_id",
                table: "oe_project_delivery_results",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_delivery_results_shared_artifact",
                table: "oe_project_delivery_results",
                column: "shared_artifact_id");

            migrationBuilder.AddForeignKey(
                name: "FK_oe_project_delivery_results_oe_project_build_artifacts_shar~",
                table: "oe_project_delivery_results",
                column: "shared_artifact_id",
                principalTable: "oe_project_build_artifacts",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_oe_project_delivery_results_oe_project_build_artifacts_shar~",
                table: "oe_project_delivery_results");

            migrationBuilder.DropIndex(
                name: "ix_oe_project_delivery_results_shared_artifact",
                table: "oe_project_delivery_results");

            migrationBuilder.DropColumn(
                name: "install_shared_extensions",
                table: "oe_release_pipelines");

            migrationBuilder.DropColumn(
                name: "is_shared_extension",
                table: "oe_project_delivery_results");

            migrationBuilder.DropColumn(
                name: "shared_artifact_id",
                table: "oe_project_delivery_results");
        }
    }
}
