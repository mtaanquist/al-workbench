using ALDevToolbox.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ALDevToolbox.Data.Configurations;

internal sealed class GatewayMetricSampleConfiguration : IEntityTypeConfiguration<GatewayMetricSample>
{
    public void Configure(EntityTypeBuilder<GatewayMetricSample> entity)
    {
        entity.ToTable("gateway_metric_samples");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.OrganizationId).HasColumnName("organization_id").IsRequired();
        entity.Property(e => e.GatewayId).HasColumnName("gateway_id").IsRequired();
        entity.Property(e => e.Hourly).HasColumnName("hourly").IsRequired();
        entity.Property(e => e.At).HasColumnName("at").IsRequired();
        entity.Property(e => e.Samples).HasColumnName("samples").IsRequired();
        entity.Property(e => e.CpuAverage).HasColumnName("cpu_average").IsRequired();
        entity.Property(e => e.CpuPeak).HasColumnName("cpu_peak").IsRequired();
        entity.Property(e => e.MemoryUsedAverage).HasColumnName("memory_used_average").IsRequired();
        entity.Property(e => e.MemoryUsedPeak).HasColumnName("memory_used_peak").IsRequired();
        entity.Property(e => e.MemoryTotal).HasColumnName("memory_total").IsRequired();
        entity.Property(e => e.DrivesJson).HasColumnName("drives_json").HasColumnType("jsonb").IsRequired();
        entity.Property(e => e.TiersJson).HasColumnName("tiers_json").HasColumnType("jsonb").IsRequired();

        // One row per gateway, resolution and minute or hour: the heartbeat finds the row
        // to add to with it, and the charts read a range of it. The prune deletes by
        // (hourly, at) across the organisation's gateways, which the same index serves per
        // gateway.
        entity.HasIndex(e => new { e.GatewayId, e.Hourly, e.At }).IsUnique();

        entity.HasOne<Organization>()
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne(e => e.Gateway)
            .WithMany()
            .HasForeignKey(e => e.GatewayId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
