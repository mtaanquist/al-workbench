using ALDevToolbox.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations;

internal sealed class OrganizationTestLicenceConfiguration : IEntityTypeConfiguration<OrganizationTestLicence>
{
    public void Configure(EntityTypeBuilder<OrganizationTestLicence> entity)
    {
        entity.ToTable("organization_test_licences");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.FileName).HasColumnName("file_name").HasMaxLength(255).IsRequired();
        entity.Property(e => e.ContentEncrypted).HasColumnName("content_encrypted").IsRequired();
        entity.Property(e => e.Size).HasColumnName("size").IsRequired();
        entity.Property(e => e.Sha256).HasColumnName("sha256").HasMaxLength(64).IsRequired();
        entity.Property(e => e.UploadedByUserId).HasColumnName("uploaded_by_user_id");
        entity.Property(e => e.UploadedAt).HasColumnName("uploaded_at").IsRequired();
        entity.Property(e => e.ExpiresOn).HasColumnName("expires_on");
        entity.HasIndex(e => e.OrganizationId).IsUnique();
        entity.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne(e => e.UploadedBy)
            .WithMany()
            .HasForeignKey(e => e.UploadedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasIndex(e => e.UploadedByUserId);
    }
}
