namespace ProjectBeacon.Application.Tasks;

using System.Text.Json;
using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Releases;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>Read model for an agent-declared version impact attached to a task.</summary>
public sealed record TaskVersionImpactDto(
    Guid TaskId,
    Guid ProjectId,
    string? Impact,
    string? Rationale,
    DateTime? DeclaredAt,
    string? ReviewStatus,
    string? ReviewNote,
    DateTime? ReviewedAt,
    Guid? ReviewedBySessionId,
    int Revision);

public sealed record SetTaskVersionImpactCommand(
    Guid TaskId,
    string Impact,
    string Rationale,
    int ExpectedRevision,
    ActorContext Actor);

public sealed record ReviewTaskVersionImpactCommand(
    Guid TaskId,
    string Decision,
    string Note,
    int ExpectedRevision,
    Guid? ReviewSessionId,
    PipelineRole? ReviewerRole,
    ActorContext Actor);

public sealed class GetTaskVersionImpactHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetTaskVersionImpactHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<TaskVersionImpactDto>> HandleAsync(
        Guid taskId, ActorContext actor, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var task = await db.Tasks.FirstOrDefaultAsync(item => item.Id == taskId, ct);
        if (task is null)
            return Result.Failure<TaskVersionImpactDto>("Task not found.", ErrorKind.NotFound);

        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Task, AuthAction.Read,
            projectId: task.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<TaskVersionImpactDto>(permission);

        return Result.Ok(Map(task));
    }

    internal static TaskVersionImpactDto Map(TaskItem task) =>
        new(task.Id, task.ProjectId, task.VersionImpact, task.VersionImpactRationale,
            task.VersionImpactAt, task.VersionImpactReviewStatus, task.VersionImpactReviewNote,
            task.VersionImpactReviewedAt, task.VersionImpactReviewedBySessionId, task.VersionImpactRevision);
}

public sealed class SetTaskVersionImpactHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter _auditWriter;
    private readonly IAuthorizationService _authorization;

    public SetTaskVersionImpactHandler(
        IBeaconDbFactory dbFactory,
        IAuditWriter auditWriter,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<TaskVersionImpactDto>> HandleAsync(
        SetTaskVersionImpactCommand command, CancellationToken ct = default)
    {
        if (command.Impact is not ("none" or "patch" or "minor" or "major"))
            return Result.Failure<TaskVersionImpactDto>(
                "Impact must be none, patch, minor, or major.", ErrorKind.Validation);
        if (string.IsNullOrWhiteSpace(command.Rationale) || command.Rationale.Trim().Length > 1000)
            return Result.Failure<TaskVersionImpactDto>(
                "A rationale of 1-1000 characters is required.", ErrorKind.Validation);

        return await ReleaseScopeMutationCoordinator.ExecuteForTaskAsync(
            _dbFactory,
            command.TaskId,
            null,
            async (db, task, token) =>
            {
                var permission = await _authorization.CanAsync(
                    db, command.Actor, ResourceType.Task, AuthAction.Update,
                    projectId: task.ProjectId, ct: token);
                if (!permission.Success)
                    return Result.Failure<TaskVersionImpactDto>(permission);
                if (command.ExpectedRevision < 1 || command.ExpectedRevision != task.VersionImpactRevision)
                    return Result.Failure<TaskVersionImpactDto>(
                        "Version impact changed since it was loaded. Read it again and retry.", ErrorKind.Conflict);

                var previousImpact = task.VersionImpact;
                task.SetVersionImpact(command.Impact, command.Rationale);
                var orgId = await db.Projects.Where(project => project.Id == task.ProjectId)
                    .Select(project => (Guid?)project.OrgId).FirstOrDefaultAsync(token);
                _auditWriter.Stage(db, AuditEventFactory.ForActor(
                    command.Actor,
                    "task.version_impact.declared",
                    "TaskVersionImpact",
                    task.Id.ToString("D"),
                    orgId,
                    task.ProjectId,
                    detailsJson: JsonSerializer.Serialize(new
                    {
                        previousState = previousImpact ?? "Unspecified",
                        newState = task.VersionImpact ?? "Unknown",
                        count = task.VersionImpactRevision
                    })));
                try
                {
                    await db.SaveChangesAsync(token);
                }
                catch (DbUpdateConcurrencyException)
                {
                    return Result.Failure<TaskVersionImpactDto>(
                        "Version impact changed concurrently. Read it again and retry.", ErrorKind.Conflict);
                }
                return Result.Ok(GetTaskVersionImpactHandler.Map(task));
            },
            ct);
    }
}

