namespace ProjectBeacon.Infrastructure.Data.Configurations;

using Domain.Entities.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
/// <summary>
/// EF mapping for user-owned model backends. Indexed by user.
/// </summary>
public class LocalModelBackendConfiguration : IEntityTypeConfiguration<LocalModelBackend>
{
    public void Configure(EntityTypeBuilder<LocalModelBackend> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
        entity.Property(e => e.BackendType).HasConversion<string>().IsRequired();
        entity.Property(e => e.LaunchCommand).IsRequired().HasMaxLength(1000);
        entity.Property(e => e.ContextSize).IsRequired();
        entity.Property(e => e.Ttl).IsRequired();
        entity.Property(e => e.Concurrent).IsRequired();
        entity.Ignore(e => e.ExtraFlags);
        entity.Property(e => e.ExtraFlagsJson).IsRequired();
        entity.Property(e => e.Note).HasMaxLength(2000);
        entity.Property(e => e.ProviderModelId).HasMaxLength(200);
        entity.Property(e => e.ConnectionId);
        entity.Property(e => e.UpdatedAt);
        entity.HasIndex(e => e.UserId);
        entity.HasIndex(e => e.ConnectionId);
        // Deleting a connection that models still reference is refused by the handler with a
        // friendly error; the FK is the database-level guard behind it.
        entity.HasOne<Domain.Entities.Agents.AgentProviderConnection>()
            .WithMany()
            .HasForeignKey(e => e.ConnectionId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
