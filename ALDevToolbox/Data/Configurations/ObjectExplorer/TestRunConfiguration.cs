using ALDevToolbox.Domain.Entities.ObjectExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations.ObjectExplorer;

internal sealed class TestRunConfiguration : IEntityTypeConfiguration<OeTestRun>
{
    public void Configure(EntityTypeBuilder<OeTestRun> entity)
    {
        entity.ToTable("oe_test_runs");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.TestPipelineId).HasColumnName("test_pipeline_id").IsRequired();
        entity.Property(e => e.ProjectBuildId).HasColumnName("project_build_id");
        entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
        entity.Property(e => e.Trigger).HasColumnName("trigger").HasMaxLength(20).IsRequired();
        entity.Property(e => e.BcTarget).HasColumnName("bc_target").HasMaxLength(30).IsRequired();
        entity.Property(e => e.ArtifactUrl).HasColumnName("artifact_url").HasMaxLength(500);
        entity.Property(e => e.BcVersion).HasColumnName("bc_version").HasMaxLength(50);
        entity.Property(e => e.GatewayId).HasColumnName("gateway_id");
        entity.Property(e => e.GatewayCommandId).HasColumnName("gateway_command_id");
        entity.Property(e => e.StartedByUserId).HasColumnName("started_by_user_id");
        entity.Property(e => e.QueuedAt).HasColumnName("queued_at").IsRequired();
        entity.Property(e => e.SentAt).HasColumnName("sent_at");
        entity.Property(e => e.FinishedAt).HasColumnName("finished_at");
        entity.Property(e => e.Passed).HasColumnName("passed").IsRequired();
        entity.Property(e => e.Failed).HasColumnName("failed").IsRequired();
        entity.Property(e => e.Skipped).HasColumnName("skipped").IsRequired();
        entity.Property(e => e.ResultsCut).HasColumnName("results_cut").IsRequired();
        entity.Property(e => e.FailureMessage).HasColumnName("failure_message").HasMaxLength(4000);
        entity.Property(e => e.Log).HasColumnName("log");

        entity.HasOne(e => e.Organization).WithMany().HasForeignKey(e => e.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        // A test pipeline is archived, not deleted; a hard delete (its solution going) takes its runs.
        entity.HasOne(e => e.TestPipeline).WithMany().HasForeignKey(e => e.TestPipelineId).OnDelete(DeleteBehavior.Cascade);
        // Build retention may delete a build; the run keeps its results without it.
        entity.HasOne(e => e.ProjectBuild).WithMany().HasForeignKey(e => e.ProjectBuildId).OnDelete(DeleteBehavior.SetNull);
        entity.HasOne(e => e.Gateway).WithMany().HasForeignKey(e => e.GatewayId).OnDelete(DeleteBehavior.SetNull);
        entity.HasOne(e => e.GatewayCommand).WithMany().HasForeignKey(e => e.GatewayCommandId).OnDelete(DeleteBehavior.SetNull);
        entity.HasOne(e => e.StartedByUser).WithMany().HasForeignKey(e => e.StartedByUserId).OnDelete(DeleteBehavior.SetNull);

        entity.HasIndex(e => new { e.TestPipelineId, e.QueuedAt });
        entity.HasIndex(e => e.ProjectBuildId);
        entity.HasIndex(e => e.GatewayId);
        entity.HasIndex(e => e.GatewayCommandId);
        entity.HasIndex(e => e.StartedByUserId);
        // What the dispatcher reads every tick: the runs still waiting or out.
        entity.HasIndex(e => e.Status)
            .HasFilter("status IN ('queued', 'running')")
            .HasDatabaseName("ix_oe_test_runs_open");
    }
}

internal sealed class TestRunResultConfiguration : IEntityTypeConfiguration<OeTestRunResult>
{
    public void Configure(EntityTypeBuilder<OeTestRunResult> entity)
    {
        entity.ToTable("oe_test_run_results");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.TestRunId).HasColumnName("test_run_id").IsRequired();
        entity.Property(e => e.CodeunitId).HasColumnName("codeunit_id").IsRequired();
        entity.Property(e => e.CodeunitName).HasColumnName("codeunit_name").HasMaxLength(250);
        entity.Property(e => e.AppId).HasColumnName("app_id").HasMaxLength(36);
        entity.Property(e => e.Method).HasColumnName("method").HasMaxLength(250).IsRequired();
        entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
        entity.Property(e => e.Message).HasColumnName("message").HasMaxLength(4000);
        entity.Property(e => e.DurationMs).HasColumnName("duration_ms").IsRequired();

        entity.HasOne(e => e.Organization).WithMany().HasForeignKey(e => e.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne(e => e.TestRun).WithMany(r => r.Results).HasForeignKey(e => e.TestRunId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(e => e.TestRunId);
    }
}
