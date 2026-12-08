namespace ProjectBeacon.Infrastructure.Data.Configurations;

using Domain.Entities.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
/// <summary>
/// EF mapping for projects.
/// </summary>
public class ProjectConfiguration : IEntityTypeConfiguration<Project>
{
    public void Configure(EntityTypeBuilder<Project> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
        entity.Property(e => e.Description).HasMaxLength(2000);
        entity.Property(e => e.Revision).HasDefaultValue(1).IsConcurrencyToken().IsRequired();
        entity.Property(e => e.CreatedAt).IsRequired();
        entity.Property(e => e.UpdatedAt);
        entity.Property(e => e.DeletedAt);
        entity.Property(e => e.PurgeAfter);
        entity.HasIndex(e => e.PurgeAfter)
            .HasDatabaseName("IX_Projects_PurgeAfter")
            .HasFilter("\"PurgeAfter\" IS NOT NULL");
        entity.Property(e => e.McpServersCipher).IsRequired().HasColumnType("text");
        entity.Property(e => e.ProposalPoliciesJson)
            .IsRequired()
            .HasColumnType("jsonb")
            .HasDefaultValue("{}");
        entity.Property(e => e.ProposalPolicyRevision)
            .IsRequired()
            .IsConcurrencyToken()
            .HasDefaultValue(1);
        entity.Property(e => e.GitPolicyJson)
            .IsRequired()
            .HasColumnType("jsonb")
            .HasDefaultValue("{\"autonomyLevel\":0,\"dirtyCheckoutBehavior\":\"Escalate\",\"protectedPaths\":[],\"maxChangedFiles\":200,\"maxChangedLines\":20000,\"autoRevertMode\":\"Off\"}");
        entity.Property(e => e.GitPolicyRevision)
            .IsRequired()
            .IsConcurrencyToken()
            .HasDefaultValue(1);

        entity.Property(e => e.VersionPolicyJson)
            .IsRequired()
            .HasColumnType("jsonb")
            .HasDefaultValue(ProjectVersionPolicyDefaults.Json);
        entity.Property(e => e.VersionPolicyRevision)
            .IsRequired()
            .IsConcurrencyToken()
            .HasDefaultValue(1);
        entity.Property(e => e.OfficialVersion)
            .HasMaxLength(100);

        entity.HasOne(e => e.Org)
            .WithMany(e => e.Projects)
            .HasForeignKey(e => e.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasMany(e => e.Tasks)
            .WithOne(e => e.Project)
            .HasForeignKey(e => e.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasMany(e => e.Labels)
            .WithOne(e => e.Project)
            .HasForeignKey(e => e.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasMany(e => e.Releases)
            .WithOne(e => e.Project)
            .HasForeignKey(e => e.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasMany<ProjectMember>()
            .WithOne(e => e.Project)
            .HasForeignKey(e => e.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasMany<ProjectInvite>()
            .WithOne(e => e.Project)
            .HasForeignKey(e => e.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

    }
}
