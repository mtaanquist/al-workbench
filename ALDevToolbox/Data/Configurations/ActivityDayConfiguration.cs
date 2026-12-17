using ALDevToolbox.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations;

internal sealed class OrganizationActivityDayConfiguration : IEntityTypeConfiguration<OrganizationActivityDay>
{
    public void Configure(EntityTypeBuilder<OrganizationActivityDay> entity)
    {
        entity.ToTable("organization_activity_days");
        // The key doubles as the upsert target and as the index every read uses
        // (one org, a day range).
        entity.HasKey(e => new { e.OrganizationId, e.Day, e.Channel, e.Area });
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id");
        entity.Property(e => e.Day).HasColumnName("day");
        entity.Property(e => e.Channel).HasColumnName("channel").HasConversion<short>();
        entity.Property(e => e.Area).HasColumnName("area").HasMaxLength(100);
        entity.Property(e => e.Count).HasColumnName("count");
        entity.Property(e => e.LastAt).HasColumnName("last_at");
        entity.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        // The retention sweep deletes by day across every org.
        entity.HasIndex(e => e.Day).HasDatabaseName("ix_organization_activity_days_day");
    }
}

internal sealed class UserActivityDayConfiguration : IEntityTypeConfiguration<UserActivityDay>
{
    public void Configure(EntityTypeBuilder<UserActivityDay> entity)
    {
        entity.ToTable("user_activity_days");
        // Leads with the org so the admin pages (one org, a day range) read one
        // index range; the user's own page filters within it.
        entity.HasKey(e => new { e.OrganizationId, e.UserId, e.Day, e.Channel, e.Area });
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id");
        entity.Property(e => e.UserId).HasColumnName("user_id");
        entity.Property(e => e.Day).HasColumnName("day");
        entity.Property(e => e.Channel).HasColumnName("channel").HasConversion<short>();
        entity.Property(e => e.Area).HasColumnName("area").HasMaxLength(100);
        entity.Property(e => e.Count).HasColumnName("count");
        entity.Property(e => e.LastAt).HasColumnName("last_at");
        entity.HasOne(e => e.Organization).WithMany()
            .HasForeignKey(e => e.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        // Deleting a person deletes their figures.
        entity.HasOne(e => e.User).WithMany()
            .HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(e => e.UserId).HasDatabaseName("ix_user_activity_days_user_id");
        entity.HasIndex(e => e.Day).HasDatabaseName("ix_user_activity_days_day");
    }
}
