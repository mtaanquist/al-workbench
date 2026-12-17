using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using NpgsqlTypes;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <summary>
    /// The whole schema as AL Workbench v12.4 left it, in one migration. It replaces
    /// the 204 migrations from <c>InitialCreate</c> to <c>AddActivityDays</c>.
    /// </summary>
    /// <remarks>
    /// A fresh database runs this. A database that already ran those migrations has
    /// its history rows swapped for this one before migrating, without any schema
    /// change; see <see cref="ALDevToolbox.Data.MigrationBaseline"/>.
    /// </remarks>
    public partial class Baseline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,");

            migrationBuilder.CreateTable(
                name: "app_log_entries",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    level = table.Column<int>(type: "integer", nullable: false),
                    category = table.Column<string>(type: "text", nullable: false),
                    worker = table.Column<string>(type: "text", nullable: true),
                    message = table.Column<string>(type: "text", nullable: false),
                    exception = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_app_log_entries", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "bcquality_articles",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    article_key = table.Column<string>(type: "text", nullable: false),
                    layer = table.Column<string>(type: "text", nullable: false),
                    domain = table.Column<string>(type: "text", nullable: false),
                    slug = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    keywords = table.Column<List<string>>(type: "text[]", nullable: false),
                    keywords_text = table.Column<string>(type: "text", nullable: false),
                    technologies = table.Column<List<string>>(type: "text[]", nullable: false),
                    countries = table.Column<List<string>>(type: "text[]", nullable: false),
                    application_areas = table.Column<List<string>>(type: "text[]", nullable: false),
                    bc_version_raw = table.Column<string>(type: "text", nullable: false),
                    bc_version_all = table.Column<bool>(type: "boolean", nullable: false),
                    bc_versions = table.Column<List<int>>(type: "integer[]", nullable: false),
                    bc_version_from = table.Column<int>(type: "integer", nullable: true),
                    content_hash = table.Column<string>(type: "text", nullable: false),
                    search_vector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: true, computedColumnSql: "setweight(to_tsvector('english', coalesce(title, '')), 'A') ||\nsetweight(to_tsvector('english', coalesce(keywords_text, '') || ' ' || coalesce(domain, '')), 'B') ||\nsetweight(to_tsvector('english', coalesce(summary, '')), 'C') ||\nsetweight(to_tsvector('english', coalesce(content, '')), 'D')", stored: true),
                    first_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bcquality_articles", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "bcquality_ingest_state",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    commit_sha = table.Column<string>(type: "text", nullable: false),
                    commit_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_success_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_attempt_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    article_count = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bcquality_ingest_state", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "email_outbox",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    to_email = table.Column<string>(type: "text", nullable: false),
                    purpose = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    body_encrypted = table.Column<string>(type: "text", nullable: true),
                    text_body_encrypted = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    attempt_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    next_attempt_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    organization_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_email_outbox", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "login_attempts",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    email = table.Column<string>(type: "text", nullable: false),
                    ip = table.Column<string>(type: "text", nullable: false),
                    succeeded = table.Column<bool>(type: "boolean", nullable: false),
                    timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_login_attempts", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "oauth_applications",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    application_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    client_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    client_secret = table.Column<string>(type: "text", nullable: true),
                    client_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    concurrency_token = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    consent_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    display_name = table.Column<string>(type: "text", nullable: true),
                    display_names = table.Column<string>(type: "text", nullable: true),
                    json_web_key_set = table.Column<string>(type: "text", nullable: true),
                    permissions = table.Column<string>(type: "text", nullable: true),
                    post_logout_redirect_uris = table.Column<string>(type: "text", nullable: true),
                    properties = table.Column<string>(type: "text", nullable: true),
                    redirect_uris = table.Column<string>(type: "text", nullable: true),
                    requirements = table.Column<string>(type: "text", nullable: true),
                    settings = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oauth_applications", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "oauth_scopes",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    concurrency_token = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    description = table.Column<string>(type: "text", nullable: true),
                    descriptions = table.Column<string>(type: "text", nullable: true),
                    display_name = table.Column<string>(type: "text", nullable: true),
                    display_names = table.Column<string>(type: "text", nullable: true),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    properties = table.Column<string>(type: "text", nullable: true),
                    resources = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oauth_scopes", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "oe_file_contents",
                columns: table => new
                {
                    content_hash = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    content_length = table.Column<int>(type: "integer", nullable: false),
                    line_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_file_contents", x => x.content_hash);
                });

            migrationBuilder.CreateTable(
                name: "organizations",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "text", nullable: false),
                    slug = table.Column<string>(type: "text", nullable: false),
                    is_pending = table.Column<bool>(type: "boolean", nullable: false),
                    is_system = table.Column<bool>(type: "boolean", nullable: false),
                    storage_quota_mb = table.Column<int>(type: "integer", nullable: true),
                    mcp_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    disabled_tools = table.Column<List<string>>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    step_up_tools = table.Column<List<string>>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    step_up_window_minutes = table.Column<int>(type: "integer", nullable: false, defaultValue: 15),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_organizations", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "pending_signups",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    email = table.Column<string>(type: "text", nullable: false),
                    link_token_hash = table.Column<string>(type: "text", nullable: false),
                    code_hash = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    verified_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    failed_code_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pending_signups", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "system_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    smtp_host = table.Column<string>(type: "text", nullable: true),
                    smtp_port = table.Column<int>(type: "integer", nullable: true),
                    smtp_user = table.Column<string>(type: "text", nullable: true),
                    smtp_password_encrypted = table.Column<string>(type: "text", nullable: true),
                    smtp_from = table.Column<string>(type: "text", nullable: true),
                    smtp_from_name = table.Column<string>(type: "text", nullable: true),
                    smtp_use_starttls = table.Column<bool>(type: "boolean", nullable: true),
                    banner_text = table.Column<string>(type: "text", nullable: true),
                    backup_schedule_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    backup_schedule_time_utc = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    backup_retention_count = table.Column<int>(type: "integer", nullable: false),
                    per_tenant_backup_retention_count = table.Column<int>(type: "integer", nullable: false),
                    default_storage_quota_mb = table.Column<int>(type: "integer", nullable: true),
                    index_size_multiplier = table.Column<decimal>(type: "numeric(6,3)", nullable: false),
                    offsite_backup_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    offsite_endpoint = table.Column<string>(type: "text", nullable: true),
                    offsite_region = table.Column<string>(type: "text", nullable: true),
                    offsite_bucket = table.Column<string>(type: "text", nullable: true),
                    offsite_prefix = table.Column<string>(type: "text", nullable: true),
                    offsite_access_key_encrypted = table.Column<string>(type: "text", nullable: true),
                    offsite_secret_key_encrypted = table.Column<string>(type: "text", nullable: true),
                    offsite_force_path_style = table.Column<bool>(type: "boolean", nullable: false),
                    offsite_retention_days = table.Column<int>(type: "integer", nullable: false),
                    offsite_provider = table.Column<string>(type: "text", nullable: false),
                    mcp_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    disabled_tools = table.Column<List<string>>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    signup_email_domain_allowlist = table.Column<string>(type: "text", nullable: true),
                    release_download_domain_allowlist = table.Column<string>(type: "text", nullable: true),
                    entra_client_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    entra_client_secret_encrypted = table.Column<string>(type: "text", nullable: true),
                    github_app_id = table.Column<long>(type: "bigint", nullable: true),
                    github_app_slug = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    github_client_id = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    github_client_secret_encrypted = table.Column<string>(type: "text", nullable: true),
                    github_private_key_encrypted = table.Column<string>(type: "text", nullable: true),
                    github_webhook_secret_encrypted = table.Column<string>(type: "text", nullable: true),
                    build_concurrency = table.Column<int>(type: "integer", nullable: true),
                    log_retention_days = table.Column<int>(type: "integer", nullable: false, defaultValue: 7),
                    log_minimum_level = table.Column<int>(type: "integer", nullable: false, defaultValue: 2),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_system_settings", x => x.id);
                    table.CheckConstraint("ck_system_settings_singleton", "id = 1");
                });

            migrationBuilder.CreateTable(
                name: "bcquality_article_samples",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    article_id = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    language = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bcquality_article_samples", x => x.id);
                    table.ForeignKey(
                        name: "FK_bcquality_article_samples_bcquality_articles_article_id",
                        column: x => x.article_id,
                        principalTable: "bcquality_articles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oauth_authorizations",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    application_id = table.Column<string>(type: "text", nullable: true),
                    concurrency_token = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    creation_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    properties = table.Column<string>(type: "text", nullable: true),
                    scopes = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    subject = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oauth_authorizations", x => x.id);
                    table.ForeignKey(
                        name: "FK_oauth_authorizations_oauth_applications_application_id",
                        column: x => x.application_id,
                        principalTable: "oauth_applications",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "application_versions",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    application = table.Column<string>(type: "text", nullable: false),
                    runtime = table.Column<string>(type: "text", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    deprecated = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_application_versions", x => x.id);
                    table.ForeignKey(
                        name: "FK_application_versions_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "customer_modules",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    publisher = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    app_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_customer_modules", x => x.id);
                    table.ForeignKey(
                        name: "FK_customer_modules_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "github_repository_candidates",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    full_name = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    html_url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    clone_url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    default_branch = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    app_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    app_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    app_json_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    discovered_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ignored_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ignored_by_user_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_github_repository_candidates", x => x.id);
                    table.ForeignKey(
                        name: "FK_github_repository_candidates_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "github_repository_checks",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    application = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    checked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_github_repository_checks", x => x.id);
                    table.ForeignKey(
                        name: "FK_github_repository_checks_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "github_repository_file_checks",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    missing_paths = table.Column<List<string>>(type: "text[]", nullable: false),
                    changed_paths = table.Column<List<string>>(type: "text[]", nullable: false),
                    pull_request_number = table.Column<int>(type: "integer", nullable: true),
                    pull_request_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    checked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_github_repository_file_checks", x => x.id);
                    table.ForeignKey(
                        name: "FK_github_repository_file_checks_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "github_repository_standard_files",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_github_repository_standard_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_github_repository_standard_files_organizations_organization~",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "github_update_pull_requests",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    version = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    pull_request_number = table.Column<int>(type: "integer", nullable: false),
                    html_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    is_automatic = table.Column<bool>(type: "boolean", nullable: false),
                    opened_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    superseded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_github_update_pull_requests", x => x.id);
                    table.ForeignKey(
                        name: "FK_github_update_pull_requests_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "modules",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    extension_name = table.Column<string>(type: "text", nullable: false),
                    id_range_size = table.Column<int>(type: "integer", nullable: true),
                    source_id_range_size = table.Column<int>(type: "integer", nullable: true),
                    source_repository = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    source_ref = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    source_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    source_commit_sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    source_fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    source_checked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    source_error = table.Column<string>(type: "text", nullable: true),
                    source_skipped_json = table.Column<string>(type: "jsonb", nullable: true),
                    source_dependencies_json = table.Column<string>(type: "jsonb", nullable: true),
                    deprecated = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_modules", x => x.id);
                    table.ForeignKey(
                        name: "FK_modules_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_artifact_versions",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    country = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    major_minor = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    application_url = table.Column<string>(type: "text", nullable: false),
                    refreshed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_artifact_versions", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_artifact_versions_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "organization_activity_days",
                columns: table => new
                {
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    channel = table.Column<short>(type: "smallint", nullable: false),
                    area = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    count = table.Column<long>(type: "bigint", nullable: false),
                    last_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_organization_activity_days", x => new { x.organization_id, x.day, x.channel, x.area });
                    table.ForeignKey(
                        name: "FK_organization_activity_days_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "organization_assets",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    content_type = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<byte[]>(type: "bytea", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_organization_assets", x => x.id);
                    table.ForeignKey(
                        name: "FK_organization_assets_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "organization_email_domains",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    domain = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_organization_email_domains", x => x.id);
                    table.ForeignKey(
                        name: "FK_organization_email_domains_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "organization_files",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    mustache_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    scope = table.Column<string>(type: "text", nullable: false, defaultValue: "WorkspaceRoot"),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_organization_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_organization_files_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "organization_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    default_publisher = table.Column<string>(type: "text", nullable: false),
                    default_url = table.Column<string>(type: "text", nullable: true),
                    default_logo = table.Column<string>(type: "text", nullable: true),
                    default_supported_countries = table.Column<List<string>>(type: "text[]", nullable: false),
                    default_id_range_from = table.Column<int>(type: "integer", nullable: false),
                    default_id_range_to = table.Column<int>(type: "integer", nullable: false),
                    default_brief = table.Column<string>(type: "text", nullable: false),
                    default_core_description = table.Column<string>(type: "text", nullable: false),
                    code_workspace_json = table.Column<string>(type: "text", nullable: false),
                    naming_folder_style = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "PascalCase"),
                    naming_repository_style = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "KebabCase"),
                    extension_prefix_mode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "PerWorkspace"),
                    extension_prefix = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    cookbook_guidance = table.Column<string>(type: "text", nullable: false),
                    require_strong_auth = table.Column<bool>(type: "boolean", nullable: false),
                    auto_join_verified_domain_users = table.Column<bool>(type: "boolean", nullable: false),
                    machine_translation_provider = table.Column<string>(type: "text", nullable: false, defaultValue: "deepl"),
                    machine_translation_api_key_encrypted = table.Column<string>(type: "text", nullable: true),
                    machine_translation_trigger = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    auto_import_releases_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    auto_import_country = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    auto_import_previews_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    agents_may_deploy_to_production = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    record_user_activity = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    auto_import_last_run_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    allowed_repository_providers = table.Column<List<string>>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    entra_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    entra_allowed_tenant_ids = table.Column<List<string>>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    entra_client_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    entra_client_secret_encrypted = table.Column<string>(type: "text", nullable: true),
                    bc_client_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    bc_client_secret_encrypted = table.Column<string>(type: "text", nullable: true),
                    bc_client_secret_expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    local_login_policy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "AllowAll"),
                    upgrade_permission_scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "AssignedTeams"),
                    github_installation_id = table.Column<long>(type: "bigint", nullable: true),
                    github_org_login = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    github_installation_permissions = table.Column<string>(type: "jsonb", nullable: true),
                    github_connected_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    github_repository_ruleset_json = table.Column<string>(type: "jsonb", nullable: true),
                    display_time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    default_delivery_window_production_start = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    default_delivery_window_production_end = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    default_delivery_window_sandbox_start = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    default_delivery_window_sandbox_end = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    environment_refresh_interval_minutes = table.Column<int>(type: "integer", nullable: false, defaultValue: 1440),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_organization_settings", x => x.id);
                    table.ForeignKey(
                        name: "FK_organization_settings_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "organization_usage_snapshots",
                columns: table => new
                {
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    logical_bytes = table.Column<long>(type: "bigint", nullable: false),
                    index_bytes = table.Column<long>(type: "bigint", nullable: false),
                    computed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_organization_usage_snapshots", x => x.organization_id);
                    table.ForeignKey(
                        name: "FK_organization_usage_snapshots_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "teams",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams", x => x.id);
                    table.ForeignKey(
                        name: "FK_teams_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "translation_memory",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    source_language = table.Column<string>(type: "text", nullable: false),
                    target_language = table.Column<string>(type: "text", nullable: false),
                    source_text = table.Column<string>(type: "text", nullable: false),
                    target_text = table.Column<string>(type: "text", nullable: false),
                    source_hash = table.Column<string>(type: "text", nullable: false),
                    target_hash = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    origin = table.Column<string>(type: "text", nullable: true),
                    source_repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    source_path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    hit_count = table.Column<int>(type: "integer", nullable: false),
                    score = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_translation_memory", x => x.id);
                    table.ForeignKey(
                        name: "FK_translation_memory_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "translation_memory_sources",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    blob_sha = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    last_ingested_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    unit_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_translation_memory_sources", x => x.id);
                    table.ForeignKey(
                        name: "FK_translation_memory_sources_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "users",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    password_hash = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    is_site_admin = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_login_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    totp_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    email_mfa_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    pending_email = table.Column<string>(type: "text", nullable: true),
                    pending_email_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    credentials_changed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_users", x => x.id);
                    table.ForeignKey(
                        name: "FK_users_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "well_known_dependencies",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    dep_id = table.Column<string>(type: "text", nullable: false),
                    dep_name = table.Column<string>(type: "text", nullable: false),
                    dep_publisher = table.Column<string>(type: "text", nullable: false),
                    dep_version_default = table.Column<string>(type: "text", nullable: false),
                    category = table.Column<string>(type: "text", nullable: true),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_well_known_dependencies", x => x.id);
                    table.ForeignKey(
                        name: "FK_well_known_dependencies_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oauth_tokens",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    application_id = table.Column<string>(type: "text", nullable: true),
                    authorization_id = table.Column<string>(type: "text", nullable: true),
                    concurrency_token = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    creation_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    expiration_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    payload = table.Column<string>(type: "text", nullable: true),
                    properties = table.Column<string>(type: "text", nullable: true),
                    redemption_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    reference_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    subject = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    type = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oauth_tokens", x => x.id);
                    table.ForeignKey(
                        name: "FK_oauth_tokens_oauth_applications_application_id",
                        column: x => x.application_id,
                        principalTable: "oauth_applications",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "FK_oauth_tokens_oauth_authorizations_authorization_id",
                        column: x => x.authorization_id,
                        principalTable: "oauth_authorizations",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "oe_releases",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    label = table.Column<string>(type: "text", nullable: false),
                    bc_version = table.Column<string>(type: "text", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    dedup_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    is_prerelease = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    publisher = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    project_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    parent_release_id = table.Column<int>(type: "integer", nullable: true),
                    application_version_id = table.Column<int>(type: "integer", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    status_message = table.Column<string>(type: "text", nullable: true),
                    skipped_apps_json = table.Column<string>(type: "jsonb", nullable: true),
                    imported_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    source_file_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    source_content_length = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_releases", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_releases_application_versions_application_version_id",
                        column: x => x.application_version_id,
                        principalTable: "application_versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_releases_oe_releases_parent_release_id",
                        column: x => x.parent_release_id,
                        principalTable: "oe_releases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_oe_releases_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "recipes",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    keywords = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<int>(type: "integer", nullable: false),
                    deprecated = table.Column<bool>(type: "boolean", nullable: false),
                    instructions = table.Column<string>(type: "text", nullable: true),
                    minimum_application_version_id = table.Column<int>(type: "integer", nullable: true),
                    estimated_value_hours = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recipes", x => x.id);
                    table.ForeignKey(
                        name: "FK_recipes_application_versions_minimum_application_version_id",
                        column: x => x.minimum_application_version_id,
                        principalTable: "application_versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_recipes_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "runtime_templates",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    runtime = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    default_application_version_id = table.Column<int>(type: "integer", nullable: true),
                    default_application_version_latest = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    defaults_json = table.Column<string>(type: "jsonb", nullable: false),
                    app_source_cop_json = table.Column<string>(type: "jsonb", nullable: false),
                    code_workspace_json = table.Column<string>(type: "text", nullable: true),
                    core_id_range_from = table.Column<int>(type: "integer", nullable: false),
                    core_id_range_to = table.Column<int>(type: "integer", nullable: false),
                    module_id_range_start = table.Column<int>(type: "integer", nullable: false),
                    module_id_range_size = table.Column<int>(type: "integer", nullable: false),
                    deprecated = table.Column<bool>(type: "boolean", nullable: false),
                    is_default = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_runtime_templates", x => x.id);
                    table.ForeignKey(
                        name: "FK_runtime_templates_application_versions_default_application_~",
                        column: x => x.default_application_version_id,
                        principalTable: "application_versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_runtime_templates_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "module_dependencies",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    dep_id = table.Column<string>(type: "text", nullable: false),
                    dep_name = table.Column<string>(type: "text", nullable: false),
                    dep_publisher = table.Column<string>(type: "text", nullable: false),
                    dep_version = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_module_dependencies", x => x.id);
                    table.ForeignKey(
                        name: "FK_module_dependencies_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "module_extension_folders",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<int>(type: "integer", nullable: false),
                    parent_folder_id = table.Column<int>(type: "integer", nullable: true),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_module_extension_folders", x => x.id);
                    table.ForeignKey(
                        name: "FK_module_extension_folders_module_extension_folders_parent_fo~",
                        column: x => x.parent_folder_id,
                        principalTable: "module_extension_folders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_module_extension_folders_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "audit_log",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    changed_by = table.Column<string>(type: "text", nullable: false),
                    changed_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    organization_id = table.Column<int>(type: "integer", nullable: true),
                    entity_type = table.Column<string>(type: "text", nullable: false),
                    entity_id = table.Column<int>(type: "integer", nullable: false),
                    action = table.Column<string>(type: "text", nullable: false),
                    entity_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    snapshot_json = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit_log", x => x.id);
                    table.ForeignKey(
                        name: "FK_audit_log_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_audit_log_users_changed_by_user_id",
                        column: x => x.changed_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "backups",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    file_size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    is_pinned = table.Column<bool>(type: "boolean", nullable: false),
                    offsite_uploaded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    offsite_object_key = table.Column<string>(type: "text", nullable: true),
                    recovered_from_deployment_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_backups", x => x.id);
                    table.ForeignKey(
                        name: "FK_backups_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "invites",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    welcome_message = table.Column<string>(type: "text", nullable: true),
                    token_hash = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    accepted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    invited_by_user_id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_invites", x => x.id);
                    table.ForeignKey(
                        name: "FK_invites_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_invites_users_invited_by_user_id",
                        column: x => x.invited_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "oauth_consents",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    client_id = table.Column<string>(type: "text", nullable: false),
                    scopes_granted = table.Column<string>(type: "text", nullable: false),
                    granted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    strong_auth_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oauth_consents", x => x.id);
                    table.ForeignKey(
                        name: "FK_oauth_consents_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oauth_consents_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_environment_upgrades",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    target_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    planned_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    note = table.Column<string>(type: "text", nullable: true),
                    move_date_after_update = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    created_by = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    closed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    closed_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    closed_by = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_environment_upgrades", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrades_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrades_users_closed_by_user_id",
                        column: x => x.closed_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrades_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_projects",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    short_name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    slug = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    default_artifact_country = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    visibility = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "Public"),
                    hosting_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    bc_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    license_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    user_experience = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    client_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    voice_account_number = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    bc_storage_quota_kb = table.Column<long>(type: "bigint", nullable: true),
                    bc_storage_default_kb = table.Column<long>(type: "bigint", nullable: true),
                    bc_storage_user_licenses_kb = table.Column<long>(type: "bigint", nullable: true),
                    bc_storage_additional_kb = table.Column<long>(type: "bigint", nullable: true),
                    bc_storage_fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    access_description = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    hosting_notes = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    knowledge_notes = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    bc_tenant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    bc_client_id = table.Column<string>(type: "text", nullable: true),
                    bc_client_secret_encrypted = table.Column<string>(type: "text", nullable: true),
                    bc_client_secret_expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    bc_credentials_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    bc_time_zone = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    bc_connection_verified_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    bc_environments_fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    discovered_extensions_json = table.Column<string>(type: "text", nullable: true),
                    discovered_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    discovery_error = table.Column<string>(type: "text", nullable: true),
                    auto_update_pull_requests = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    auto_update_pull_requests_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    auto_update_pull_requests_blocked = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_projects", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_projects_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_projects_users_auto_update_pull_requests_by_user_id",
                        column: x => x.auto_update_pull_requests_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_projects_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "password_reset_tokens",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    token_hash = table.Column<string>(type: "text", nullable: false),
                    purpose = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    consumed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    failed_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_password_reset_tokens", x => x.id);
                    table.ForeignKey(
                        name: "FK_password_reset_tokens_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "per_tenant_backups",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    file_size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    schema_version = table.Column<int>(type: "integer", nullable: false),
                    is_pinned = table.Column<bool>(type: "boolean", nullable: false),
                    offsite_uploaded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    offsite_object_key = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_per_tenant_backups", x => x.id);
                    table.ForeignKey(
                        name: "FK_per_tenant_backups_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_per_tenant_backups_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "personal_access_tokens",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    token_hash = table.Column<string>(type: "text", nullable: false),
                    token_prefix = table.Column<string>(type: "text", nullable: false),
                    scopes = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_used_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_personal_access_tokens", x => x.id);
                    table.ForeignKey(
                        name: "FK_personal_access_tokens_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_personal_access_tokens_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sealed_links",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: false),
                    token = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    label = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ciphertext = table.Column<byte[]>(type: "bytea", nullable: true),
                    iv = table.Column<byte[]>(type: "bytea", nullable: false),
                    link_check_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    passphrase_salt = table.Column<byte[]>(type: "bytea", nullable: true),
                    passphrase_check_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                    failed_passphrase_attempts = table.Column<int>(type: "integer", nullable: false),
                    max_views = table.Column<int>(type: "integer", nullable: false),
                    view_count = table.Column<int>(type: "integer", nullable: false),
                    notified_view_count = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    closed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    closed_reason = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    lockout_notified = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sealed_links", x => x.id);
                    table.ForeignKey(
                        name: "FK_sealed_links_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_sealed_links_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "signup_requests",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: true),
                    email = table.Column<string>(type: "text", nullable: false),
                    requested_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    decided_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    decision = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_signup_requests", x => x.id);
                    table.ForeignKey(
                        name: "FK_signup_requests_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_signup_requests_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "team_members",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    team_id = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    is_manager = table.Column<bool>(type: "boolean", nullable: false),
                    manages_updates = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_team_members", x => x.id);
                    table.ForeignKey(
                        name: "FK_team_members_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_team_members_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_team_members_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "translation_memory_votes",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    entry_id = table.Column<long>(type: "bigint", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    value = table.Column<short>(type: "smallint", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_translation_memory_votes", x => x.id);
                    table.ForeignKey(
                        name: "FK_translation_memory_votes_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_translation_memory_votes_translation_memory_entry_id",
                        column: x => x.entry_id,
                        principalTable: "translation_memory",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_translation_memory_votes_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_activity_days",
                columns: table => new
                {
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    channel = table.Column<short>(type: "smallint", nullable: false),
                    area = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    count = table.Column<long>(type: "bigint", nullable: false),
                    last_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_activity_days", x => new { x.organization_id, x.user_id, x.day, x.channel, x.area });
                    table.ForeignKey(
                        name: "FK_user_activity_days_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_user_activity_days_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_external_logins",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    issuer = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    display_identity = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_login_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    access_token_encrypted = table.Column<string>(type: "text", nullable: true),
                    refresh_token_encrypted = table.Column<string>(type: "text", nullable: true),
                    access_token_expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_org_member = table.Column<bool>(type: "boolean", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_external_logins", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_external_logins_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_notification_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    delivery = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    in_app = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_notification_settings", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_notification_settings_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_user_notification_settings_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_passkeys",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    credential_id = table.Column<byte[]>(type: "bytea", nullable: false),
                    public_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    sign_counter = table.Column<long>(type: "bigint", nullable: false),
                    transports = table.Column<string>(type: "text", nullable: false),
                    aaguid = table.Column<Guid>(type: "uuid", nullable: true),
                    nickname = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_used_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_passkeys", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_passkeys_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_recovery_codes",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    code_hash = table.Column<string>(type: "text", nullable: false),
                    consumed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_recovery_codes", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_recovery_codes_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_repository_tokens",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    provider = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    token_encrypted = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_used_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_repository_tokens", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_repository_tokens_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_user_repository_tokens_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_totp_secrets",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    secret_encrypted = table.Column<string>(type: "text", nullable: false),
                    confirmed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_used_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_used_time_step = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_totp_secrets", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_totp_secrets_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_import_jobs",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    release_id = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: true),
                    is_site_admin = table.Column<bool>(type: "boolean", nullable: false),
                    is_system_organization = table.Column<bool>(type: "boolean", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: true),
                    download_url = table.Column<string>(type: "text", nullable: true),
                    staged_zip_path = table.Column<string>(type: "text", nullable: true),
                    staged_is_dvd = table.Column<bool>(type: "boolean", nullable: true),
                    store_symbol_reference = table.Column<bool>(type: "boolean", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    error_message = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_import_jobs", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_import_jobs_oe_releases_release_id",
                        column: x => x.release_id,
                        principalTable: "oe_releases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_import_jobs_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_import_jobs_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_modules",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    release_id = table.Column<int>(type: "integer", nullable: false),
                    app_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    publisher = table.Column<string>(type: "text", nullable: false),
                    version = table.Column<string>(type: "text", nullable: false),
                    target = table.Column<string>(type: "text", nullable: true),
                    runtime = table.Column<string>(type: "text", nullable: true),
                    is_test = table.Column<bool>(type: "boolean", nullable: false),
                    is_internal = table.Column<bool>(type: "boolean", nullable: false),
                    is_language_pack = table.Column<bool>(type: "boolean", nullable: false),
                    dependencies_json = table.Column<string>(type: "jsonb", nullable: false),
                    dependency_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    app_file_hash = table.Column<string>(type: "text", nullable: true),
                    symbol_reference_content_hash = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_modules", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_modules_oe_file_contents_symbol_reference_content_hash",
                        column: x => x.symbol_reference_content_hash,
                        principalTable: "oe_file_contents",
                        principalColumn: "content_hash",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_oe_modules_oe_releases_release_id",
                        column: x => x.release_id,
                        principalTable: "oe_releases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_modules_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_build_results",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    release_id = table.Column<int>(type: "integer", nullable: false),
                    app_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    app_id = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    message = table.Column<string>(type: "text", nullable: true),
                    repo_url = table.Column<string>(type: "text", nullable: true),
                    commit_sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    commit_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_build_results", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_build_results_oe_releases_release_id",
                        column: x => x.release_id,
                        principalTable: "oe_releases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_build_results_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_release_dependencies",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    release_id = table.Column<int>(type: "integer", nullable: false),
                    dependency_release_id = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_release_dependencies", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_release_dependencies_oe_releases_dependency_release_id",
                        column: x => x.dependency_release_id,
                        principalTable: "oe_releases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_release_dependencies_oe_releases_release_id",
                        column: x => x.release_id,
                        principalTable: "oe_releases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_release_dependencies_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "recipe_files",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    recipe_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    relative_path = table.Column<string>(type: "text", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recipe_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_recipe_files_recipes_recipe_id",
                        column: x => x.recipe_id,
                        principalTable: "recipes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "recipe_suggestions",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    suggested_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    title = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    keywords = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<int>(type: "integer", nullable: false),
                    instructions = table.Column<string>(type: "text", nullable: true),
                    estimated_value_hours = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: true),
                    minimum_application_version_id = table.Column<int>(type: "integer", nullable: true),
                    decision = table.Column<string>(type: "text", nullable: false),
                    requested_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    decided_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    decision_note = table.Column<string>(type: "text", nullable: true),
                    approved_recipe_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recipe_suggestions", x => x.id);
                    table.ForeignKey(
                        name: "FK_recipe_suggestions_application_versions_minimum_application~",
                        column: x => x.minimum_application_version_id,
                        principalTable: "application_versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_recipe_suggestions_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_recipe_suggestions_recipes_approved_recipe_id",
                        column: x => x.approved_recipe_id,
                        principalTable: "recipes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_recipe_suggestions_users_decided_by_user_id",
                        column: x => x.decided_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_recipe_suggestions_users_suggested_by_user_id",
                        column: x => x.suggested_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "runtime_template_default_modules",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    runtime_template_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_runtime_template_default_modules", x => x.id);
                    table.ForeignKey(
                        name: "FK_runtime_template_default_modules_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_runtime_template_default_modules_organizations_organization~",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_runtime_template_default_modules_runtime_templates_runtime_~",
                        column: x => x.runtime_template_id,
                        principalTable: "runtime_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "runtime_template_included_files",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    runtime_template_id = table.Column<int>(type: "integer", nullable: false),
                    organization_file_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_runtime_template_included_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_runtime_template_included_files_organization_files_organiza~",
                        column: x => x.organization_file_id,
                        principalTable: "organization_files",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_runtime_template_included_files_organizations_organization_~",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_runtime_template_included_files_runtime_templates_runtime_t~",
                        column: x => x.runtime_template_id,
                        principalTable: "runtime_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "runtime_template_root_folders",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    runtime_template_id = table.Column<int>(type: "integer", nullable: false),
                    path = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_runtime_template_root_folders", x => x.id);
                    table.ForeignKey(
                        name: "FK_runtime_template_root_folders_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_runtime_template_root_folders_runtime_templates_runtime_tem~",
                        column: x => x.runtime_template_id,
                        principalTable: "runtime_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "workspace_extensions",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    template_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false),
                    name_template = table.Column<string>(type: "text", nullable: false),
                    required = table.Column<bool>(type: "boolean", nullable: false),
                    application = table.Column<string>(type: "text", nullable: true),
                    runtime = table.Column<string>(type: "text", nullable: true),
                    id_range_from = table.Column<int>(type: "integer", nullable: true),
                    id_range_to = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspace_extensions", x => x.id);
                    table.ForeignKey(
                        name: "FK_workspace_extensions_runtime_templates_template_id",
                        column: x => x.template_id,
                        principalTable: "runtime_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "module_extension_files",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_extension_folder_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    is_example = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_module_extension_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_module_extension_files_module_extension_folders_module_exte~",
                        column: x => x.module_extension_folder_id,
                        principalTable: "module_extension_folders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "notification_digest_items",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    delivery = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    detail = table.Column<string>(type: "text", nullable: true),
                    url = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: true),
                    solution_name = table.Column<string>(type: "text", nullable: true),
                    subject = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_notification_digest_items", x => x.id);
                    table.ForeignKey(
                        name: "FK_notification_digest_items_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_notification_digest_items_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_notification_digest_items_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_contacts",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    company = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    email = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    phone = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_contacts", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_contacts_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_contacts_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_environments",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    missing_since = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    friendly_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    application_family = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    status_fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    country_code = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    aad_tenant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    web_client_login_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    location_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    geo_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ring_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    app_source_apps_update_cadence = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    grace_period_start_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    enforced_update_period_start_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    soft_deleted_on = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    hard_delete_pending_on = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    delete_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    update_window_start = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    update_window_end = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    update_window_days = table.Column<short>(type: "smallint", nullable: false),
                    bc_update_window_start = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    bc_update_window_end = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    bc_update_window_time_zone_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    bc_update_window_time_zone_iana = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    bc_update_window_fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    bc_next_update_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    bc_next_update_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    bc_next_update_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    bc_next_update_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    bc_next_update_latest_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    bc_next_update_ignores_window = table.Column<bool>(type: "boolean", nullable: true),
                    bc_next_update_fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    bc_offered_versions = table.Column<List<string>>(type: "text[]", nullable: true),
                    bc_database_kb = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_environments", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_environments_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_environments_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_followers",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    following = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_followers", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_followers_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_followers_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_followers_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_integrations",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    direction = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_integrations", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_integrations_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_integrations_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_modules",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    note = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_modules", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_modules_customer_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "customer_modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_modules_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_modules_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_people",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    roles = table.Column<string[]>(type: "character varying(30)[]", nullable: false),
                    areas = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_people", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_people_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_people_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_people_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_repositories",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    added_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    access_confirmed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    access_confirmed_by_user_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_repositories", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_repositories_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_repositories_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_repositories_users_access_confirmed_by_user_id",
                        column: x => x.access_confirmed_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_repositories_users_added_by_user_id",
                        column: x => x.added_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_symbols",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    file_name = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: false),
                    content = table.Column<byte[]>(type: "bytea", nullable: false),
                    content_length = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_symbols", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_symbols_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_symbols_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_teams",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    team_id = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_teams", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_teams_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_teams_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_teams_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "recipe_downloads",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    recipe_id = table.Column<int>(type: "integer", nullable: false),
                    customer_name = table.Column<string>(type: "text", nullable: true),
                    source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    project_id = table.Column<int>(type: "integer", nullable: true),
                    downloaded_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    downloaded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recipe_downloads", x => x.id);
                    table.ForeignKey(
                        name: "FK_recipe_downloads_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_recipe_downloads_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_recipe_downloads_recipes_recipe_id",
                        column: x => x.recipe_id,
                        principalTable: "recipes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_recipe_downloads_users_downloaded_by_user_id",
                        column: x => x.downloaded_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "repository_migrations",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    source_project = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    source_project_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    sources = table.Column<string>(type: "text", nullable: false),
                    source_repository_ids = table.Column<string>(type: "text", nullable: false),
                    customer_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    short_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    template_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    add_template_extensions = table.Column<bool>(type: "boolean", nullable: false),
                    repository_full_name = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    repository_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    repository_github_id = table.Column<long>(type: "bigint", nullable: true),
                    companion_repositories = table.Column<string>(type: "text", nullable: true),
                    project_id = table.Column<int>(type: "integer", nullable: true),
                    succeeded = table.Column<bool>(type: "boolean", nullable: false),
                    message = table.Column<string>(type: "text", nullable: true),
                    sources_locked = table.Column<bool>(type: "boolean", nullable: false),
                    sources_renamed = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_migrations", x => x.id);
                    table.ForeignKey(
                        name: "FK_repository_migrations_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_repository_migrations_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_repository_migrations_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "user_notifications",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    detail = table.Column<string>(type: "text", nullable: true),
                    path = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: true),
                    solution_name = table.Column<string>(type: "text", nullable: true),
                    subject = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    read_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_notifications", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_notifications_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_user_notifications_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_user_notifications_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sealed_link_events",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    sealed_link_id = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ip_address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sealed_link_events", x => x.id);
                    table.ForeignKey(
                        name: "FK_sealed_link_events_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_sealed_link_events_sealed_links_sealed_link_id",
                        column: x => x.sealed_link_id,
                        principalTable: "sealed_links",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_module_files",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<long>(type: "bigint", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false),
                    content_hash = table.Column<string>(type: "text", nullable: false),
                    line_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_module_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_module_files_oe_file_contents_content_hash",
                        column: x => x.content_hash,
                        principalTable: "oe_file_contents",
                        principalColumn: "content_hash",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_oe_module_files_oe_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "oe_modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_files_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "recipe_suggestion_files",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    recipe_suggestion_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    relative_path = table.Column<string>(type: "text", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recipe_suggestion_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_recipe_suggestion_files_recipe_suggestions_recipe_suggestio~",
                        column: x => x.recipe_suggestion_id,
                        principalTable: "recipe_suggestions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "workspace_extension_dependencies",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    workspace_extension_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    ref_extension_path = table.Column<string>(type: "text", nullable: true),
                    ref_module_key = table.Column<string>(type: "text", nullable: true),
                    lit_id = table.Column<string>(type: "text", nullable: true),
                    lit_name = table.Column<string>(type: "text", nullable: true),
                    lit_publisher = table.Column<string>(type: "text", nullable: true),
                    lit_version = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspace_extension_dependencies", x => x.id);
                    table.ForeignKey(
                        name: "FK_workspace_extension_dependencies_workspace_extensions_works~",
                        column: x => x.workspace_extension_id,
                        principalTable: "workspace_extensions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "workspace_extension_folders",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    workspace_extension_id = table.Column<int>(type: "integer", nullable: false),
                    parent_folder_id = table.Column<int>(type: "integer", nullable: true),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspace_extension_folders", x => x.id);
                    table.ForeignKey(
                        name: "FK_workspace_extension_folders_workspace_extension_folders_par~",
                        column: x => x.parent_folder_id,
                        principalTable: "workspace_extension_folders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_workspace_extension_folders_workspace_extensions_workspace_~",
                        column: x => x.workspace_extension_id,
                        principalTable: "workspace_extensions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "github_repository_drift",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    repository = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    field = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    current = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    proposed = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    release_id = table.Column<int>(type: "integer", nullable: false),
                    environment_id = table.Column<int>(type: "integer", nullable: true),
                    detected_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_github_repository_drift", x => x.id);
                    table.ForeignKey(
                        name: "FK_github_repository_drift_oe_project_environments_environment~",
                        column: x => x.environment_id,
                        principalTable: "oe_project_environments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_github_repository_drift_oe_releases_release_id",
                        column: x => x.release_id,
                        principalTable: "oe_releases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_github_repository_drift_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_environment_apps",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    environment_id = table.Column<int>(type: "integer", nullable: false),
                    app_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    publisher = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_environment_apps", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_environment_apps_oe_project_environments_environment_id",
                        column: x => x.environment_id,
                        principalTable: "oe_project_environments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_apps_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_environment_upgrade_actions",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    environment_id = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    target_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    upgrade_id = table.Column<int>(type: "integer", nullable: true),
                    package_file_name = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: true),
                    package_content = table.Column<byte[]>(type: "bytea", nullable: true),
                    package_bc_app_id = table.Column<Guid>(type: "uuid", nullable: true),
                    package_bc_operation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    package_confirmation_due = table.Column<bool>(type: "boolean", nullable: false),
                    update_result = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    automatic = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    update_checked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    package_batch_id = table.Column<Guid>(type: "uuid", nullable: true),
                    package_batch_order = table.Column<int>(type: "integer", nullable: true),
                    app_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    update_prerequisite_app_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    requested_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    requested_by = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    requested_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    execute_after = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    scheduled_by_window = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    outcome = table.Column<string>(type: "text", nullable: true),
                    cancelled_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    cancelled_by = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    cancelled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_environment_upgrade_actions", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_actions_oe_environment_upgrades_upgr~",
                        column: x => x.upgrade_id,
                        principalTable: "oe_environment_upgrades",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_actions_oe_project_environments_envi~",
                        column: x => x.environment_id,
                        principalTable: "oe_project_environments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_actions_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_actions_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_actions_users_cancelled_by_user_id",
                        column: x => x.cancelled_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_actions_users_requested_by_user_id",
                        column: x => x.requested_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_environment_upgrade_lines",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    upgrade_id = table.Column<int>(type: "integer", nullable: false),
                    environment_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    is_open = table.Column<bool>(type: "boolean", nullable: false),
                    assignee_user_id = table.Column<int>(type: "integer", nullable: true),
                    checked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    checked_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    checked_by = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    added_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_notified_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_environment_upgrade_lines", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_lines_oe_environment_upgrades_upgrad~",
                        column: x => x.upgrade_id,
                        principalTable: "oe_environment_upgrades",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_lines_oe_project_environments_enviro~",
                        column: x => x.environment_id,
                        principalTable: "oe_project_environments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_lines_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_lines_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_lines_users_assignee_user_id",
                        column: x => x.assignee_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_environment_upgrade_lines_users_checked_by_user_id",
                        column: x => x.checked_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_pipelines",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    name_is_custom = table.Column<bool>(type: "boolean", nullable: false),
                    requested_app_ids_json = table.Column<string>(type: "text", nullable: true),
                    github_release_repository_id = table.Column<int>(type: "integer", nullable: true),
                    branch = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    preview_check = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    preview_check_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    preview_check_blocked = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    build_on_push = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    build_on_push_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    build_on_push_blocked = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    auto_version = table.Column<bool>(type: "boolean", nullable: false),
                    changed_apps_only = table.Column<bool>(type: "boolean", nullable: false),
                    disabled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_pipelines", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_pipelines_oe_project_repositories_github_release_reposit~",
                        column: x => x.github_release_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_pipelines_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_pipelines_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_pipelines_users_build_on_push_by_user_id",
                        column: x => x.build_on_push_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_pipelines_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_pipelines_users_preview_check_by_user_id",
                        column: x => x.preview_check_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_repository_branch_heads",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_repository_id = table.Column<int>(type: "integer", nullable: false),
                    branch = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    head_sha = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    pushed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    pusher_login = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    forced = table.Column<bool>(type: "boolean", nullable: false),
                    commit_count = table.Column<int>(type: "integer", nullable: false),
                    commits_json = table.Column<string>(type: "jsonb", nullable: false),
                    is_default_branch = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_repository_branch_heads", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_repository_branch_heads_oe_project_repositories_project_~",
                        column: x => x.project_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_repository_branch_heads_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_repository_merged_pull_requests",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_repository_id = table.Column<int>(type: "integer", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    base_branch = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    merge_sha = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    merged_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    author_login = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_repository_merged_pull_requests", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_repository_merged_pull_requests_oe_project_repositories_~",
                        column: x => x.project_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_repository_merged_pull_requests_organizations_organizati~",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_module_objects",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    object_id = table.Column<int>(type: "integer", nullable: true),
                    name = table.Column<string>(type: "text", nullable: false),
                    @namespace = table.Column<string>(name: "namespace", type: "text", nullable: true),
                    version_list = table.Column<string>(type: "text", nullable: true),
                    extends_app_id = table.Column<Guid>(type: "uuid", nullable: true),
                    extends_object_name = table.Column<string>(type: "text", nullable: true),
                    source_table_name = table.Column<string>(type: "text", nullable: true),
                    source_file_id = table.Column<long>(type: "bigint", nullable: true),
                    line_number = table.Column<int>(type: "integer", nullable: false),
                    obsolete_state = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_module_objects", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_module_objects_oe_module_files_source_file_id",
                        column: x => x.source_file_id,
                        principalTable: "oe_module_files",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_module_objects_oe_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "oe_modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_objects_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "workspace_extension_files",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    workspace_extension_folder_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    is_example = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspace_extension_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_workspace_extension_files_workspace_extension_folders_works~",
                        column: x => x.workspace_extension_folder_id,
                        principalTable: "workspace_extension_folders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_builds",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    pipeline_id = table.Column<int>(type: "integer", nullable: true),
                    started_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    release_id = table.Column<int>(type: "integer", nullable: true),
                    branch = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    default_branch = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "manual"),
                    pull_request_number = table.Column<int>(type: "integer", nullable: true),
                    head_sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    head_repository_id = table.Column<int>(type: "integer", nullable: true),
                    check_run_id = table.Column<long>(type: "bigint", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    bc_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    bc_artifact_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    bc_target = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "current"),
                    failure_message = table.Column<string>(type: "text", nullable: true),
                    requested_app_ids_json = table.Column<string>(type: "text", nullable: true),
                    github_release_tag = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    github_release_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    staged_from_repository_id = table.Column<int>(type: "integer", nullable: true),
                    github_release_error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    building_started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_builds", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_builds_oe_pipelines_pipeline_id",
                        column: x => x.pipeline_id,
                        principalTable: "oe_pipelines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_builds_oe_project_repositories_staged_from_repos~",
                        column: x => x.staged_from_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_builds_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_builds_oe_releases_release_id",
                        column: x => x.release_id,
                        principalTable: "oe_releases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_builds_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_builds_users_started_by_user_id",
                        column: x => x.started_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_release_pipelines",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    created_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    name_is_custom = table.Column<bool>(type: "boolean", nullable: false),
                    artifact_source = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    build_pipeline_id = table.Column<int>(type: "integer", nullable: true),
                    github_release_repository_id = table.Column<int>(type: "integer", nullable: true),
                    project_environment_id = table.Column<int>(type: "integer", nullable: false),
                    deployment_schedule = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    schema_sync_mode = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    prepare_release_on_new_build = table.Column<bool>(type: "boolean", nullable: false),
                    deploy_without_approval = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    deploy_without_approval_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    restrict_branch = table.Column<bool>(type: "boolean", nullable: false),
                    allowed_branch = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    disabled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    archived_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_release_pipelines", x => x.id);
                    table.CheckConstraint("ck_oe_release_pipelines_archived_is_disabled", "archived_at IS NULL OR disabled_at IS NOT NULL");
                    table.ForeignKey(
                        name: "FK_oe_release_pipelines_oe_pipelines_build_pipeline_id",
                        column: x => x.build_pipeline_id,
                        principalTable: "oe_pipelines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_oe_release_pipelines_oe_project_environments_project_enviro~",
                        column: x => x.project_environment_id,
                        principalTable: "oe_project_environments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_oe_release_pipelines_oe_project_repositories_github_release~",
                        column: x => x.github_release_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_release_pipelines_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_release_pipelines_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_release_pipelines_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_release_pipelines_users_deploy_without_approval_by_user_~",
                        column: x => x.deploy_without_approval_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_module_symbols",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<long>(type: "bigint", nullable: false),
                    object_id = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    signature = table.Column<string>(type: "text", nullable: true),
                    return_type = table.Column<string>(type: "text", nullable: true),
                    doc = table.Column<string>(type: "text", nullable: true),
                    field_id = table.Column<int>(type: "integer", nullable: true),
                    line_number = table.Column<int>(type: "integer", nullable: false),
                    column_start = table.Column<int>(type: "integer", nullable: false),
                    column_end = table.Column<int>(type: "integer", nullable: false),
                    end_line = table.Column<int>(type: "integer", nullable: true),
                    end_column = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_module_symbols", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_module_symbols_oe_module_objects_object_id",
                        column: x => x.object_id,
                        principalTable: "oe_module_objects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_symbols_oe_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "oe_modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_symbols_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_module_variables",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<long>(type: "bigint", nullable: false),
                    object_id = table.Column<long>(type: "bigint", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    type_keyword = table.Column<string>(type: "text", nullable: true),
                    type_name = table.Column<string>(type: "text", nullable: false),
                    target_app_id = table.Column<Guid>(type: "uuid", nullable: true),
                    target_object_kind = table.Column<string>(type: "text", nullable: true),
                    target_object_id = table.Column<int>(type: "integer", nullable: true),
                    target_object_name = table.Column<string>(type: "text", nullable: true),
                    line_number = table.Column<int>(type: "integer", nullable: false),
                    column_start = table.Column<int>(type: "integer", nullable: false),
                    column_end = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_module_variables", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_module_variables_oe_module_objects_object_id",
                        column: x => x.object_id,
                        principalTable: "oe_module_objects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_variables_oe_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "oe_modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_variables_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_build_artifacts",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_build_id = table.Column<int>(type: "integer", nullable: false),
                    file_name = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    app_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: true),
                    app_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    app_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    runtime_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    content = table.Column<byte[]>(type: "bytea", nullable: false),
                    carried_from_build_id = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_build_artifacts", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_build_artifacts_oe_project_builds_project_build_~",
                        column: x => x.project_build_id,
                        principalTable: "oe_project_builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_build_artifacts_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_build_commits",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_build_id = table.Column<int>(type: "integer", nullable: false),
                    project_repository_id = table.Column<int>(type: "integer", nullable: true),
                    short_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    message = table.Column<string>(type: "text", nullable: false),
                    author = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    author_email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    committed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ordering = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_build_commits", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_build_commits_oe_project_builds_project_build_id",
                        column: x => x.project_build_id,
                        principalTable: "oe_project_builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_build_commits_oe_project_repositories_project_re~",
                        column: x => x.project_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_build_commits_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_build_diagnostics",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_build_id = table.Column<int>(type: "integer", nullable: false),
                    project_repository_id = table.Column<int>(type: "integer", nullable: true),
                    path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    line = table.Column<int>(type: "integer", nullable: false),
                    column = table.Column<int>(type: "integer", nullable: false),
                    severity = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    message = table.Column<string>(type: "text", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_build_diagnostics", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_build_diagnostics_oe_project_builds_project_buil~",
                        column: x => x.project_build_id,
                        principalTable: "oe_project_builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_build_diagnostics_oe_project_repositories_projec~",
                        column: x => x.project_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_build_diagnostics_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_build_logs",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_build_id = table.Column<int>(type: "integer", nullable: false),
                    project_repository_id = table.Column<int>(type: "integer", nullable: true),
                    section = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_build_logs", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_build_logs_oe_project_builds_project_build_id",
                        column: x => x.project_build_id,
                        principalTable: "oe_project_builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_build_logs_oe_project_repositories_project_repos~",
                        column: x => x.project_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_build_logs_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_build_repo_commits",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_build_id = table.Column<int>(type: "integer", nullable: false),
                    project_repository_id = table.Column<int>(type: "integer", nullable: true),
                    repo_url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    repo_display_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    commit_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    committed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_build_repo_commits", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_build_repo_commits_oe_project_builds_project_bui~",
                        column: x => x.project_build_id,
                        principalTable: "oe_project_builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_build_repo_commits_oe_project_repositories_proje~",
                        column: x => x.project_repository_id,
                        principalTable: "oe_project_repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_build_repo_commits_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_deliveries",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<int>(type: "integer", nullable: false),
                    release_pipeline_id = table.Column<int>(type: "integer", nullable: false),
                    project_build_id = table.Column<int>(type: "integer", nullable: false),
                    triggered_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    environment_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    deployment_schedule = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    scheduled_by_delivery_window = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    schema_sync_mode = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    scheduled_for = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    scheduled_outside_window = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    claimed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    install_started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    cancelled_by_user_id = table.Column<int>(type: "integer", nullable: true),
                    dismiss_reason = table.Column<string>(type: "text", nullable: true),
                    deployed_without_approval = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    started_by_agent = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    replaced_by_project_build_id = table.Column<int>(type: "integer", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    failure_message = table.Column<string>(type: "text", nullable: true),
                    diagnostics_log = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_deliveries", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_deliveries_oe_project_builds_project_build_id",
                        column: x => x.project_build_id,
                        principalTable: "oe_project_builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_oe_project_deliveries_oe_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "oe_projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_deliveries_oe_release_pipelines_release_pipeline~",
                        column: x => x.release_pipeline_id,
                        principalTable: "oe_release_pipelines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_deliveries_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_deliveries_users_cancelled_by_user_id",
                        column: x => x.cancelled_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_project_deliveries_users_triggered_by_user_id",
                        column: x => x.triggered_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oe_module_system_references",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<long>(type: "bigint", nullable: false),
                    source_object_id = table.Column<long>(type: "bigint", nullable: false),
                    target_app_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_object_kind = table.Column<string>(type: "text", nullable: false),
                    target_object_id = table.Column<int>(type: "integer", nullable: true),
                    target_object_name = table.Column<string>(type: "text", nullable: false),
                    system_method_name = table.Column<string>(type: "text", nullable: false),
                    reference_kind = table.Column<string>(type: "text", nullable: false),
                    line_number = table.Column<int>(type: "integer", nullable: true),
                    column_number = table.Column<int>(type: "integer", nullable: true),
                    source_symbol_id = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_module_system_references", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_module_system_references_oe_module_objects_source_object~",
                        column: x => x.source_object_id,
                        principalTable: "oe_module_objects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_system_references_oe_module_symbols_source_symbol~",
                        column: x => x.source_symbol_id,
                        principalTable: "oe_module_symbols",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_module_system_references_oe_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "oe_modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_system_references_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_module_translations",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<long>(type: "bigint", nullable: false),
                    language_code = table.Column<string>(type: "text", nullable: false),
                    trans_unit_id = table.Column<string>(type: "text", nullable: false),
                    source_text = table.Column<string>(type: "text", nullable: false),
                    target_text = table.Column<string>(type: "text", nullable: false),
                    target_state = table.Column<string>(type: "text", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    object_kind = table.Column<string>(type: "text", nullable: true),
                    object_name = table.Column<string>(type: "text", nullable: true),
                    sub_kind = table.Column<string>(type: "text", nullable: true),
                    sub_name = table.Column<string>(type: "text", nullable: true),
                    property_name = table.Column<string>(type: "text", nullable: true),
                    developer_note = table.Column<string>(type: "text", nullable: true),
                    symbol_id = table.Column<long>(type: "bigint", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_module_translations", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_module_translations_oe_module_symbols_symbol_id",
                        column: x => x.symbol_id,
                        principalTable: "oe_module_symbols",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_module_translations_oe_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "oe_modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_translations_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_module_references",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    module_id = table.Column<long>(type: "bigint", nullable: false),
                    source_object_id = table.Column<long>(type: "bigint", nullable: false),
                    target_app_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_object_kind = table.Column<string>(type: "text", nullable: false),
                    target_object_id = table.Column<int>(type: "integer", nullable: true),
                    target_object_name = table.Column<string>(type: "text", nullable: false),
                    reference_kind = table.Column<string>(type: "text", nullable: false),
                    line_number = table.Column<int>(type: "integer", nullable: true),
                    column_number = table.Column<int>(type: "integer", nullable: true),
                    target_member_name = table.Column<string>(type: "text", nullable: true),
                    target_member_kind = table.Column<string>(type: "text", nullable: true),
                    target_symbol_id = table.Column<long>(type: "bigint", nullable: true),
                    target_variable_id = table.Column<long>(type: "bigint", nullable: true),
                    source_symbol_id = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_module_references", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_module_references_oe_module_objects_source_object_id",
                        column: x => x.source_object_id,
                        principalTable: "oe_module_objects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_references_oe_module_symbols_source_symbol_id",
                        column: x => x.source_symbol_id,
                        principalTable: "oe_module_symbols",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_module_references_oe_module_symbols_target_symbol_id",
                        column: x => x.target_symbol_id,
                        principalTable: "oe_module_symbols",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_module_references_oe_module_variables_target_variable_id",
                        column: x => x.target_variable_id,
                        principalTable: "oe_module_variables",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_oe_module_references_oe_modules_module_id",
                        column: x => x.module_id,
                        principalTable: "oe_modules",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_module_references_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oe_project_delivery_results",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    organization_id = table.Column<int>(type: "integer", nullable: false),
                    project_delivery_id = table.Column<int>(type: "integer", nullable: false),
                    ordering = table.Column<int>(type: "integer", nullable: false),
                    app_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    app_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    app_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    previous_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    operation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    message = table.Column<string>(type: "text", nullable: true),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oe_project_delivery_results", x => x.id);
                    table.ForeignKey(
                        name: "FK_oe_project_delivery_results_oe_project_deliveries_project_d~",
                        column: x => x.project_delivery_id,
                        principalTable: "oe_project_deliveries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_oe_project_delivery_results_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_app_log_entries_level_id",
                table: "app_log_entries",
                columns: new[] { "level", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_app_log_entries_timestamp",
                table: "app_log_entries",
                column: "timestamp");

            migrationBuilder.CreateIndex(
                name: "IX_app_log_entries_worker_id",
                table: "app_log_entries",
                columns: new[] { "worker", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_application_versions_organization_id_key",
                table: "application_versions",
                columns: new[] { "organization_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_audit_log_changed_by_user_id",
                table: "audit_log",
                column: "changed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_audit_log_entity_timestamp",
                table: "audit_log",
                columns: new[] { "entity_type", "entity_id", "timestamp" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_log_org_timestamp",
                table: "audit_log",
                columns: new[] { "organization_id", "timestamp" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_log_timestamp",
                table: "audit_log",
                column: "timestamp");

            migrationBuilder.CreateIndex(
                name: "IX_backups_created_at",
                table: "backups",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_backups_created_by_user_id",
                table: "backups",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_backups_file_name",
                table: "backups",
                column: "file_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_bcquality_article_samples_file",
                table: "bcquality_article_samples",
                columns: new[] { "article_id", "file_name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bcquality_articles_domain",
                table: "bcquality_articles",
                column: "domain");

            migrationBuilder.CreateIndex(
                name: "ix_bcquality_articles_search",
                table: "bcquality_articles",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ux_bcquality_articles_key",
                table: "bcquality_articles",
                column: "article_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_customer_modules_organization_id_app_id",
                table: "customer_modules",
                columns: new[] { "organization_id", "app_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_customer_modules_organization_id_name",
                table: "customer_modules",
                columns: new[] { "organization_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_email_outbox_status_created",
                table: "email_outbox",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_email_outbox_status_next_attempt",
                table: "email_outbox",
                columns: new[] { "status", "next_attempt_at" });

            migrationBuilder.CreateIndex(
                name: "ix_email_outbox_status_sent",
                table: "email_outbox",
                columns: new[] { "status", "sent_at" });

            migrationBuilder.CreateIndex(
                name: "ux_github_repository_candidates_org_full_name",
                table: "github_repository_candidates",
                columns: new[] { "organization_id", "full_name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_github_repository_checks_org_repo",
                table: "github_repository_checks",
                columns: new[] { "organization_id", "repository" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_github_repository_drift_environment_id",
                table: "github_repository_drift",
                column: "environment_id");

            migrationBuilder.CreateIndex(
                name: "IX_github_repository_drift_release_id",
                table: "github_repository_drift",
                column: "release_id");

            migrationBuilder.CreateIndex(
                name: "ux_github_repository_drift_org_repo_path_field",
                table: "github_repository_drift",
                columns: new[] { "organization_id", "repository", "path", "field" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_github_repository_file_checks_org_repo",
                table: "github_repository_file_checks",
                columns: new[] { "organization_id", "repository" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_github_repository_standard_files_organization_id_ordering",
                table: "github_repository_standard_files",
                columns: new[] { "organization_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_github_repository_standard_files_organization_id_path",
                table: "github_repository_standard_files",
                columns: new[] { "organization_id", "path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_github_update_pull_requests_org_repo_number",
                table: "github_update_pull_requests",
                columns: new[] { "organization_id", "repository", "pull_request_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_invites_invited_by_user_id",
                table: "invites",
                column: "invited_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_invites_organization_id_email",
                table: "invites",
                columns: new[] { "organization_id", "email" });

            migrationBuilder.CreateIndex(
                name: "IX_invites_token_hash",
                table: "invites",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_login_attempts_email_timestamp",
                table: "login_attempts",
                columns: new[] { "email", "timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_login_attempts_ip_timestamp",
                table: "login_attempts",
                columns: new[] { "ip", "timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_login_attempts_timestamp",
                table: "login_attempts",
                column: "timestamp");

            migrationBuilder.CreateIndex(
                name: "IX_module_dependencies_module_id",
                table: "module_dependencies",
                column: "module_id");

            migrationBuilder.CreateIndex(
                name: "IX_module_dependencies_organization_id_module_id_ordering",
                table: "module_dependencies",
                columns: new[] { "organization_id", "module_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_module_extension_files_module_extension_folder_id_ordering",
                table: "module_extension_files",
                columns: new[] { "module_extension_folder_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_module_extension_files_module_extension_folder_id_path",
                table: "module_extension_files",
                columns: new[] { "module_extension_folder_id", "path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_module_extension_folders_module_id_parent_folder_id_ordering",
                table: "module_extension_folders",
                columns: new[] { "module_id", "parent_folder_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "ix_module_extension_folders_sibling_unique",
                table: "module_extension_folders",
                columns: new[] { "parent_folder_id", "path" },
                unique: true,
                filter: "parent_folder_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_module_extension_folders_root_unique",
                table: "module_extension_folders",
                columns: new[] { "module_id", "path" },
                unique: true,
                filter: "parent_folder_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_modules_organization_id_key",
                table: "modules",
                columns: new[] { "organization_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_notification_digest_items_created_at",
                table: "notification_digest_items",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_notification_digest_items_organization_id",
                table: "notification_digest_items",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_notification_digest_items_project_id",
                table: "notification_digest_items",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_notification_digest_items_subject",
                table: "notification_digest_items",
                column: "subject",
                filter: "subject IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_notification_digest_items_user_id_delivery_created_at",
                table: "notification_digest_items",
                columns: new[] { "user_id", "delivery", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_oauth_applications_client_id",
                table: "oauth_applications",
                column: "client_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oauth_authorizations_application_id_status_subject_type",
                table: "oauth_authorizations",
                columns: new[] { "application_id", "status", "subject", "type" });

            migrationBuilder.CreateIndex(
                name: "IX_oauth_consents_organization_id",
                table: "oauth_consents",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oauth_consents_user_id_client_id_organization_id",
                table: "oauth_consents",
                columns: new[] { "user_id", "client_id", "organization_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oauth_scopes_name",
                table: "oauth_scopes",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oauth_tokens_application_id_status_subject_type",
                table: "oauth_tokens",
                columns: new[] { "application_id", "status", "subject", "type" });

            migrationBuilder.CreateIndex(
                name: "IX_oauth_tokens_authorization_id",
                table: "oauth_tokens",
                column: "authorization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oauth_tokens_reference_id",
                table: "oauth_tokens",
                column: "reference_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_oauth_tokens_subject",
                table: "oauth_tokens",
                column: "subject");

            migrationBuilder.CreateIndex(
                name: "ix_oe_artifact_versions_org_country_version",
                table: "oe_artifact_versions",
                columns: new[] { "organization_id", "country", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_apps_app_id",
                table: "oe_environment_apps",
                column: "app_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_apps_environment_id_app_id",
                table: "oe_environment_apps",
                columns: new[] { "environment_id", "app_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_apps_organization_id",
                table: "oe_environment_apps",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_env_upgrade_actions_env_requested",
                table: "oe_environment_upgrade_actions",
                columns: new[] { "environment_id", "requested_at" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_env_upgrade_actions_follow",
                table: "oe_environment_upgrade_actions",
                column: "sent_at",
                filter: "kind = 'RunNow' AND status = 'Sent' AND update_result IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_env_upgrade_actions_status_due",
                table: "oe_environment_upgrade_actions",
                columns: new[] { "status", "execute_after" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_env_upgrade_actions_upgrade",
                table: "oe_environment_upgrade_actions",
                column: "upgrade_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrade_actions_cancelled_by_user_id",
                table: "oe_environment_upgrade_actions",
                column: "cancelled_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrade_actions_organization_id",
                table: "oe_environment_upgrade_actions",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrade_actions_project_id",
                table: "oe_environment_upgrade_actions",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrade_actions_requested_by_user_id",
                table: "oe_environment_upgrade_actions",
                column: "requested_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrade_lines_assignee_user_id",
                table: "oe_environment_upgrade_lines",
                column: "assignee_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrade_lines_checked_by_user_id",
                table: "oe_environment_upgrade_lines",
                column: "checked_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_environment_upgrade_lines_environment_id",
                table: "oe_environment_upgrade_lines",
                column: "environment_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrade_lines_organization_id",
                table: "oe_environment_upgrade_lines",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrade_lines_project_id",
                table: "oe_environment_upgrade_lines",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ux_oe_environment_upgrade_lines_env_open",
                table: "oe_environment_upgrade_lines",
                column: "environment_id",
                unique: true,
                filter: "is_open");

            migrationBuilder.CreateIndex(
                name: "ux_oe_environment_upgrade_lines_upgrade_env",
                table: "oe_environment_upgrade_lines",
                columns: new[] { "upgrade_id", "environment_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrades_closed_by_user_id",
                table: "oe_environment_upgrades",
                column: "closed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_environment_upgrades_created_by_user_id",
                table: "oe_environment_upgrades",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_environment_upgrades_org_closed",
                table: "oe_environment_upgrades",
                columns: new[] { "organization_id", "closed_at" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_file_contents_content_trgm",
                table: "oe_file_contents",
                column: "content")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_import_jobs_org_created",
                table: "oe_import_jobs",
                columns: new[] { "organization_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_oe_import_jobs_release_id",
                table: "oe_import_jobs",
                column: "release_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_import_jobs_status",
                table: "oe_import_jobs",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "IX_oe_import_jobs_user_id",
                table: "oe_import_jobs",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_files_content_hash",
                table: "oe_module_files",
                column: "content_hash");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_files_module_path",
                table: "oe_module_files",
                columns: new[] { "module_id", "path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_module_files_organization_id",
                table: "oe_module_files",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_objects_module_kind_name",
                table: "oe_module_objects",
                columns: new[] { "module_id", "kind", "name" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_objects_module_kind_objectid",
                table: "oe_module_objects",
                columns: new[] { "module_id", "kind", "object_id" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_objects_name_trgm",
                table: "oe_module_objects",
                column: "name")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_oe_module_objects_source_file_id",
                table: "oe_module_objects",
                column: "source_file_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_objects_version_list_trgm",
                table: "oe_module_objects",
                column: "version_list")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_references_module_target",
                table: "oe_module_references",
                columns: new[] { "module_id", "target_object_kind", "target_object_id" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_references_module_target_name",
                table: "oe_module_references",
                columns: new[] { "module_id", "target_object_kind", "target_object_name" },
                filter: "\"target_object_id\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_references_source_object",
                table: "oe_module_references",
                column: "source_object_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_references_source_symbol",
                table: "oe_module_references",
                column: "source_symbol_id",
                filter: "\"source_symbol_id\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_references_target_id",
                table: "oe_module_references",
                columns: new[] { "target_app_id", "target_object_kind", "target_object_id" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_references_target_member",
                table: "oe_module_references",
                columns: new[] { "target_app_id", "target_object_kind", "target_object_id", "target_member_name", "target_member_kind" },
                filter: "\"target_member_name\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_references_target_name",
                table: "oe_module_references",
                columns: new[] { "target_app_id", "target_object_kind", "target_object_name" });

            migrationBuilder.CreateIndex(
                name: "IX_oe_module_references_target_symbol_id",
                table: "oe_module_references",
                column: "target_symbol_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_references_target_variable",
                table: "oe_module_references",
                column: "target_variable_id",
                filter: "\"target_variable_id\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_symbols_module_kind_name",
                table: "oe_module_symbols",
                columns: new[] { "module_id", "kind", "name" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_symbols_name_trgm",
                table: "oe_module_symbols",
                column: "name")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_symbols_object_line",
                table: "oe_module_symbols",
                columns: new[] { "object_id", "line_number" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_system_references_module_target",
                table: "oe_module_system_references",
                columns: new[] { "module_id", "target_object_kind", "target_object_id" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_system_references_module_target_name",
                table: "oe_module_system_references",
                columns: new[] { "module_id", "target_object_kind", "target_object_name" },
                filter: "\"target_object_id\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_system_references_source_object",
                table: "oe_module_system_references",
                column: "source_object_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_system_references_source_symbol",
                table: "oe_module_system_references",
                column: "source_symbol_id",
                filter: "\"source_symbol_id\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_translations_module_lang",
                table: "oe_module_translations",
                columns: new[] { "module_id", "language_code" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_translations_org_obj",
                table: "oe_module_translations",
                columns: new[] { "organization_id", "object_kind", "object_name" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_translations_symbol",
                table: "oe_module_translations",
                column: "symbol_id");

            migrationBuilder.CreateIndex(
                name: "ux_oe_module_translations_module_lang_unit",
                table: "oe_module_translations",
                columns: new[] { "module_id", "language_code", "trans_unit_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_variables_module_target",
                table: "oe_module_variables",
                columns: new[] { "module_id", "target_object_kind", "target_object_id" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_variables_object_name",
                table: "oe_module_variables",
                columns: new[] { "object_id", "name" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_variables_target_id",
                table: "oe_module_variables",
                columns: new[] { "target_app_id", "target_object_kind", "target_object_id" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_module_variables_target_name",
                table: "oe_module_variables",
                columns: new[] { "target_app_id", "target_object_kind", "target_object_name" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_modules_appid",
                table: "oe_modules",
                column: "app_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_modules_organization_id",
                table: "oe_modules",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_modules_release_appid_version",
                table: "oe_modules",
                columns: new[] { "release_id", "app_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_oe_modules_symbol_reference_content_hash",
                table: "oe_modules",
                column: "symbol_reference_content_hash",
                filter: "\"symbol_reference_content_hash\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_oe_pipelines_build_on_push_by_user_id",
                table: "oe_pipelines",
                column: "build_on_push_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_pipelines_created_by_user_id",
                table: "oe_pipelines",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_pipelines_github_release_repository_id",
                table: "oe_pipelines",
                column: "github_release_repository_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_pipelines_organization_id",
                table: "oe_pipelines",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_pipelines_preview_check_by_user_id",
                table: "oe_pipelines",
                column: "preview_check_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_pipelines_project",
                table: "oe_pipelines",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_artifacts_app_id",
                table: "oe_project_build_artifacts",
                column: "app_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_artifacts_build",
                table: "oe_project_build_artifacts",
                column: "project_build_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_artifacts_organization_id",
                table: "oe_project_build_artifacts",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_commits_build",
                table: "oe_project_build_commits",
                column: "project_build_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_commits_organization_id",
                table: "oe_project_build_commits",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_commits_project_repository_id",
                table: "oe_project_build_commits",
                column: "project_repository_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_diagnostics_build_ordering",
                table: "oe_project_build_diagnostics",
                columns: new[] { "project_build_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_diagnostics_organization_id",
                table: "oe_project_build_diagnostics",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_diagnostics_project_repository_id",
                table: "oe_project_build_diagnostics",
                column: "project_repository_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_logs_build",
                table: "oe_project_build_logs",
                column: "project_build_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_logs_organization_id",
                table: "oe_project_build_logs",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_logs_project_repository_id",
                table: "oe_project_build_logs",
                column: "project_repository_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_repo_commits_build",
                table: "oe_project_build_repo_commits",
                column: "project_build_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_repo_commits_organization_id",
                table: "oe_project_build_repo_commits",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_repo_commits_project_repository_id",
                table: "oe_project_build_repo_commits",
                column: "project_repository_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_build_results_organization_id",
                table: "oe_project_build_results",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_build_results_release",
                table: "oe_project_build_results",
                column: "release_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_builds_organization_id",
                table: "oe_project_builds",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_builds_pipeline_started",
                table: "oe_project_builds",
                columns: new[] { "pipeline_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_builds_project_started",
                table: "oe_project_builds",
                columns: new[] { "project_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_builds_release",
                table: "oe_project_builds",
                column: "release_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_builds_staged_from_repository",
                table: "oe_project_builds",
                column: "staged_from_repository_id",
                filter: "staged_from_repository_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_builds_started_by_user_id",
                table: "oe_project_builds",
                column: "started_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_contacts_organization_id",
                table: "oe_project_contacts",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_contacts_project_id",
                table: "oe_project_contacts",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_deliveries_cancelled_by_user_id",
                table: "oe_project_deliveries",
                column: "cancelled_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_deliveries_organization_id",
                table: "oe_project_deliveries",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_deliveries_pipeline_created",
                table: "oe_project_deliveries",
                columns: new[] { "release_pipeline_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_deliveries_project_build_id",
                table: "oe_project_deliveries",
                column: "project_build_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_deliveries_project_id",
                table: "oe_project_deliveries",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_deliveries_status_scheduled",
                table: "oe_project_deliveries",
                columns: new[] { "status", "scheduled_for" });

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_deliveries_triggered_by_user_id",
                table: "oe_project_deliveries",
                column: "triggered_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_delivery_results_delivery_order",
                table: "oe_project_delivery_results",
                columns: new[] { "project_delivery_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_delivery_results_organization_id",
                table: "oe_project_delivery_results",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_environments_organization_id",
                table: "oe_project_environments",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_environments_project_name",
                table: "oe_project_environments",
                columns: new[] { "project_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_followers_organization_id",
                table: "oe_project_followers",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_followers_project_id_user_id",
                table: "oe_project_followers",
                columns: new[] { "project_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_followers_user_id",
                table: "oe_project_followers",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_integrations_organization_id",
                table: "oe_project_integrations",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_integrations_project_id",
                table: "oe_project_integrations",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_modules_module_id",
                table: "oe_project_modules",
                column: "module_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_modules_organization_id",
                table: "oe_project_modules",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_modules_project_id_module_id",
                table: "oe_project_modules",
                columns: new[] { "project_id", "module_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_people_organization_id",
                table: "oe_project_people",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_people_project_id_user_id",
                table: "oe_project_people",
                columns: new[] { "project_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_people_user_id",
                table: "oe_project_people",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_repositories_access_confirmed_by_user",
                table: "oe_project_repositories",
                column: "access_confirmed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_repositories_added_by_user",
                table: "oe_project_repositories",
                column: "added_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_repositories_organization_id",
                table: "oe_project_repositories",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_repositories_project",
                table: "oe_project_repositories",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_symbols_organization_id",
                table: "oe_project_symbols",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_project_symbols_project_file",
                table: "oe_project_symbols",
                columns: new[] { "project_id", "file_name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_teams_organization_id",
                table: "oe_project_teams",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_teams_project_id_team_id",
                table: "oe_project_teams",
                columns: new[] { "project_id", "team_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_project_teams_team_id",
                table: "oe_project_teams",
                column: "team_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_projects_auto_update_pull_requests_by_user_id",
                table: "oe_projects",
                column: "auto_update_pull_requests_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_projects_created_by_user_id",
                table: "oe_projects",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_projects_organization_id",
                table: "oe_projects",
                column: "organization_id");

            // Before the slug index, as on databases upgraded through the old
            // migrations: PostgreSQL checks unique indexes in creation order, and
            // a same-name race must report the name clash, not the slug (#702).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ix_oe_projects_org_name_active ON oe_projects " +
                "(organization_id, lower((name)::text)) WHERE deleted_at IS NULL;");

            migrationBuilder.CreateIndex(
                name: "ix_oe_projects_organization_id_slug",
                table: "oe_projects",
                columns: new[] { "organization_id", "slug" },
                unique: true,
                filter: "deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_release_dependencies_dependency_release",
                table: "oe_release_dependencies",
                column: "dependency_release_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_release_dependencies_organization_id",
                table: "oe_release_dependencies",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_release_dependencies_release_dependency",
                table: "oe_release_dependencies",
                columns: new[] { "release_id", "dependency_release_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_oe_release_pipelines_build_pipeline",
                table: "oe_release_pipelines",
                column: "build_pipeline_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_release_pipelines_created_by_user_id",
                table: "oe_release_pipelines",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_release_pipelines_deploy_without_approval_by_user_id",
                table: "oe_release_pipelines",
                column: "deploy_without_approval_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_release_pipelines_environment",
                table: "oe_release_pipelines",
                column: "project_environment_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_release_pipelines_github_release_repository_id",
                table: "oe_release_pipelines",
                column: "github_release_repository_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_release_pipelines_organization_id",
                table: "oe_release_pipelines",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_release_pipelines_project",
                table: "oe_release_pipelines",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_releases_application_version_id",
                table: "oe_releases",
                column: "application_version_id");

            migrationBuilder.CreateIndex(
                name: "ix_oe_releases_org_dedup_key_active",
                table: "oe_releases",
                columns: new[] { "organization_id", "dedup_key" },
                unique: true,
                filter: "deleted_at IS NULL AND dedup_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oe_releases_parent",
                table: "oe_releases",
                column: "parent_release_id");

            migrationBuilder.CreateIndex(
                name: "IX_oe_repository_branch_heads_organization_id",
                table: "oe_repository_branch_heads",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ux_oe_repository_branch_heads_repo_branch",
                table: "oe_repository_branch_heads",
                columns: new[] { "project_repository_id", "branch" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oe_repository_merged_pull_requests_organization_id",
                table: "oe_repository_merged_pull_requests",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ux_oe_repository_merged_pull_requests_repo_number",
                table: "oe_repository_merged_pull_requests",
                columns: new[] { "project_repository_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_organization_activity_days_day",
                table: "organization_activity_days",
                column: "day");

            migrationBuilder.CreateIndex(
                name: "IX_organization_assets_organization_id_kind",
                table: "organization_assets",
                columns: new[] { "organization_id", "kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_organization_email_domains_domain",
                table: "organization_email_domains",
                column: "domain",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_organization_email_domains_organization_id",
                table: "organization_email_domains",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_organization_files_organization_id_ordering",
                table: "organization_files",
                columns: new[] { "organization_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_organization_files_organization_id_path",
                table: "organization_files",
                columns: new[] { "organization_id", "path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_organization_settings_organization_id",
                table: "organization_settings",
                column: "organization_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_organizations_slug",
                table: "organizations",
                column: "slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_organizations_is_system_singleton",
                table: "organizations",
                column: "is_system",
                unique: true,
                filter: "is_system = true");

            migrationBuilder.CreateIndex(
                name: "IX_password_reset_tokens_token_hash",
                table: "password_reset_tokens",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_password_reset_tokens_user_id",
                table: "password_reset_tokens",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_pending_signups_email",
                table: "pending_signups",
                column: "email");

            migrationBuilder.CreateIndex(
                name: "IX_pending_signups_link_token_hash",
                table: "pending_signups",
                column: "link_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_pending_signups_email_active",
                table: "pending_signups",
                column: "email",
                unique: true,
                filter: "verified_at IS NULL AND completed_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_per_tenant_backups_created_by_user_id",
                table: "per_tenant_backups",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_per_tenant_backups_org_created",
                table: "per_tenant_backups",
                columns: new[] { "organization_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_personal_access_tokens_organization_id_revoked_at",
                table: "personal_access_tokens",
                columns: new[] { "organization_id", "revoked_at" });

            migrationBuilder.CreateIndex(
                name: "IX_personal_access_tokens_token_hash",
                table: "personal_access_tokens",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_personal_access_tokens_user_id_revoked_at",
                table: "personal_access_tokens",
                columns: new[] { "user_id", "revoked_at" });

            migrationBuilder.CreateIndex(
                name: "IX_recipe_downloads_downloaded_by_user_id",
                table: "recipe_downloads",
                column: "downloaded_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_downloads_organization_id_recipe_id_downloaded_at",
                table: "recipe_downloads",
                columns: new[] { "organization_id", "recipe_id", "downloaded_at" });

            migrationBuilder.CreateIndex(
                name: "IX_recipe_downloads_project_id",
                table: "recipe_downloads",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_downloads_recipe_id",
                table: "recipe_downloads",
                column: "recipe_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_files_organization_id_recipe_id_ordering",
                table: "recipe_files",
                columns: new[] { "organization_id", "recipe_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_recipe_files_recipe_id",
                table: "recipe_files",
                column: "recipe_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_suggestion_files_organization_id_recipe_suggestion_i~",
                table: "recipe_suggestion_files",
                columns: new[] { "organization_id", "recipe_suggestion_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_recipe_suggestion_files_recipe_suggestion_id",
                table: "recipe_suggestion_files",
                column: "recipe_suggestion_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_suggestions_approved_recipe_id",
                table: "recipe_suggestions",
                column: "approved_recipe_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_suggestions_decided_by_user_id",
                table: "recipe_suggestions",
                column: "decided_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_suggestions_minimum_application_version_id",
                table: "recipe_suggestions",
                column: "minimum_application_version_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_suggestions_organization_id_decision",
                table: "recipe_suggestions",
                columns: new[] { "organization_id", "decision" });

            migrationBuilder.CreateIndex(
                name: "IX_recipe_suggestions_suggested_by_user_id",
                table: "recipe_suggestions",
                column: "suggested_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipes_minimum_application_version_id",
                table: "recipes",
                column: "minimum_application_version_id");

            migrationBuilder.CreateIndex(
                name: "IX_recipes_organization_id_title",
                table: "recipes",
                columns: new[] { "organization_id", "title" },
                unique: true,
                filter: "deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_recipes_organization_id_type",
                table: "recipes",
                columns: new[] { "organization_id", "type" });

            migrationBuilder.CreateIndex(
                name: "IX_repository_migrations_created_by_user_id",
                table: "repository_migrations",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_repository_migrations_organization_id_created_at",
                table: "repository_migrations",
                columns: new[] { "organization_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_repository_migrations_project_id",
                table: "repository_migrations",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_runtime_template_default_modules_module_id",
                table: "runtime_template_default_modules",
                column: "module_id");

            migrationBuilder.CreateIndex(
                name: "IX_runtime_template_default_modules_organization_id_runtime_te~",
                table: "runtime_template_default_modules",
                columns: new[] { "organization_id", "runtime_template_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_runtime_template_default_modules_runtime_template_id_module~",
                table: "runtime_template_default_modules",
                columns: new[] { "runtime_template_id", "module_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_runtime_template_included_files_organization_file_id",
                table: "runtime_template_included_files",
                column: "organization_file_id");

            migrationBuilder.CreateIndex(
                name: "IX_runtime_template_included_files_organization_id_runtime_tem~",
                table: "runtime_template_included_files",
                columns: new[] { "organization_id", "runtime_template_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_runtime_template_included_files_runtime_template_id_organiz~",
                table: "runtime_template_included_files",
                columns: new[] { "runtime_template_id", "organization_file_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_runtime_template_root_folders_organization_id_runtime_templ~",
                table: "runtime_template_root_folders",
                columns: new[] { "organization_id", "runtime_template_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_runtime_template_root_folders_runtime_template_id_path",
                table: "runtime_template_root_folders",
                columns: new[] { "runtime_template_id", "path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_runtime_templates_default_application_version_id",
                table: "runtime_templates",
                column: "default_application_version_id");

            migrationBuilder.CreateIndex(
                name: "IX_runtime_templates_organization_id_key",
                table: "runtime_templates",
                columns: new[] { "organization_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_runtime_templates_organization_id_is_default",
                table: "runtime_templates",
                columns: new[] { "organization_id", "is_default" },
                unique: true,
                filter: "is_default = true AND deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_sealed_link_events_organization_id",
                table: "sealed_link_events",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_sealed_link_events_sealed_link_id_occurred_at",
                table: "sealed_link_events",
                columns: new[] { "sealed_link_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "IX_sealed_links_created_by_user_id",
                table: "sealed_links",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_sealed_links_organization_id_created_by_user_id_created_at",
                table: "sealed_links",
                columns: new[] { "organization_id", "created_by_user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_sealed_links_organization_id_expires_at",
                table: "sealed_links",
                columns: new[] { "organization_id", "expires_at" });

            migrationBuilder.CreateIndex(
                name: "IX_sealed_links_token",
                table: "sealed_links",
                column: "token",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_signup_requests_organization_id_decision",
                table: "signup_requests",
                columns: new[] { "organization_id", "decision" });

            migrationBuilder.CreateIndex(
                name: "IX_signup_requests_user_id",
                table: "signup_requests",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ux_signup_requests_org_email_pending",
                table: "signup_requests",
                columns: new[] { "organization_id", "email" },
                unique: true,
                filter: "decision = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_team_members_organization_id",
                table: "team_members",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_team_members_team_id_user_id",
                table: "team_members",
                columns: new[] { "team_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_team_members_user_id",
                table: "team_members",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_teams_organization_id",
                table: "teams",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_translation_memory_lookup",
                table: "translation_memory",
                columns: new[] { "organization_id", "source_language", "target_language", "source_hash" });

            migrationBuilder.CreateIndex(
                name: "ix_translation_memory_rank",
                table: "translation_memory",
                columns: new[] { "organization_id", "score", "hit_count", "last_seen_at", "id" },
                descending: new[] { false, true, true, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_translation_memory_source_trgm",
                table: "translation_memory",
                column: "source_text")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_translation_memory_target_trgm",
                table: "translation_memory",
                column: "target_text")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ux_translation_memory_pair",
                table: "translation_memory",
                columns: new[] { "organization_id", "source_language", "target_language", "source_hash", "target_hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_translation_memory_sources_file",
                table: "translation_memory_sources",
                columns: new[] { "organization_id", "repository", "path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_translation_memory_votes_organization_id",
                table: "translation_memory_votes",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_translation_memory_votes_user_id",
                table: "translation_memory_votes",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ux_translation_memory_votes_entry_user",
                table: "translation_memory_votes",
                columns: new[] { "entry_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_activity_days_day",
                table: "user_activity_days",
                column: "day");

            migrationBuilder.CreateIndex(
                name: "ix_user_activity_days_user_id",
                table: "user_activity_days",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_external_logins_provider_issuer_subject",
                table: "user_external_logins",
                columns: new[] { "provider", "issuer", "subject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_external_logins_user_id",
                table: "user_external_logins",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_notification_settings_organization_id",
                table: "user_notification_settings",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_notification_settings_user_id_category",
                table: "user_notification_settings",
                columns: new[] { "user_id", "category" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_notifications_created_at",
                table: "user_notifications",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_user_notifications_organization_id",
                table: "user_notifications",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_notifications_project_id",
                table: "user_notifications",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_notifications_subject_unread",
                table: "user_notifications",
                column: "subject",
                filter: "subject IS NOT NULL AND read_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_user_notifications_user_id_created_at",
                table: "user_notifications",
                columns: new[] { "user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_user_notifications_user_id_unread",
                table: "user_notifications",
                column: "user_id",
                filter: "read_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_user_passkeys_credential_id",
                table: "user_passkeys",
                column: "credential_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_passkeys_user_id",
                table: "user_passkeys",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_recovery_codes_user_id",
                table: "user_recovery_codes",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_recovery_codes_user_id_code_hash",
                table: "user_recovery_codes",
                columns: new[] { "user_id", "code_hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_repository_tokens_organization_id",
                table: "user_repository_tokens",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_repository_tokens_user_id_organization_id_provider",
                table: "user_repository_tokens",
                columns: new[] { "user_id", "organization_id", "provider" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_totp_secrets_user_id",
                table: "user_totp_secrets",
                column: "user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_users_email",
                table: "users",
                column: "email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_users_organization_id",
                table: "users",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "IX_well_known_dependencies_organization_id_ordering",
                table: "well_known_dependencies",
                columns: new[] { "organization_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_extension_dependencies_workspace_extension_id_ord~",
                table: "workspace_extension_dependencies",
                columns: new[] { "workspace_extension_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_extension_files_workspace_extension_folder_id_ord~",
                table: "workspace_extension_files",
                columns: new[] { "workspace_extension_folder_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_extension_files_workspace_extension_folder_id_path",
                table: "workspace_extension_files",
                columns: new[] { "workspace_extension_folder_id", "path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_workspace_extension_folders_sibling_unique",
                table: "workspace_extension_folders",
                columns: new[] { "parent_folder_id", "path" },
                unique: true,
                filter: "parent_folder_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_workspace_extension_folders_root_unique",
                table: "workspace_extension_folders",
                columns: new[] { "workspace_extension_id", "path" },
                unique: true,
                filter: "parent_folder_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_workspace_extension_folders_workspace_extension_id_parent_f~",
                table: "workspace_extension_folders",
                columns: new[] { "workspace_extension_id", "parent_folder_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_extensions_organization_id_template_id_ordering",
                table: "workspace_extensions",
                columns: new[] { "organization_id", "template_id", "ordering" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_extensions_template_id_path",
                table: "workspace_extensions",
                columns: new[] { "template_id", "path" },
                unique: true);

            // Objects the EF model cannot express, carried over from the hand-written
            // SQL in the migrations this baseline replaced. A database upgraded through
            // those migrations already has them; a fresh one gets them here.
            // Case-insensitive name uniqueness among live rows: the services report a
            // clash by catching the unique violation these raise.
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ix_oe_pipelines_project_name_active ON oe_pipelines " +
                "(project_id, lower((name)::text)) WHERE deleted_at IS NULL;");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ix_oe_release_pipelines_project_name_active ON oe_release_pipelines " +
                "(project_id, lower((name)::text)) WHERE deleted_at IS NULL AND archived_at IS NULL;");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ix_teams_org_name_lower ON teams (organization_id, lower(name));");
            // Cookbook search.
            migrationBuilder.Sql(
                "CREATE INDEX ix_recipes_search_trgm ON recipes USING gin " +
                "(title gin_trgm_ops, description gin_trgm_ops, keywords gin_trgm_ops);");
            // A template dependency names exactly one of: another extension in the
            // workspace, a module, or a literal app id.
            migrationBuilder.Sql(
                "ALTER TABLE workspace_extension_dependencies " +
                "ADD CONSTRAINT ck_workspace_extension_dependencies_one_ref CHECK ( " +
                "  (CASE WHEN ref_extension_path IS NOT NULL THEN 1 ELSE 0 END) + " +
                "  (CASE WHEN ref_module_key   IS NOT NULL THEN 1 ELSE 0 END) + " +
                "  (CASE WHEN lit_id           IS NOT NULL THEN 1 ELSE 0 END) " +
                "= 1);");

            // The rows the old migrations seeded, as they left them: the singleton
            // system organisation (id 1), the site settings row, and the system
            // organisation's default workspace files and repository standard.
            // Startup and the test fixture both expect them after a migrate.
            migrationBuilder.Sql(""""
                INSERT INTO public.organizations (id, name, slug, is_pending, is_system, created_at, storage_quota_mb, mcp_enabled, disabled_tools, step_up_tools, step_up_window_minutes) VALUES (1, 'Default', 'default', false, true, '2026-05-10 00:00:00+00', NULL, true, '{}', '{}', 15);
                INSERT INTO public.system_settings (id, smtp_host, smtp_port, smtp_user, smtp_password_encrypted, smtp_from, smtp_use_starttls, banner_text, updated_at, backup_schedule_enabled, backup_schedule_time_utc, backup_retention_count, signup_email_domain_allowlist, default_storage_quota_mb, index_size_multiplier, per_tenant_backup_retention_count, offsite_access_key_encrypted, offsite_backup_enabled, offsite_bucket, offsite_endpoint, offsite_force_path_style, offsite_prefix, offsite_region, offsite_retention_days, offsite_secret_key_encrypted, mcp_enabled, release_download_domain_allowlist, offsite_provider, smtp_from_name, disabled_tools, entra_client_id, entra_client_secret_encrypted, github_app_id, github_app_slug, github_client_id, github_client_secret_encrypted, github_private_key_encrypted, github_webhook_secret_encrypted, build_concurrency, log_minimum_level, log_retention_days) VALUES (1, NULL, NULL, NULL, NULL, NULL, NULL, NULL, '2026-05-11 00:00:00+00', true, '02:00:00', 14, NULL, NULL, 0.500, 30, NULL, false, NULL, NULL, false, NULL, NULL, 90, NULL, false, NULL, 's3', NULL, '{}', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 2, 7);
                INSERT INTO public.organization_files (id, organization_id, path, content, mustache_enabled, ordering, updated_at, scope) VALUES (1, 1, '.gitignore', '# AL build output
                *.app
                .alcache/
                .alpackages/
                .altestrunner/
                .snapshots/
                .netpackages/
                rad.json
                *.tmp

                # VS Code
                .vscode/launch.json
                .vscode/.alcache/

                # OS
                Thumbs.db
                ehthumbs.db
                Desktop.ini
                .DS_Store
                ', false, 1000, now(), 'WorkspaceRoot');
                INSERT INTO public.organization_files (id, organization_id, path, content, mustache_enabled, ordering, updated_at, scope) VALUES (2, 1, '.assets/rulesets/Company.ruleset.json', '{
                    "name": "Company default rules",
                    "description": "Baseline ruleset shipped by AL Dev Toolbox. Customise as your team''s standards evolve.",
                    "generalAction": "Default",
                    "includedRuleSets": [],
                    "rules": [
                        { "id": "AA0008", "action": "Warning", "justification": "Function calls should have parentheses." },
                        { "id": "AA0072", "action": "Warning", "justification": "Object names should not exceed 30 characters." },
                        { "id": "AA0074", "action": "Warning", "justification": "TextConst variable names should follow naming conventions." },
                        { "id": "AA0137", "action": "Warning", "justification": "Variables should be used." },
                        { "id": "AA0150", "action": "Warning", "justification": "Internal procedures should be marked as such." },
                        { "id": "AA0228", "action": "Warning", "justification": "Procedures with a Cyclomatic complexity over 8 should be refactored." },
                        { "id": "AS0011", "action": "Warning", "justification": "Each AL object should declare a namespace." }
                    ]
                }
                ', false, 1001, now(), 'WorkspaceRoot');
                INSERT INTO public.organization_files (id, organization_id, path, content, mustache_enabled, ordering, updated_at, scope) VALUES (3, 1, 'README.md', '# {{workspace_name}}

                Generated by AL Dev Toolbox.
                ', true, 1002, now(), 'WorkspaceRoot');
                INSERT INTO public.organization_files (id, organization_id, path, content, mustache_enabled, ordering, updated_at, scope) VALUES (4, 1, 'app.json', '{
                    "id": "{{extension_id}}",
                    "name": "{{extension_name}}",
                    "publisher": "{{publisher}}",
                    "version": "0.0.0.1",
                    "brief": "{{brief}}",
                    "description": "{{description}}",
                    "privacyStatement": "",
                    "EULA": "",
                    "help": "",
                    "url": "{{url}}",
                    "logo": "{{logo_path}}",
                    "dependencies": {{dependencies_array}},
                    "screenshots": [],
                    "platform": "{{platform_version}}",
                    "application": "{{application_version}}",
                    "target": "Cloud",
                    "idRanges": {{id_ranges_array}},
                    "resourceExposurePolicy": {
                        "allowDebugging": true,
                        "allowDownloadingSource": true,
                        "includeSourceInSymbolFile": true
                    },
                    "runtime": "{{runtime}}",
                    "features": [
                        "NoImplicitWith",
                        "TranslationFile"
                    ]
                }', true, 0, now(), 'EveryExtension');
                INSERT INTO public.github_repository_standard_files (id, organization_id, path, content, ordering, updated_at) VALUES (1, 1, '.github/workflows/refresh-test.yml', '# Keeps the test branch up to date with main.
                #
                # Every push to main is merged into test. Nothing on test is thrown away:
                # this is a merge, not a reset. If the merge cannot be done here (conflicts,
                # branch rules on test, or a change to a workflow file, which this workflow is
                # not allowed to push), a pull request into test is opened instead, from the
                # branch refresh-test-from-main, so someone can finish it by hand.
                #
                # Merge that pull request with a merge commit, not a squash. A squash leaves
                # main''s commits out of test''s history, and the next run hits the same
                # conflicts again.
                #
                # For that pull request, the repository (or its organisation) must allow
                # GitHub Actions to create pull requests: Settings -> Actions -> General ->
                # "Allow GitHub Actions to create and approve pull requests". Without it,
                # this run fails and says so, rather than leaving test behind quietly.
                # Pull requests opened by this workflow do not start other workflows, so if
                # test requires status checks from GitHub Actions, push to the branch or
                # close and reopen the pull request to start them.
                #
                # Added by AL Workbench when the repository was created. Edit or delete it
                # freely; AL Workbench does not touch it again.

                name: Refresh test from main

                on:
                  push:
                    branches: [main]
                  workflow_dispatch:

                permissions:
                  contents: write
                  pull-requests: write

                concurrency:
                  group: refresh-test
                  cancel-in-progress: false

                jobs:
                  refresh:
                    runs-on: ubuntu-latest
                    env:
                      SOURCE: main
                      TARGET: test
                      PR_BRANCH: refresh-test-from-main
                      GH_TOKEN: ${{ github.token }}
                      REPO: ${{ github.repository }}
                    steps:
                      - name: Merge main into test
                        run: |
                          set -euo pipefail
                          api() { gh api -H "X-GitHub-Api-Version: 2022-11-28" "$@"; }
                          http() {
                            curl -sS -o response.json -w ''%{http_code}'' \
                              -H "Authorization: Bearer $GH_TOKEN" \
                              -H "Accept: application/vnd.github+json" \
                              -H "X-GitHub-Api-Version: 2022-11-28" "$@"
                          }

                          status=$(http "$GITHUB_API_URL/repos/$REPO/branches/$TARGET")
                          case "$status" in
                            200) ;;
                            404) echo "This repository has no $TARGET branch, so there is nothing to refresh."; exit 0 ;;
                            *) echo "::error::Could not read the $TARGET branch (HTTP $status): $(cat response.json)"; exit 1 ;;
                          esac

                          # A server-side merge: 201 merged, 204 already up to date. A refusal
                          # (409 conflict, 403 or 422 from branch rules or a workflow file)
                          # falls through to the pull request below.
                          status=$(http -X POST "$GITHUB_API_URL/repos/$REPO/merges" \
                            -d "{\"base\":\"$TARGET\",\"head\":\"$SOURCE\",\"commit_message\":\"Merge $SOURCE into $TARGET\"}")
                          case "$status" in
                            201) echo "Merged $SOURCE into $TARGET."; exit 0 ;;
                            204) echo "$TARGET already has everything on $SOURCE."; exit 0 ;;
                            403|409|422) echo "The merge could not be done here (HTTP $status): $(cat response.json)" ;;
                            *) echo "::error::GitHub did not merge $SOURCE into $TARGET (HTTP $status): $(cat response.json)"; exit 1 ;;
                          esac

                          sha=$(api "repos/$REPO/git/ref/heads/$SOURCE" --jq .object.sha)
                          owner="${REPO%%/*}"
                          open_pr() {
                            api "repos/$REPO/pulls?state=open&base=$TARGET&head=$owner:$1" --jq ''.[0].html_url // empty''
                          }

                          existing=$(open_pr "$PR_BRANCH")
                          if [ -n "$existing" ]; then
                            # Fast-forward only: whoever is resolving it keeps their work.
                            if api -X PATCH "repos/$REPO/git/refs/heads/$PR_BRANCH" \
                                -f sha="$sha" -F force=false --silent; then
                              echo "Brought the open pull request up to date: $existing"
                            else
                              echo "::warning::The open pull request $existing does not include $SOURCE at $sha. Merge $SOURCE into $PR_BRANCH by hand, or run this workflow again after that pull request is merged."
                            fi
                            exit 0
                          fi
                          existing=$(open_pr "$SOURCE")
                          if [ -n "$existing" ]; then
                            echo "A pull request from $SOURCE is already open: $existing"
                            exit 0
                          fi

                          # No open pull request, so nobody is working on the branch: start it
                          # again from main. It is a branch of its own so that resolving a
                          # conflict in the browser commits there, not to main.
                          head="$PR_BRANCH"
                          note=""
                          if ! api -X PATCH "repos/$REPO/git/refs/heads/$PR_BRANCH" \
                                -f sha="$sha" -F force=true --silent 2>/dev/null \
                             && ! api -X POST "repos/$REPO/git/refs" \
                                -f ref="refs/heads/$PR_BRANCH" -f sha="$sha" --silent; then
                            echo "::warning::Could not create $PR_BRANCH, so the pull request comes from $SOURCE."
                            head="$SOURCE"
                            note=" If GitHub reports conflicts, resolve them on your own machine, not in the browser: in the browser the resolution would be committed to $SOURCE."
                          fi

                          body="$SOURCE moved on, and the change could not be merged into $TARGET automatically. Merge this pull request with a merge commit (not a squash) to bring $TARGET up to date; the work that is only on $TARGET is kept.$note"
                          if ! url=$(api -X POST "repos/$REPO/pulls" \
                              -f base="$TARGET" -f head="$head" \
                              -f title="Merge $SOURCE into $TARGET" -f body="$body" --jq .html_url); then
                            echo "::error::$TARGET is behind $SOURCE and the pull request could not be opened (see the error above). If it says GitHub Actions may not create pull requests, allow it under Settings -> Actions -> General, or merge $SOURCE into $TARGET by hand."
                            exit 1
                          fi
                          echo "Opened $url"
                ', 0, now());
                SELECT pg_catalog.setval('public.github_repository_standard_files_id_seq', 1, true);
                SELECT pg_catalog.setval('public.organization_files_id_seq', 4, true);
                SELECT pg_catalog.setval('public.organizations_id_seq', 1, true);
                """");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "app_log_entries");

            migrationBuilder.DropTable(
                name: "audit_log");

            migrationBuilder.DropTable(
                name: "backups");

            migrationBuilder.DropTable(
                name: "bcquality_article_samples");

            migrationBuilder.DropTable(
                name: "bcquality_ingest_state");

            migrationBuilder.DropTable(
                name: "email_outbox");

            migrationBuilder.DropTable(
                name: "github_repository_candidates");

            migrationBuilder.DropTable(
                name: "github_repository_checks");

            migrationBuilder.DropTable(
                name: "github_repository_drift");

            migrationBuilder.DropTable(
                name: "github_repository_file_checks");

            migrationBuilder.DropTable(
                name: "github_repository_standard_files");

            migrationBuilder.DropTable(
                name: "github_update_pull_requests");

            migrationBuilder.DropTable(
                name: "invites");

            migrationBuilder.DropTable(
                name: "login_attempts");

            migrationBuilder.DropTable(
                name: "module_dependencies");

            migrationBuilder.DropTable(
                name: "module_extension_files");

            migrationBuilder.DropTable(
                name: "notification_digest_items");

            migrationBuilder.DropTable(
                name: "oauth_consents");

            migrationBuilder.DropTable(
                name: "oauth_scopes");

            migrationBuilder.DropTable(
                name: "oauth_tokens");

            migrationBuilder.DropTable(
                name: "oe_artifact_versions");

            migrationBuilder.DropTable(
                name: "oe_environment_apps");

            migrationBuilder.DropTable(
                name: "oe_environment_upgrade_actions");

            migrationBuilder.DropTable(
                name: "oe_environment_upgrade_lines");

            migrationBuilder.DropTable(
                name: "oe_import_jobs");

            migrationBuilder.DropTable(
                name: "oe_module_references");

            migrationBuilder.DropTable(
                name: "oe_module_system_references");

            migrationBuilder.DropTable(
                name: "oe_module_translations");

            migrationBuilder.DropTable(
                name: "oe_project_build_artifacts");

            migrationBuilder.DropTable(
                name: "oe_project_build_commits");

            migrationBuilder.DropTable(
                name: "oe_project_build_diagnostics");

            migrationBuilder.DropTable(
                name: "oe_project_build_logs");

            migrationBuilder.DropTable(
                name: "oe_project_build_repo_commits");

            migrationBuilder.DropTable(
                name: "oe_project_build_results");

            migrationBuilder.DropTable(
                name: "oe_project_contacts");

            migrationBuilder.DropTable(
                name: "oe_project_delivery_results");

            migrationBuilder.DropTable(
                name: "oe_project_followers");

            migrationBuilder.DropTable(
                name: "oe_project_integrations");

            migrationBuilder.DropTable(
                name: "oe_project_modules");

            migrationBuilder.DropTable(
                name: "oe_project_people");

            migrationBuilder.DropTable(
                name: "oe_project_symbols");

            migrationBuilder.DropTable(
                name: "oe_project_teams");

            migrationBuilder.DropTable(
                name: "oe_release_dependencies");

            migrationBuilder.DropTable(
                name: "oe_repository_branch_heads");

            migrationBuilder.DropTable(
                name: "oe_repository_merged_pull_requests");

            migrationBuilder.DropTable(
                name: "organization_activity_days");

            migrationBuilder.DropTable(
                name: "organization_assets");

            migrationBuilder.DropTable(
                name: "organization_email_domains");

            migrationBuilder.DropTable(
                name: "organization_settings");

            migrationBuilder.DropTable(
                name: "organization_usage_snapshots");

            migrationBuilder.DropTable(
                name: "password_reset_tokens");

            migrationBuilder.DropTable(
                name: "pending_signups");

            migrationBuilder.DropTable(
                name: "per_tenant_backups");

            migrationBuilder.DropTable(
                name: "personal_access_tokens");

            migrationBuilder.DropTable(
                name: "recipe_downloads");

            migrationBuilder.DropTable(
                name: "recipe_files");

            migrationBuilder.DropTable(
                name: "recipe_suggestion_files");

            migrationBuilder.DropTable(
                name: "repository_migrations");

            migrationBuilder.DropTable(
                name: "runtime_template_default_modules");

            migrationBuilder.DropTable(
                name: "runtime_template_included_files");

            migrationBuilder.DropTable(
                name: "runtime_template_root_folders");

            migrationBuilder.DropTable(
                name: "sealed_link_events");

            migrationBuilder.DropTable(
                name: "signup_requests");

            migrationBuilder.DropTable(
                name: "system_settings");

            migrationBuilder.DropTable(
                name: "team_members");

            migrationBuilder.DropTable(
                name: "translation_memory_sources");

            migrationBuilder.DropTable(
                name: "translation_memory_votes");

            migrationBuilder.DropTable(
                name: "user_activity_days");

            migrationBuilder.DropTable(
                name: "user_external_logins");

            migrationBuilder.DropTable(
                name: "user_notification_settings");

            migrationBuilder.DropTable(
                name: "user_notifications");

            migrationBuilder.DropTable(
                name: "user_passkeys");

            migrationBuilder.DropTable(
                name: "user_recovery_codes");

            migrationBuilder.DropTable(
                name: "user_repository_tokens");

            migrationBuilder.DropTable(
                name: "user_totp_secrets");

            migrationBuilder.DropTable(
                name: "well_known_dependencies");

            migrationBuilder.DropTable(
                name: "workspace_extension_dependencies");

            migrationBuilder.DropTable(
                name: "workspace_extension_files");

            migrationBuilder.DropTable(
                name: "bcquality_articles");

            migrationBuilder.DropTable(
                name: "module_extension_folders");

            migrationBuilder.DropTable(
                name: "oauth_authorizations");

            migrationBuilder.DropTable(
                name: "oe_environment_upgrades");

            migrationBuilder.DropTable(
                name: "oe_module_variables");

            migrationBuilder.DropTable(
                name: "oe_module_symbols");

            migrationBuilder.DropTable(
                name: "oe_project_deliveries");

            migrationBuilder.DropTable(
                name: "customer_modules");

            migrationBuilder.DropTable(
                name: "recipe_suggestions");

            migrationBuilder.DropTable(
                name: "organization_files");

            migrationBuilder.DropTable(
                name: "sealed_links");

            migrationBuilder.DropTable(
                name: "teams");

            migrationBuilder.DropTable(
                name: "translation_memory");

            migrationBuilder.DropTable(
                name: "workspace_extension_folders");

            migrationBuilder.DropTable(
                name: "modules");

            migrationBuilder.DropTable(
                name: "oauth_applications");

            migrationBuilder.DropTable(
                name: "oe_module_objects");

            migrationBuilder.DropTable(
                name: "oe_project_builds");

            migrationBuilder.DropTable(
                name: "oe_release_pipelines");

            migrationBuilder.DropTable(
                name: "recipes");

            migrationBuilder.DropTable(
                name: "workspace_extensions");

            migrationBuilder.DropTable(
                name: "oe_module_files");

            migrationBuilder.DropTable(
                name: "oe_pipelines");

            migrationBuilder.DropTable(
                name: "oe_project_environments");

            migrationBuilder.DropTable(
                name: "runtime_templates");

            migrationBuilder.DropTable(
                name: "oe_modules");

            migrationBuilder.DropTable(
                name: "oe_project_repositories");

            migrationBuilder.DropTable(
                name: "oe_file_contents");

            migrationBuilder.DropTable(
                name: "oe_releases");

            migrationBuilder.DropTable(
                name: "oe_projects");

            migrationBuilder.DropTable(
                name: "application_versions");

            migrationBuilder.DropTable(
                name: "users");

            migrationBuilder.DropTable(
                name: "organizations");
        }
    }
}
