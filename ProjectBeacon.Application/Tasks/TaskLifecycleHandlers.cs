namespace ProjectBeacon.Application.Tasks;

using Application.Common;
using Application.Authorization;
using Application.Releases;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Creates a task. Label and milestone, when set, must belong to the project.
/// </summary>
public class CreateTaskHandler : ICommandHandler<CreateTaskCommand, Result<TaskItemDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuthorizationService _authorization;

    public CreateTaskHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null)
    {
    }

    public CreateTaskHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, new ContentWriter(), authorization)
    {
    }

    public CreateTaskHandler(IBeaconDbFactory dbFactory, ContentWriter contentWriter)
        : this(dbFactory, contentWriter, null)
    {
    }

    public CreateTaskHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<TaskItemDto>> HandleAsync(CreateTaskCommand command, CancellationToken ct = default)
    {
        return await ReleaseScopeMutationCoordinator.ExecuteForProjectAsync(
            _dbFactory,
            command.Request.ProjectId,
            [command.Request.MilestoneId],
            async (db, token) =>
            {
                var permission = await _authorization.CanAsync(
                    db, command.Actor, ResourceType.Task, AuthAction.Create,
                    projectId: command.Request.ProjectId, ct: token);
                if (!permission.Success)
                    return Result.Failure<TaskItemDto>(permission);

                var projectExists = await db.Projects.AnyAsync(p => p.Id == command.Request.ProjectId, token);
                if (!projectExists)
                    return Result.Failure<TaskItemDto>("Project not found.");

                Guid? labelId = command.Request.LabelId;
                if (labelId is not null)
                {
                    var labelExists = await db.Labels.AnyAsync(
                        label => label.Id == labelId && label.ProjectId == command.Request.ProjectId, token);
                    if (!labelExists)
                        return Result.Failure<TaskItemDto>("Label not found.");
                }
                else if (!string.IsNullOrWhiteSpace(command.Request.Path))
                {
                    var labels = await db.Labels
                        .Include(label => label.Paths)
                        .Where(label => label.ProjectId == command.Request.ProjectId)
                        .ToListAsync(token);
                    labelId = AutoLabel.Match(labels, command.Request.Path)?.Id;
                }

                if (command.Request.MilestoneId is not null)
                {
                    var milestoneExists = await db.Milestones.AnyAsync(
                        milestone => milestone.Id == command.Request.MilestoneId
                            && milestone.ProjectId == command.Request.ProjectId, token);
                    if (!milestoneExists)
                        return Result.Failure<TaskItemDto>("Milestone not found.");
                }

                var task = Domain.Entities.Tasks.TaskItem.Create(
                    command.Request.Title,
                    command.Request.ProjectId,
                    command.Request.Priority,
                    command.Request.Type,
                    command.Request.Description);
                task.AssignLabel(labelId);
                task.SetMilestone(command.Request.MilestoneId);

                db.Tasks.Add(task);
                if (command.Actor.UserId is { } actorId && actorId != Guid.Empty)
                    await TaskKindCopy.CopyOntoTaskAsync(db, task, actorId, command.Request.KindId, token);
                var attribution = ContentAttribution.FromActor(command.Actor);
                var saved = await _contentWriter.SaveAsync(
                    db, task, attribution.Type ?? "System", attribution.Id, token);
                if (!saved.Success)
                    return Result.Failure<TaskItemDto>(
                        saved.Error ?? "Task content revision conflict.", saved.Kind);

                return Result.Ok(MapToDto(task));
            },
            ct);
    }

    private static TaskItemDto MapToDto(TaskItem task) =>
        new(
            task.Id,
            task.Title,
            task.Description,
            task.Status.ToString(),
            task.Priority,
            task.Type,
            task.Status == TaskItemStatus.InProgress ? task.SubStage : null,
            task.ProjectId,
            task.LabelId,
            task.MilestoneId,
            task.ReviewNotes,
            task.CreatedAt,
            task.CompletedAt,
            [],
            [],
            task.ContentRevision,
            task.HotfixSourceReleaseId,
            task.HotfixDeployedSha,
            task.HotfixTargetBranch,
            task.HotfixRequestId,
            task.ForwardPortOfTaskId);
}
/// <summary>
/// Updates a task title, description, priority, type, label, or milestone. Description edits require the caller's expected content revision; state transitions use the separate StateRevision.
/// </summary>
public class UpdateTaskHandler : ICommandHandler<UpdateTaskCommand, Result<TaskItemDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuthorizationService _authorization;

    public UpdateTaskHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null)
    {
    }

    public UpdateTaskHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, new ContentWriter(), authorization)
    {
    }

    public UpdateTaskHandler(IBeaconDbFactory dbFactory, ContentWriter contentWriter)
        : this(dbFactory, contentWriter, null)
    {
    }

    public UpdateTaskHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<TaskItemDto>> HandleAsync(UpdateTaskCommand command, CancellationToken ct = default)
    {
        return await ReleaseScopeMutationCoordinator.ExecuteForTaskAsync(
            _dbFactory,
            command.Request.TaskId,
            [command.Request.MilestoneId],
            async (db, task, token) =>
            {
                var permission = await _authorization.CanAsync(
                    db, command.Actor, ResourceType.Task, AuthAction.Update,
                    projectId: task.ProjectId, ct: token);
                if (!permission.Success)
                    return Result.Failure<TaskItemDto>(permission);

                if (command.Request.LabelId is not null)
                {
                    var labelExists = await db.Labels.AnyAsync(
                        label => label.Id == command.Request.LabelId && label.ProjectId == task.ProjectId, token);
                    if (!labelExists)
                        return Result.Failure<TaskItemDto>("Label not found.");
                }

                if (command.Request.MilestoneId is not null)
                {
                    var milestoneExists = await db.Milestones.AnyAsync(
                        milestone => milestone.Id == command.Request.MilestoneId
                            && milestone.ProjectId == task.ProjectId, token);
                    if (!milestoneExists)
                        return Result.Failure<TaskItemDto>("Milestone not found.");
                }

                var contentChanged = command.Request.Description is not null
                    && !string.Equals(task.Description, command.Request.Description, StringComparison.Ordinal);
                if (contentChanged && command.Request.ExpectedContentRevision != task.ContentRevision)
                    return Result.Failure<TaskItemDto>(
                        "Task content revision conflict. Reload the task before saving.",
                        ErrorKind.Conflict);

                task.Update(command.Request.Title, command.Request.Description,
                    command.Request.Priority, command.Request.Type);
                task.AssignLabel(command.Request.LabelId);
                task.SetMilestone(command.Request.MilestoneId);

                if (contentChanged)
                {
                    var attribution = ContentAttribution.FromActor(command.Actor);
                    var saved = await _contentWriter.SaveAsync(
                        db, task, attribution.Type ?? "System", attribution.Id, token);
                    if (!saved.Success)
                        return Result.Failure<TaskItemDto>(
                            saved.Error ?? "Task content revision conflict.", saved.Kind);
                }
                else
                {
                    try
                    {
                        await db.SaveChangesAsync(token);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        return Result.Failure<TaskItemDto>(
                            "Task changed while saving. Reload before retrying.",
                            ErrorKind.Conflict);
                    }
                }

                return Result.Ok(MapToDto(task));
            },
            ct);
    }

    private static TaskItemDto MapToDto(TaskItem task) =>
        new(
            task.Id,
            task.Title,
            task.Description,
            task.Status.ToString(),
            task.Priority,
            task.Type,
            task.Status == TaskItemStatus.InProgress ? task.SubStage : null,
            task.ProjectId,
            task.LabelId,
            task.MilestoneId,
            task.ReviewNotes,
            task.CreatedAt,
            task.CompletedAt,
            [],
            [],
            task.ContentRevision,
            task.HotfixSourceReleaseId,
            task.HotfixDeployedSha,
            task.HotfixTargetBranch,
            task.HotfixRequestId,
            task.ForwardPortOfTaskId);
}
/// <summary>
/// Deletes a task.
/// </summary>
public class DeleteTaskHandler : ICommandHandler<DeleteTaskCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuthorizationService _authorization;

    public DeleteTaskHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null)
    {
    }

    public DeleteTaskHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, new ContentWriter(), authorization)
    {
    }

    public DeleteTaskHandler(IBeaconDbFactory dbFactory, ContentWriter contentWriter)
        : this(dbFactory, contentWriter, null)
    {
    }

    public DeleteTaskHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result> HandleAsync(DeleteTaskCommand command, CancellationToken ct = default)
    {
        var result = await ReleaseScopeMutationCoordinator.ExecuteForTaskAsync(
            _dbFactory,
            command.Request.TaskId,
            null,
            async (db, task, token) =>
            {
                var permission = await _authorization.CanAsync(
                    db, command.Actor, ResourceType.Task, AuthAction.Delete,
                    projectId: task.ProjectId, ct: token);
                if (!permission.Success)
                    return Result.Failure<bool>(permission);

                // Task-scoped context is project knowledge, not disposable task metadata.
                // Keep its target alive until the context is explicitly removed or re-scoped.
                var hasScopedContext = await db.ContextSections.IgnoreQueryFilters()
                    .AnyAsync(section => section.ProjectId == task.ProjectId && section.TaskId == task.Id, token);
                if (hasScopedContext)
                    return Result.Failure<bool>(
                        "This task is referenced by project context. Re-scope or remove those context sections before deleting the task.",
                        ErrorKind.Conflict);

                if (await PipelineSupport.HasRunningReviewCheckCommandAsync(
                    db, task.ProjectId, task.Id, token))
                    return Result.Failure<bool>(
                        "A review check is still running on the workstation. Wait for it to finish or for command recovery before deleting the task.",
                        ErrorKind.Conflict);

                if (await PipelineSupport.HasRunningPipelineCommandForTaskAsync(
                    db, task.ProjectId, task.Id, token))
                    return Result.Failure<bool>(
                        "A Pipeline agent command is still running on the workstation. Wait for its stop acknowledgement or command recovery before deleting the task.",
                        ErrorKind.Conflict);

                if (await db.ChatSessions.IgnoreQueryFilters().AnyAsync(
                    chat => chat.ProjectId == task.ProjectId
                        && chat.TaskId == task.Id
                        && chat.Status == ChatSessionStatus.Streaming,
                    token))
                    return Result.Failure<bool>(
                        "An interactive chat bound to this task is still running. Wait for it to finish or abort it before deleting the task.",
                        ErrorKind.Conflict);

                // Deleting a dependency target also removes dependency rows from other tasks.
                // Those referencing tasks may be inside a frozen Candidate even when the
                // deleted task itself is not assigned to a release milestone.
                var dependentMilestoneIds = await db.TaskDependencies
                    .Where(dependency => dependency.DependentTaskId == task.Id && dependency.TaskId != task.Id)
                    .Join(db.Tasks,
                        dependency => dependency.TaskId,
                        dependentTask => dependentTask.Id,
                        (dependency, dependentTask) => dependentTask.MilestoneId)
                    .ToArrayAsync(token);
                var dependencyBlock = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
                    db, task.ProjectId, new Guid?[] { task.MilestoneId }.Concat(dependentMilestoneIds), token);
                if (dependencyBlock is not null)
                    return Result.Failure<bool>(dependencyBlock, ErrorKind.Conflict);

                var sessions = await db.PipelineSessions.IgnoreQueryFilters()
                    .Where(session => session.ProjectId == task.ProjectId && session.TaskId == task.Id)
                    .ToListAsync(token);
                foreach (var session in sessions.Where(session =>
                    session.Status is SessionStatus.Ready or SessionStatus.Active or SessionStatus.WaitingForUser))
                    session.Close();

                await db.SaveChangesAsync(token);
                await PipelineSupport.CancelPipelineCommandsAsync(
                    db, task.ProjectId, sessions.Select(session => session.Id).ToArray(), token);
                await PipelineSupport.CancelReviewCheckCommandsAsync(db, task.ProjectId, task.Id, token);

                // A Pending command may be claimed between the initial preflight and the
                // guarded cancellation. Roll back deletion if that race produced a Running
                // command, preserving the session and ReviewRun rows for completion/recovery.
                if (await PipelineSupport.HasRunningReviewCheckCommandAsync(db, task.ProjectId, task.Id, token)
                    || await PipelineSupport.HasRunningPipelineCommandForTaskAsync(db, task.ProjectId, task.Id, token))
                    return Result.Failure<bool>(
                        "A workstation command became Running while deleting the task. No task data was removed; wait for its completion or recovery and retry.",
                        ErrorKind.Conflict);

                // These records are indexed by task but intentionally have no cascade FK.
                var phases = await db.TaskPhases.IgnoreQueryFilters()
                    .Where(phase => phase.ProjectId == task.ProjectId && phase.TaskId == task.Id)
                    .ToListAsync(token);
                var taskSteps = await db.TaskSteps.IgnoreQueryFilters()
                    .Where(step => step.ProjectId == task.ProjectId && step.TaskId == task.Id)
                    .ToListAsync(token);
                var reviewRuns = await db.ReviewRuns.IgnoreQueryFilters()
                    .Where(run => run.ProjectId == task.ProjectId && run.TaskId == task.Id)
                    .ToListAsync(token);
                var evalRuns = await db.EvalRuns.IgnoreQueryFilters()
                    .Where(run => run.ProjectId == task.ProjectId && run.TaskId == task.Id)
                    .ToListAsync(token);
                var dependencies = await db.TaskDependencies.IgnoreQueryFilters()
                    .Where(dependency => dependency.TaskId == task.Id
                        || dependency.DependentTaskId == task.Id)
                    .ToListAsync(token);

                db.TaskPhases.RemoveRange(phases);
                db.TaskSteps.RemoveRange(taskSteps);
                db.ReviewRuns.RemoveRange(reviewRuns);
                db.EvalRuns.RemoveRange(evalRuns);
                db.TaskDependencies.RemoveRange(dependencies);
                task.MarkContentDeleted();
                var attribution = ContentAttribution.FromActor(command.Actor);
                _contentWriter.AddVersion(
                    db, task, attribution.Type ?? "System", attribution.Id, deleted: true);
                db.Tasks.Remove(task);
                await db.SaveChangesAsync(token);
                return Result.Ok(true);
            },
            ct);

        return result.Success
            ? Result.Ok()
            : Result.Failure(result.Error ?? "Task delete conflict.", result.Kind);
    }
}
/// <summary>
/// Sets the in-progress sub-stage. The domain rejects the change unless the task is InProgress.
/// </summary>
public class ChangeSubStageHandler : ICommandHandler<ChangeSubStageCommand, Result<TaskItemDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ChangeSubStageHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<TaskItemDto>> HandleAsync(ChangeSubStageCommand command, CancellationToken ct = default)
    {
        return await ReleaseScopeMutationCoordinator.ExecuteForTaskAsync(
            _dbFactory,
            command.Request.TaskId,
            null,
            async (db, task, token) =>
            {
                var permission = await _authorization.CanAsync(
                    db, command.Actor, ResourceType.Task, AuthAction.Update,
                    projectId: task.ProjectId, ct: token);
                if (!permission.Success)
                    return Result.Failure<TaskItemDto>(permission);

                // Unguarded by design: this writer never touches StateRevision, so it cannot
                // create a second finish-work winner. Under a race with finish_work it may leave
                // a stale sub-stage on a Done task; the DTO hides sub-stage unless InProgress.
                try
                {
                    task.MoveToSubStage(command.Request.SubStage);
                }
                catch (InvalidOperationException exception)
                {
                    return Result.Failure<TaskItemDto>(exception.Message);
                }

                await db.SaveChangesAsync(token);
                return Result.Ok(MapToDto(task));
            },
            ct);
    }

    private static TaskItemDto MapToDto(TaskItem task) =>
        new(
            task.Id, task.Title, task.Description, task.Status.ToString(), task.Priority, task.Type,
            task.Status == TaskItemStatus.InProgress ? task.SubStage : null,
            task.ProjectId, task.LabelId, task.MilestoneId, task.ReviewNotes,
            task.CreatedAt, task.CompletedAt, [], [], task.ContentRevision);
}
/// <summary>
/// Saves review notes. The domain rejects an empty note; content edits require the caller's expected content revision.
/// </summary>
public class AddReviewNotesHandler : ICommandHandler<AddReviewNotesCommand, Result<TaskItemDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuthorizationService _authorization;

    public AddReviewNotesHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null)
    {
    }

    public AddReviewNotesHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, new ContentWriter(), authorization)
    {
    }

    public AddReviewNotesHandler(IBeaconDbFactory dbFactory, ContentWriter contentWriter)
        : this(dbFactory, contentWriter, null)
    {
    }

    public AddReviewNotesHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<TaskItemDto>> HandleAsync(AddReviewNotesCommand command, CancellationToken ct = default)
    {
        return await ReleaseScopeMutationCoordinator.ExecuteForTaskAsync(
            _dbFactory,
            command.Request.TaskId,
            null,
            async (db, task, token) =>
            {
                var permission = await _authorization.CanAsync(
                    db, command.Actor, ResourceType.Task, AuthAction.Update,
                    projectId: task.ProjectId, ct: token);
                if (!permission.Success)
                    return Result.Failure<TaskItemDto>(permission);

                var contentChanged = !string.Equals(
                    task.ReviewNotes, command.Request.ReviewNotes, StringComparison.Ordinal);
                if (contentChanged && command.Request.ExpectedContentRevision != task.ContentRevision)
                    return Result.Failure<TaskItemDto>(
                        "Task content revision conflict. Reload before saving review notes.",
                        ErrorKind.Conflict);

                try
                {
                    task.SetReviewNotes(command.Request.ReviewNotes);
                }
                catch (ArgumentException exception)
                {
                    return Result.Failure<TaskItemDto>(exception.Message);
                }

                if (contentChanged)
                {
                    var attribution = ContentAttribution.FromActor(command.Actor);
                    var saved = await _contentWriter.SaveAsync(
                        db, task, attribution.Type ?? "System", attribution.Id, token);
                    if (!saved.Success)
                        return Result.Failure<TaskItemDto>(
                            saved.Error ?? "Task review note revision conflict.", saved.Kind);
                }
                else
                {
                    try
                    {
                        await db.SaveChangesAsync(token);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        return Result.Failure<TaskItemDto>(
                            "Task changed while saving. Reload before retrying.",
                            ErrorKind.Conflict);
                    }
                }

                return Result.Ok(MapToDto(task));
            },
            ct);
    }

    private static TaskItemDto MapToDto(TaskItem task) =>
        new(
            task.Id, task.Title, task.Description, task.Status.ToString(), task.Priority, task.Type,
            task.Status == TaskItemStatus.InProgress ? task.SubStage : null,
            task.ProjectId, task.LabelId, task.MilestoneId, task.ReviewNotes,
            task.CreatedAt, task.CompletedAt, [], [], task.ContentRevision,
            task.HotfixSourceReleaseId, task.HotfixDeployedSha, task.HotfixTargetBranch,
            task.HotfixRequestId, task.ForwardPortOfTaskId);
}

