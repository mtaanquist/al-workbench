using ALDevToolbox.Domain.Entities.ObjectExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations.ObjectExplorer;

internal sealed class ProjectDeliveryResultConfiguration : IEntityTypeConfiguration<OeProjectDeliveryResult>
{
    public void Configure(EntityTypeBuilder<OeProjectDeliveryResult> entity)
    {
        entity.ToTable("oe_project_delivery_results");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.ProjectDeliveryId).HasColumnName("project_delivery_id").IsRequired();
        entity.Property(e => e.Ordering).HasColumnName("ordering").IsRequired();
        entity.Property(e => e.AppId).HasColumnName("app_id").HasMaxLength(100);
        entity.Property(e => e.AppName).HasColumnName("app_name").HasMaxLength(250).IsRequired();
        entity.Property(e => e.AppVersion).HasColumnName("app_version").HasMaxLength(50).IsRequired();
        entity.Property(e => e.OperationId).HasColumnName("operation_id");
        entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
        entity.Property(e => e.Message).HasColumnName("message");
        entity.Property(e => e.PreviousVersion).HasColumnName("previous_version").HasMaxLength(50);
        entity.Property(e => e.StartedAt).HasColumnName("started_at");
        entity.Property(e => e.FinishedAt).HasColumnName("finished_at");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.SharedArtifactId).HasColumnName("shared_artifact_id");
        entity.Property(e => e.IsSharedExtension).HasColumnName("is_shared_extension").IsRequired().HasDefaultValue(false);

        entity.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);

        // Results are owned by the delivery — cascade.
        entity.HasOne(e => e.ProjectDelivery)
            .WithMany(d => d.Results)
            .HasForeignKey(e => e.ProjectDeliveryId)
            .OnDelete(DeleteBehavior.Cascade);

        // A shared extension's build can be removed while a delivery still lists it;
        // the row keeps its name and version and only loses what it would send.
        entity.HasOne(e => e.SharedArtifact)
            .WithMany()
            .HasForeignKey(e => e.SharedArtifactId)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasIndex(e => e.SharedArtifactId)
            .HasDatabaseName("ix_oe_project_delivery_results_shared_artifact");

        entity.HasIndex(e => new { e.ProjectDeliveryId, e.Ordering })
            .HasDatabaseName("ix_oe_project_delivery_results_delivery_order");
    }
}
