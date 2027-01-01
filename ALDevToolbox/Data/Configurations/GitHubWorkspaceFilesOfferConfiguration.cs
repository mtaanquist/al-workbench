using ALDevToolbox.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations;

internal sealed class GitHubWorkspaceFilesOfferConfiguration : IEntityTypeConfiguration<GitHubWorkspaceFilesOffer>
{
    public void Configure(EntityTypeBuilder<GitHubWorkspaceFilesOffer> entity)
    {
        entity.ToTable("github_workspace_files_offers");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.Repository).HasColumnName("repository").HasMaxLength(300).IsRequired();
        entity.Property(e => e.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64).IsRequired();
        entity.Property(e => e.PullRequestNumber).HasColumnName("pull_request_number").IsRequired();
        entity.Property(e => e.IsAutomatic).HasColumnName("is_automatic").IsRequired();
        entity.Property(e => e.OfferedAt).HasColumnName("offered_at").IsRequired();

        entity.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);

        // One row per proposal: the same changes offered again are the same offer.
        entity.HasIndex(e => new { e.OrganizationId, e.Repository, e.Fingerprint })
            .IsUnique()
            .HasDatabaseName("ux_github_workspace_files_offers_org_repo_fingerprint");
    }
}
