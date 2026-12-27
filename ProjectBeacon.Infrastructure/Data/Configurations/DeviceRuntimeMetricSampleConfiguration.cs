namespace ProjectBeacon.Infrastructure.Data.Configurations;

using Domain.Entities.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
/// <summary>
/// EF mapping for runtime metric samples. Indexed by device and sample time.
/// </summary>
public class DeviceRuntimeMetricSampleConfiguration : IEntityTypeConfiguration<DeviceRuntimeMetricSample>
{
    public void Configure(EntityTypeBuilder<DeviceRuntimeMetricSample> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.SampledAt).IsRequired();
        entity.HasIndex(e => new { e.DeviceId, e.SampledAt });
        entity.HasOne<DaemonDevice>()
            .WithMany()
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}