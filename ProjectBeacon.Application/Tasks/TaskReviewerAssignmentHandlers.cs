namespace ProjectBeacon.Application.Tasks;

using Application.Audit;
using Application.Authorization;
using Application.Chat;
using Application.Common;
using Application.Persistence;
using Domain.Entities.Tasks;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Explicit human reviewer assignment for pipeline task verdicts (notifications/readiness
/// contract 2026-12-16, §10.8). Assignments are created and revoked only by Project/Org
/// Owner/Admin holders of the task's project, never by self-assignment, and every review
/// verdict attempt re-validates the active assignment inside the pipeline mutation
/// coordinator (PipelineExecutionAuthorization.CanSubmitReviewVerdictAsync). Assignment
/// create/revoke writes an AuditEvent on the same unit of work.
/// </summary>
public sealed record TaskReviewerAssignmentDto(
    Guid Id,
    Guid TaskId,
    Guid ReviewerUserId,
    Guid AssignedByUserId,
    DateTime AssignedAt,
    DateTime? RevokedAt,
    string? ReviewerLogin = null);

public sealed record AssignTaskReviewerRequest(Guid TaskId, Guid ReviewerUserId);
public sealed record AssignTaskReviewerCommand(
    AssignTaskReviewerRequest Request, ActorContext Actor) : ICommand<Result<TaskReviewerAssignmentDto>>;

public sealed record RevokeTaskReviewerRequest(Guid TaskId, Guid ReviewerUserId);
public sealed record RevokeTaskReviewerCommand(
    RevokeTaskReviewerRequest Request, ActorContext Actor) : ICommand<Result<TaskReviewerAssignmentDto>>;

public sealed record ListTaskReviewerAssignmentsQuery(
    ActorContext Actor, Guid TaskId) : IQuery<IReadOnlyList<TaskReviewerAssignmentDto>>;

public sealed class AssignTaskReviewerHandler
    : ICommandHandler<AssignTaskReviewerCommand, Result<TaskReviewerAssignmentDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter? _auditWriter;

    public AssignTaskReviewerHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _auditWriter = auditWriter;
    }

    public async Task<Result<TaskReviewerAssignmentDto>> HandleAsync(
        AssignTaskReviewerCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is not { } assignerUserId)
            return Result.Failure<TaskReviewerAssignmentDto>("Only a human can assign a reviewer.");

        await using var db = _dbFactory.CreateDbContext();
        var task = await PipelineSupport.FindTaskAsync(db, command.Request.TaskId, ct);
        if (task is null)
            return Result.Failure<TaskReviewerAssignmentDto>("Task not found.");

        var management = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Project, AuthAction.Administer,
            projectId: task.ProjectId, ct: ct);
        if (!management.Success)
            return Result.Failure<TaskReviewerAssignmentDto>(management);

        if (assignerUserId == command.Request.ReviewerUserId)
            return Result.Failure<TaskReviewerAssignmentDto>(
                "A reviewer cannot assign themselves; Owner/Admin assignment is by another manager.");

        var isMember = await db.ProjectMembers.AsNoTracking().AnyAsync(
            member => member.ProjectId == task.ProjectId
                && member.UserId == command.Request.ReviewerUserId, ct);
        if (!isMember)
            return Result.Failure<TaskReviewerAssignmentDto>(
                "The assigned reviewer must be a member of the task's project.");

        var alreadyAssigned = await db.TaskReviewerAssignments.AsNoTracking().AnyAsync(
            assignment => assignment.TaskId == task.Id
                && assignment.ReviewerUserId == command.Request.ReviewerUserId
                && assignment.RevokedAt == null, ct);
        if (alreadyAssigned)
            return Result.Failure<TaskReviewerAssignmentDto>(
                "The reviewer already holds an active assignment for this task.");

        var orgId = await db.Projects.AsNoTracking()
            .Where(project => project.Id == task.ProjectId)
            .Select(project => (Guid?)project.OrgId)
            .FirstOrDefaultAsync(ct);
        var nowUtc = DateTime.UtcNow;
        var assignment = TaskReviewerAssignment.Create(
            task.Id, task.ProjectId, command.Request.ReviewerUserId, assignerUserId, nowUtc);
        db.TaskReviewerAssignments.Add(assignment);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            command.Actor,
            "task.reviewer.assigned",
            "TaskReviewerAssignment",
            assignment.Id.ToString(),
            orgId,
            task.ProjectId,
            detailsJson: """{"newState":"Assigned"}"""));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ChatPartSql.IsUniqueViolation(ex))
        {
            // A rival assign committing first trips the partial unique index; confirm the
            // rival row really landed before blaming the active-assignment rule, and treat
            // any other unique violation as a retryable save failure. Non-unique save
            // failures (FK, RLS, provider errors) keep propagating like ContentWriter does.
            var rivalWon = await db.TaskReviewerAssignments.AsNoTracking().AnyAsync(
                assignment => assignment.TaskId == task.Id
                    && assignment.ReviewerUserId == command.Request.ReviewerUserId
                    && assignment.RevokedAt == null, ct);
            return rivalWon
                ? Result.Failure<TaskReviewerAssignmentDto>(
                    "The reviewer already holds an active assignment for this task.")
                : Result.Failure<TaskReviewerAssignmentDto>(
                    "The reviewer assignment save conflicted; try again.");
        }
        catch (DbUpdateException)
        {
            // Non-unique save failures (concurrent task deletion via cascade FK, RLS
            // denial, provider faults) stay contained as a retryable rejection instead of
            // tearing down the Blazor circuit; the unique branch above owns the business
            // rejection. ChatHandlers keeps this two-shape fallback.
            return Result.Failure<TaskReviewerAssignmentDto>(
                "Could not save the reviewer assignment; try again.");
        }

        return Result.Ok(new TaskReviewerAssignmentDto(
            assignment.Id, assignment.TaskId, assignment.ReviewerUserId,
            assignment.AssignedByUserId, assignment.AssignedAt, assignment.RevokedAt));
    }
}

