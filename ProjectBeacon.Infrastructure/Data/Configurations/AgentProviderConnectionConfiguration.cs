namespace ProjectBeacon.Infrastructure.Data.Configurations;

using Domain.Entities.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
/// <summary>
/// EF mapping for user-owned model provider connections. Several connections may share one
/// provider key; the display name is unique per user and identity is the row id.
/// </summary>
public class AgentProviderConnectionConfiguration : IEntityTypeConfiguration<AgentProviderConnection>
{
    public void Configure(EntityTypeBuilder<AgentProviderConnection> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.ProviderId).IsRequired().HasMaxLength(80);
        entity.Property(e => e.ModelId).IsRequired().HasMaxLength(120);
        entity.Property(e => e.BaseUrl).HasMaxLength(300);
        entity.Property(e => e.ApiKeyCipher).HasMaxLength(2000);
        entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
        entity.Property(e => e.Protocol).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.Property(e => e.ExecutionLocation).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.Property(e => e.WorkstationId);
        entity.Property(e => e.Enabled).IsRequired();
        entity.HasIndex(e => new { e.UserId, e.ProviderId });
        entity.HasIndex(e => new { e.UserId, e.Name }).IsUnique();
    }
}