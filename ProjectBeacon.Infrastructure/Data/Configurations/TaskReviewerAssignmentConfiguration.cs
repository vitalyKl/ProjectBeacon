namespace ProjectBeacon.Infrastructure.Data.Configurations;

using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Entities.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

public sealed class TaskReviewerAssignmentConfiguration : IEntityTypeConfiguration<TaskReviewerAssignment>
{
    public void Configure(EntityTypeBuilder<TaskReviewerAssignment> entity)
    {
        entity.HasKey(assignment => assignment.Id);
        entity.Property(assignment => assignment.AssignedAt).IsRequired();

        entity.HasOne<Project>()
            .WithMany()
            .HasForeignKey(assignment => assignment.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<TaskItem>()
            .WithMany()
            .HasForeignKey(assignment => assignment.TaskId)
            .OnDelete(DeleteBehavior.Cascade);

        // Contract §10.8: one active assignment row per (task, reviewer). Revoked rows stay for
        // audit but never collide with a re-assignment, hence the partial unique index.
        entity.HasIndex(assignment => new { assignment.TaskId, assignment.ReviewerUserId })
            .IsUnique()
            .HasFilter("\"RevokedAt\" IS NULL");
    }
}