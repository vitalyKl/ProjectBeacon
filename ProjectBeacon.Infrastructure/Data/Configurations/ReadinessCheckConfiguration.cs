namespace ProjectBeacon.Infrastructure.Data.Configurations;

using ProjectBeacon.Domain.Entities.Readiness;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

public sealed class ReadinessCheckConfiguration : IEntityTypeConfiguration<ReadinessCheck>
{
    public void Configure(EntityTypeBuilder<ReadinessCheck> entity)
    {
        entity.HasKey(check => check.Id);
        entity.Property(check => check.TargetKind).HasConversion<string>().HasMaxLength(32);
        entity.Property(check => check.Status).HasConversion<string>().HasMaxLength(32);
        entity.Property(check => check.Reason).HasConversion<string>().HasMaxLength(32);
        entity.Property(check => check.ConfigFingerprint).HasMaxLength(64);
        entity.Property(check => check.ConsentVersion).HasMaxLength(64);

        // One latest-run row per user and target; the run handler upserts on this key.
        entity.HasIndex(check => new { check.UserId, check.TargetKind, check.TargetId }).IsUnique();
        entity.HasIndex(check => new { check.UserId, check.TestedAt });

        entity.HasOne<Domain.Entities.Projects.Project>()
            .WithMany()
            .HasForeignKey(check => check.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}