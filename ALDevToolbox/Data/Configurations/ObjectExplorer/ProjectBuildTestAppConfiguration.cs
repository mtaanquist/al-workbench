using ALDevToolbox.Domain.Entities.ObjectExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations.ObjectExplorer;

internal sealed class ProjectBuildTestAppConfiguration : IEntityTypeConfiguration<OeProjectBuildTestApp>
{
    public void Configure(EntityTypeBuilder<OeProjectBuildTestApp> entity)
    {
        entity.ToTable("oe_project_build_test_apps");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.ProjectBuildId).HasColumnName("project_build_id").IsRequired();
        entity.Property(e => e.FileName).HasColumnName("file_name").HasMaxLength(400).IsRequired();
        entity.Property(e => e.AppId).HasColumnName("app_id").HasMaxLength(36);
        entity.Property(e => e.AppName).HasColumnName("app_name").HasMaxLength(250).IsRequired();
        entity.Property(e => e.AppVersion).HasColumnName("app_version").HasMaxLength(50).IsRequired();
        entity.Property(e => e.SizeBytes).HasColumnName("size_bytes").IsRequired();
        entity.Property(e => e.Content).HasColumnName("content").IsRequired();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

        entity.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);

        // The build relationship is configured from ProjectBuild
        // (HasMany(e => e.TestApps)); don't redeclare it.

        entity.HasIndex(e => e.ProjectBuildId).HasDatabaseName("ix_oe_project_build_test_apps_build");
    }
}
