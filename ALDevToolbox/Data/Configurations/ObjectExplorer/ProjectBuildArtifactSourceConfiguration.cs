using ALDevToolbox.Domain.Entities.ObjectExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations.ObjectExplorer;

internal sealed class ProjectBuildArtifactSourceConfiguration : IEntityTypeConfiguration<OeProjectBuildArtifactSource>
{
    public void Configure(EntityTypeBuilder<OeProjectBuildArtifactSource> entity)
    {
        entity.ToTable("oe_project_build_artifact_sources");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.ArtifactId).HasColumnName("artifact_id").IsRequired();
        entity.Property(e => e.Folder).HasColumnName("folder").HasMaxLength(400).IsRequired();
        entity.Property(e => e.RepositoryUrl).HasColumnName("repository_url").HasMaxLength(500).IsRequired();
        entity.Property(e => e.CommitSha).HasColumnName("commit_sha").HasMaxLength(64).IsRequired();
        entity.Property(e => e.Content).HasColumnName("content").IsRequired();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

        entity.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);

        // Goes with its artifact: a rerun replaces the build's artifacts, and deleting a
        // build deletes them.
        entity.HasOne(e => e.Artifact)
            .WithOne()
            .HasForeignKey<OeProjectBuildArtifactSource>(e => e.ArtifactId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(e => e.ArtifactId).IsUnique().HasDatabaseName("ux_oe_project_build_artifact_sources_artifact");
    }
}
