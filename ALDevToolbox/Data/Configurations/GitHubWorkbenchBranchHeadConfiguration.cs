using ALDevToolbox.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations;

internal sealed class GitHubWorkbenchBranchHeadConfiguration : IEntityTypeConfiguration<GitHubWorkbenchBranchHead>
{
    public void Configure(EntityTypeBuilder<GitHubWorkbenchBranchHead> entity)
    {
        entity.ToTable("github_workbench_branch_heads");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.Repository).HasColumnName("repository").HasMaxLength(300).IsRequired();
        entity.Property(e => e.Branch).HasColumnName("branch").HasMaxLength(255).IsRequired();
        entity.Property(e => e.PullRequestNumber).HasColumnName("pull_request_number").IsRequired();
        entity.Property(e => e.HeadSha).HasColumnName("head_sha").HasMaxLength(64).IsRequired();
        entity.Property(e => e.Trusted).HasColumnName("trusted").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();

        entity.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(e => new { e.OrganizationId, e.Repository, e.Branch })
            .IsUnique()
            .HasDatabaseName("ux_github_workbench_branch_heads_org_repo_branch");
    }
}
