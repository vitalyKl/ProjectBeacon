namespace ProjectBeacon.Infrastructure.Data.Configurations;

using ProjectBeacon.Domain.Entities.Attention;
using ProjectBeacon.Domain.Entities.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

public sealed class CustomerAttentionItemConfiguration : IEntityTypeConfiguration<CustomerAttentionItem>
{
    public void Configure(EntityTypeBuilder<CustomerAttentionItem> entity)
    {
        entity.HasKey(item => item.Id);
        entity.Property(item => item.SourceKind).HasConversion<string>().IsRequired();
        entity.Property(item => item.EventKind).HasConversion<string>().IsRequired();
        entity.Property(item => item.SourceRevision).HasDefaultValue(1).IsRequired();
        entity.Property(item => item.CreatedAt).IsRequired();

        entity.HasOne<Project>()
            .WithMany()
            .HasForeignKey(item => item.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

        // Notifications contract §10.2: one row per (source kind, source id, event kind,
        // source revision, recipient); repeated delivery collapses, a new revision is new.
        entity.HasIndex(item => new
        {
            item.SourceKind,
            item.SourceId,
            item.EventKind,
            item.SourceRevision,
            item.RecipientUserId
        }).IsUnique();

        // Bounded recipient-scoped reads with stable newest-first ordering (§4 invariant 6).
        entity.HasIndex(item => new { item.RecipientUserId, item.ProjectId, item.CreatedAt, item.Id });

        // Purge clock scan (§10.5): hidden or dismissed pointers older than the retention window.
        entity.HasIndex(item => new { item.HiddenAt, item.DismissedAt });
    }
}