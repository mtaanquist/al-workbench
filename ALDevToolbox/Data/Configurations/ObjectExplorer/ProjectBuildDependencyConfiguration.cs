using ALDevToolbox.Domain.Entities.ObjectExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations.ObjectExplorer;

internal sealed class ProjectBuildDependencyConfiguration : IEntityTypeConfiguration<OeProjectBuildDependency>
{
    public void Configure(EntityTypeBuilder<OeProjectBuildDependency> entity)
    {
        entity.ToTable("oe_project_build_dependencies");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.ProjectBuildId).HasColumnName("project_build_id").IsRequired();
        entity.Property(e => e.AppId).HasColumnName("app_id").HasMaxLength(36).IsRequired();
        entity.Property(e => e.AppName).HasColumnName("app_name").HasMaxLength(250).IsRequired();
        entity.Property(e => e.AppVersion).HasColumnName("app_version").HasMaxLength(50).IsRequired();
        entity.Property(e => e.SourceArtifactId).HasColumnName("source_artifact_id");
        entity.Property(e => e.SourceProjectId).HasColumnName("source_project_id");
        entity.Property(e => e.SourceBuildId).HasColumnName("source_build_id").IsRequired();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

        entity.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);

        // The build relationship is configured from ProjectBuild
        // (HasMany(e => e.Dependencies)); don't redeclare it.

        entity.HasOne(e => e.SourceArtifact)
            .WithMany()
            .HasForeignKey(e => e.SourceArtifactId)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasOne(e => e.SourceProject)
            .WithMany()
            .HasForeignKey(e => e.SourceProjectId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasIndex(e => e.ProjectBuildId).HasDatabaseName("ix_oe_project_build_dependencies_build");
        // Both cover a SET NULL foreign key (deleting a build's artifacts, or a solution),
        // and the second also answers "which solutions use this shared extension".
        entity.HasIndex(e => e.SourceArtifactId).HasDatabaseName("ix_oe_project_build_dependencies_source_artifact");
        entity.HasIndex(e => e.SourceProjectId).HasDatabaseName("ix_oe_project_build_dependencies_source_project");
    }
}
