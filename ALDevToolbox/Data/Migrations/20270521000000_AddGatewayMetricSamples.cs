using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGatewayMetricSamples : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "gateway_metric_samples",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    gateway_id = table.Column<int>(type: "integer", nullable: false),
                    hourly = table.Column<bool>(type: "boolean", nullable: false),
                    at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    samples = table.Column<int>(type: "integer", nullable: false),
                    cpu_average = table.Column<double>(type: "double precision", nullable: false),
                    cpu_peak = table.Column<double>(type: "double precision", nullable: false),
                    memory_used_average = table.Column<long>(type: "bigint", nullable: false),
                    memory_used_peak = table.Column<long>(type: "bigint", nullable: false),
                    memory_total = table.Column<long>(type: "bigint", nullable: false),
                    drives_json = table.Column<string>(type: "jsonb", nullable: false),
                    tiers_json = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_gateway_metric_samples", x => x.id);
                    table.ForeignKey(
                        name: "FK_gateway_metric_samples_gateways_gateway_id",
                        column: x => x.gateway_id,
                        principalTable: "gateways",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_gateway_metric_samples_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_gateway_metric_samples_gateway_id_hourly_at",
                table: "gateway_metric_samples",
                columns: new[] { "gateway_id", "hourly", "at" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_gateway_metric_samples_organization_id",
                table: "gateway_metric_samples",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "gateway_metric_samples");
        }
    }
}