public sealed class RevokeTaskReviewerHandler
    : ICommandHandler<RevokeTaskReviewerCommand, Result<TaskReviewerAssignmentDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IAuditWriter? _auditWriter;

    public RevokeTaskReviewerHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        IAuditWriter? auditWriter = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
        _auditWriter = auditWriter;
    }

    public async Task<Result<TaskReviewerAssignmentDto>> HandleAsync(
        RevokeTaskReviewerCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman)
            return Result.Failure<TaskReviewerAssignmentDto>("Only a human can revoke a reviewer.");

        await using var db = _dbFactory.CreateDbContext();
        var task = await PipelineSupport.FindTaskAsync(db, command.Request.TaskId, ct);
        if (task is null)
            return Result.Failure<TaskReviewerAssignmentDto>("Task not found.");

        var management = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Project, AuthAction.Administer,
            projectId: task.ProjectId, ct: ct);
        if (!management.Success)
            return Result.Failure<TaskReviewerAssignmentDto>(management);

        var assignment = await db.TaskReviewerAssignments.FirstOrDefaultAsync(
            row => row.TaskId == task.Id
                && row.ReviewerUserId == command.Request.ReviewerUserId
                && row.RevokedAt == null, ct);
        if (assignment is null)
            return Result.Failure<TaskReviewerAssignmentDto>(
                "No active reviewer assignment for this task and reviewer.");

        assignment.Revoke(DateTime.UtcNow);
        var orgId = await db.Projects.AsNoTracking()
            .Where(project => project.Id == task.ProjectId)
            .Select(project => (Guid?)project.OrgId)
            .FirstOrDefaultAsync(ct);
        _auditWriter?.Stage(db, AuditEventFactory.ForActor(
            command.Actor,
            "task.reviewer.revoked",
            "TaskReviewerAssignment",
            assignment.Id.ToString(),
            orgId,
            task.ProjectId,
            detailsJson: """{"previousState":"Assigned","newState":"Revoked"}"""));
        await db.SaveChangesAsync(ct);

        return Result.Ok(new TaskReviewerAssignmentDto(
            assignment.Id, assignment.TaskId, assignment.ReviewerUserId,
            assignment.AssignedByUserId, assignment.AssignedAt, assignment.RevokedAt));
    }
}

public sealed class ListTaskReviewerAssignmentsHandler
    : IQueryHandler<ListTaskReviewerAssignmentsQuery, IReadOnlyList<TaskReviewerAssignmentDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ListTaskReviewerAssignmentsHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public async Task<IReadOnlyList<TaskReviewerAssignmentDto>> HandleAsync(
        ListTaskReviewerAssignmentsQuery query, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var task = await PipelineSupport.FindTaskAsync(db, query.TaskId, ct);
        if (task is null)
            return [];

        var read = await _authorization.CanAsync(
            db, query.Actor, ResourceType.Project, AuthAction.Read,
            projectId: task.ProjectId, ct: ct);
        if (!read.Success)
            return [];

        // The reviewer login rides along so any project reader can identify the assigned
        // reviewer without the manager-only member list; a deleted user row degrades to null.
        return await db.TaskReviewerAssignments.AsNoTracking()
            .Where(assignment => assignment.TaskId == task.Id)
            .OrderBy(assignment => assignment.AssignedAt)
            .Select(assignment => new TaskReviewerAssignmentDto(
                assignment.Id,
                assignment.TaskId,
                assignment.ReviewerUserId,
                assignment.AssignedByUserId,
                assignment.AssignedAt,
                assignment.RevokedAt,
                db.Users.Where(user => user.Id == assignment.ReviewerUserId)
                    .Select(user => user.Login)
                    .FirstOrDefault()))
            .ToListAsync(ct);
    }
}