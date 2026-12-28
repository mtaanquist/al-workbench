using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTestRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "oe_test_runs",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    test_pipeline_id = table.Column<int>(type: "integer", nullable: false),
                    project_build_id = table.Column<int>(type: "integer", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    bc_target = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    artifact_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    bc_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    gateway_id = table.Column<int>(type: "integer", nullable: true),
                    gateway_command_id = table.Column<long>(type: "bigint", nullable: true),
                    started_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    queued_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    passed = table.Column<int>(type: "integer", nullable: false),
                    failed = table.Column<int>(type: "integer", nullable: false),
                    skipped = table.Column<int>(type: "integer", nullable: false),
                    results_cut = table.Column<bool>(type: "boolean", nullable: false),
                    failure_message = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    log = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_test_runs", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_test_runs_gateway_commands_gateway_command_id",
                        column: x => x.gateway_command_id,
                        principalTable: "gateway_commands",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_test_runs_gateways_gateway_id",
                        column: x => x.gateway_id,
                        principalTable: "gateways",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_test_runs_oe_project_builds_project_build_id",
                        column: x => x.project_build_id,
                        principalTable: "oe_project_builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_test_runs_oe_test_pipelines_test_pipeline_id",
                        column: x => x.test_pipeline_id,
                        principalTable: "oe_test_pipelines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_test_runs_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_test_runs_users_started_by_user_id",
                        column: x => x.started_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_test_run_results",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    test_run_id = table.Column<int>(type: "integer", nullable: false),
                    codeunit_id = table.Column<int>(type: "integer", nullable: false),
                    codeunit_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    app_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: true),
                    method = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    message = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    duration_ms = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_test_run_results", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_test_run_results_oe_test_runs_test_run_id",
                        column: x => x.test_run_id,
                        principalTable: "oe_test_runs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_test_run_results_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_run_results_organization_id",
                table: "oe_test_run_results",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_run_results_test_run_id",
                table: "oe_test_run_results",
                column: "test_run_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_runs_gateway_command_id",
                table: "oe_test_runs",
                column: "gateway_command_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_runs_gateway_id",
                table: "oe_test_runs",
                column: "gateway_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_test_runs_open",
                table: "oe_test_runs",
                column: "status",
                filter: "status IN ('queued', 'running')");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_runs_organization_id",
                table: "oe_test_runs",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_runs_project_build_id",
                table: "oe_test_runs",
                column: "project_build_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_runs_started_by_user_id",
                table: "oe_test_runs",
                column: "started_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_test_runs_test_pipeline_id_queued_at",
                table: "oe_test_runs",
                columns: new[] { "test_pipeline_id", "queued_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "oe_test_run_results");

            migrationBuilder.DropTable(
                name: "oe_test_runs");
        }
    }
}