/// <summary>
/// Confirms or challenges the current task impact. Authorization is bound to the authenticated
/// harness token's server-issued Review role and exact active PipelineSession, not request input.
/// </summary>
public sealed class ReviewTaskVersionImpactHandler
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter _auditWriter;

    public ReviewTaskVersionImpactHandler(IBeaconDbFactory dbFactory, IAuditWriter auditWriter)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
    }

    public async Task<Result<TaskVersionImpactDto>> HandleAsync(
        ReviewTaskVersionImpactCommand command, CancellationToken ct = default)
    {
        if (!command.Actor.IsApiToken
            || !command.Actor.Capabilities.HasFlag(ApiTokenCapability.TaskWrite)
            || command.ReviewerRole != PipelineRole.Review
            || command.ReviewSessionId is not { } reviewSessionId
            || reviewSessionId == Guid.Empty)
            return Result.Forbidden<TaskVersionImpactDto>(
                "Only the active Reviewer pipeline session may confirm or challenge version impact.");

        if (command.Decision is not ("Confirmed" or "Challenged"))
            return Result.Failure<TaskVersionImpactDto>(
                "Decision must be Confirmed or Challenged.", ErrorKind.Validation);
        if (string.IsNullOrWhiteSpace(command.Note) || command.Note.Trim().Length > 1000)
            return Result.Failure<TaskVersionImpactDto>(
                "A review note of 1-1000 characters is required.", ErrorKind.Validation);

        return await ReleaseScopeMutationCoordinator.ExecuteForTaskAsync(
            _dbFactory,
            command.TaskId,
            null,
            async (db, task, token) =>
            {
                if (command.Actor.ProjectId != task.ProjectId)
                    return Result.Forbidden<TaskVersionImpactDto>();

                var session = await db.PipelineSessions.FirstOrDefaultAsync(
                    item => item.Id == reviewSessionId
                        && item.TaskId == task.Id
                        && item.ProjectId == task.ProjectId
                        && item.Role == PipelineRole.Review
                        && (item.Status == SessionStatus.Active || item.Status == SessionStatus.WaitingForUser),
                    token);
                if (session is null)
                    return Result.Forbidden<TaskVersionImpactDto>(
                        "The supplied Reviewer session is not active for this task.");

                if (task.VersionImpact is null)
                    return Result.Failure<TaskVersionImpactDto>(
                        "The Actor has not declared version impact for this task.", ErrorKind.Conflict);
                if (command.ExpectedRevision < 1 || command.ExpectedRevision != task.VersionImpactRevision)
                    return Result.Failure<TaskVersionImpactDto>(
                        "Version impact changed since it was reviewed. Read it again and retry.", ErrorKind.Conflict);

                task.ReviewVersionImpact(command.Decision, command.Note, reviewSessionId);
                var orgId = await db.Projects.Where(project => project.Id == task.ProjectId)
                    .Select(project => (Guid?)project.OrgId).FirstOrDefaultAsync(token);
                _auditWriter.Stage(db, AuditEventFactory.ForActor(
                    command.Actor,
                    command.Decision == "Confirmed"
                        ? "task.version_impact.confirmed"
                        : "task.version_impact.challenged",
                    "TaskVersionImpact",
                    task.Id.ToString("D"),
                    orgId,
                    task.ProjectId,
                    detailsJson: JsonSerializer.Serialize(new
                    {
                        previousState = task.VersionImpact ?? "Unknown",
                        newState = command.Decision,
                        reviewSessionId = reviewSessionId.ToString("D"),
                        count = task.VersionImpactRevision
                    })));
                try
                {
                    await db.SaveChangesAsync(token);
                }
                catch (DbUpdateConcurrencyException)
                {
                    return Result.Failure<TaskVersionImpactDto>(
                        "Version impact changed concurrently. Read it again and retry.", ErrorKind.Conflict);
                }
                catch (InvalidOperationException exception)
                {
                    return Result.Failure<TaskVersionImpactDto>(exception.Message, ErrorKind.Conflict);
                }
                return Result.Ok(GetTaskVersionImpactHandler.Map(task));
            },
            ct);
    }
}

