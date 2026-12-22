using ALDevToolbox.Domain.Entities.ObjectExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations.ObjectExplorer;

internal sealed class TestPipelineConfiguration : IEntityTypeConfiguration<OeTestPipeline>
{
    public void Configure(EntityTypeBuilder<OeTestPipeline> entity)
    {
        // An archived pipeline stays disabled, as deployment pipelines do (#1466): what
        // starts runs only has to check disabled_at.
        entity.ToTable("oe_test_pipelines", t =>
            t.HasCheckConstraint("ck_oe_test_pipelines_archived_is_disabled", "archived_at IS NULL OR disabled_at IS NOT NULL"));
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.ProjectId).HasColumnName("project_id").IsRequired();
        entity.Property(e => e.BuildPipelineId).HasColumnName("build_pipeline_id").IsRequired();
        entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
        entity.Property(e => e.BcVersion).HasColumnName("bc_version").HasMaxLength(30).IsRequired();
        entity.Property(e => e.RunsWhen).HasColumnName("runs_when").HasMaxLength(30).IsRequired();
        entity.Property(e => e.CreatedByUserId).HasColumnName("created_by_user_id");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.DisabledAt).HasColumnName("disabled_at");
        entity.Property(e => e.ArchivedAt).HasColumnName("archived_at");

        entity.HasOne(e => e.Organization).WithMany().HasForeignKey(e => e.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        // A deleted solution takes its test pipelines with it, like its other pipelines.
        entity.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId).OnDelete(DeleteBehavior.Cascade);
        // Build pipelines are soft-deleted; Restrict keeps a hard delete from orphaning this one.
        entity.HasOne(e => e.BuildPipeline).WithMany().HasForeignKey(e => e.BuildPipelineId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne(e => e.CreatedByUser).WithMany().HasForeignKey(e => e.CreatedByUserId).OnDelete(DeleteBehavior.SetNull);

        entity.HasIndex(e => e.ProjectId);
        entity.HasIndex(e => e.BuildPipelineId);
        entity.HasIndex(e => e.CreatedByUserId);
        // Names are unique among a solution's live pipelines; an archived one frees its name.
        entity.HasIndex(e => new { e.ProjectId, e.Name })
            .IsUnique()
            .HasFilter("archived_at IS NULL")
            .HasDatabaseName("ux_oe_test_pipelines_project_name");
    }
}
