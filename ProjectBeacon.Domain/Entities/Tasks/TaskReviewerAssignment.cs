namespace ProjectBeacon.Domain.Entities.Tasks;

using ProjectBeacon.Domain.Common;

/// <summary>
/// Explicit human reviewer assignment for one pipeline task (notifications/readiness contract
/// 2026-12-16, §10.8). Approval rights for non-admin Members on task verdicts exist only while
/// an active, non-revoked assignment row exists for the (task, reviewer) pair; the row is
/// created and revoked only by Project/Org Owner/Admin holders, never by self-assignment, and
/// every approval attempt re-validates it inside the pipeline mutation coordinator.
/// </summary>
public sealed class TaskReviewerAssignment : Entity, IProjectScoped
{
    public TaskReviewerAssignment() { }

    public Guid TaskId { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid ReviewerUserId { get; private set; }
    public Guid AssignedByUserId { get; private set; }
    public DateTime AssignedAt { get; private set; }
    public DateTime? RevokedAt { get; private set; }

    public bool IsActive => RevokedAt is null;

    public static TaskReviewerAssignment Create(
        Guid taskId,
        Guid projectId,
        Guid reviewerUserId,
        Guid assignedByUserId,
        DateTime assignedAtUtc)
    {
        if (taskId == Guid.Empty || projectId == Guid.Empty
            || reviewerUserId == Guid.Empty || assignedByUserId == Guid.Empty)
            throw new ArgumentException(
                "TaskId, ProjectId, ReviewerUserId and AssignedByUserId are required.");
        if (reviewerUserId == assignedByUserId)
            throw new ArgumentException("Self-assignment is not allowed.", nameof(reviewerUserId));
        if (assignedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("AssignedAt must be UTC.", nameof(assignedAtUtc));

        var assignment = Entity.New<TaskReviewerAssignment>();
        assignment.TaskId = taskId;
        assignment.ProjectId = projectId;
        assignment.ReviewerUserId = reviewerUserId;
        assignment.AssignedByUserId = assignedByUserId;
        assignment.AssignedAt = assignedAtUtc;
        return assignment;
    }

    /// <summary>Revokes the assignment; the approval right lapses immediately.</summary>
    public void Revoke(DateTime utcNow)
    {
        EnsureUtc(utcNow);
        if (RevokedAt is not null)
            throw new InvalidOperationException("The assignment is already revoked.");
        RevokedAt = utcNow;
    }

    private static void EnsureUtc(DateTime utcNow)
    {
        if (utcNow.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Timestamps must be UTC.", nameof(utcNow));
    }
}