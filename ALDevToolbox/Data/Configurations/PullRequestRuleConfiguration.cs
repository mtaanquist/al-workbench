using ALDevToolbox.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations;

internal sealed class PullRequestRuleConfiguration : IEntityTypeConfiguration<PullRequestRule>
{
    public void Configure(EntityTypeBuilder<PullRequestRule> entity)
    {
        entity.ToTable("pull_request_rules");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        // By name, so a kind added later needs no renumbering.
        entity.Property(e => e.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(64).IsRequired();
        // Null: each repository's default branch.
        entity.Property(e => e.BaseBranch).HasColumnName("base_branch").HasMaxLength(255);
        // Null for kinds that name no second branch.
        entity.Property(e => e.OtherBranch).HasColumnName("other_branch").HasMaxLength(255);
        entity.Property(e => e.Enabled).HasColumnName("enabled").IsRequired();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

        entity.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(e => new { e.OrganizationId, e.Kind, e.BaseBranch, e.OtherBranch })
            .IsUnique()
            // Two rules differing only in a null (default branch, no second branch) are the same rule.
            .AreNullsDistinct(false)
            .HasDatabaseName("ux_pull_request_rules_org_kind_branches");
    }
}
