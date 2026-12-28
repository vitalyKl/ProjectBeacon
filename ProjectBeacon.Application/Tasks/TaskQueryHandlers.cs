namespace ProjectBeacon.Application.Tasks;

using Application.Common;
using Application.Authorization;
using Domain.Entities.Projects;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Loads one task with comments and dependencies.
/// </summary>
public class GetTaskHandler : ICommandHandler<GetTaskCommand, Result<TaskItemDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetTaskHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<TaskItemDto>> HandleAsync(GetTaskCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var projectId = await db.Tasks.AsNoTracking()
            .Where(item => item.Id == command.Request.TaskId
                && (command.Request.ProjectId == null || item.ProjectId == command.Request.ProjectId))
            .Select(item => (Guid?)item.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (projectId is null)
            return Result.Failure<TaskItemDto>("Task not found.", ErrorKind.NotFound);

        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Task, AuthAction.Read,
            projectId: projectId.Value, ct: ct);
        if (!permission.Success)
            return Result.Failure<TaskItemDto>(permission);

        var query = db.Tasks
            .Include(t => t.Comments)
            .Include(t => t.Dependencies)
            .AsQueryable();
        if (command.Request.ProjectId is Guid requestedProjectId)
            query = query.Where(t => t.ProjectId == requestedProjectId);

        var task = await query.FirstOrDefaultAsync(t => t.Id == command.Request.TaskId, ct);

        if (task is null)
            return Result.Failure<TaskItemDto>("Task not found.", ErrorKind.NotFound);

        return Result.Ok(new TaskItemDto(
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
            task.Comments.Select(c => new TaskCommentDto(c.Id, c.Content, c.UserId, c.CreatedAt, c.UpdatedAt)).ToList(),
            task.Dependencies.Select(d => d.DependentTaskId).ToList(),
            task.ContentRevision,
            task.HotfixSourceReleaseId,
            task.HotfixDeployedSha,
            task.HotfixTargetBranch,
            task.HotfixRequestId,
            task.ForwardPortOfTaskId));
    }
}
/// <summary>
/// Lists tasks on a project. An optional status filter uses Todo, InProgress, or Done.
/// </summary>
public class ListProjectTasksHandler : ICommandHandler<ListProjectTasksCommand, Result<IList<TaskItemDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ListProjectTasksHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<IList<TaskItemDto>>> HandleAsync(ListProjectTasksCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Task, AuthAction.Read,
            projectId: command.Request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<IList<TaskItemDto>>(permission);

        var tasks = await db.Tasks
            .Where(t => t.ProjectId == command.Request.ProjectId)
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.CreatedAt)
            .ToListAsync(ct);

        var result = tasks.Select(t => new TaskItemDto(
            t.Id, t.Title, t.Description, t.Status.ToString(),
            t.Priority, t.Type,
            t.Status == TaskItemStatus.InProgress ? t.SubStage : null,
            t.ProjectId, t.LabelId, t.MilestoneId, t.ReviewNotes,
            t.CreatedAt, t.CompletedAt, [], [], t.ContentRevision,
            t.HotfixSourceReleaseId, t.HotfixDeployedSha, t.HotfixTargetBranch,
            t.HotfixRequestId, t.ForwardPortOfTaskId));

        return Result.Ok((IList<TaskItemDto>)result.ToList());
    }
}
/// <summary>
/// Lists a project's tasks in one status. An unknown status returns an empty list.
/// </summary>
public class ListTasksByStatusHandler : ICommandHandler<ListTasksByStatusCommand, Result<IList<TaskItemDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ListTasksByStatusHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<IList<TaskItemDto>>> HandleAsync(ListTasksByStatusCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Task, AuthAction.Read,
            projectId: command.Request.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<IList<TaskItemDto>>(permission);

        if (!Enum.TryParse<TaskItemStatus>(command.Request.Status, ignoreCase: true, out var status))
            return Result.Ok((IList<TaskItemDto>)new List<TaskItemDto>());

        var tasks = await db.Tasks
            .Where(t => t.ProjectId == command.Request.ProjectId && t.Status == status)
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.CreatedAt)
            .ToListAsync(ct);

        var result = tasks.Select(t => new TaskItemDto(
            t.Id, t.Title, t.Description, t.Status.ToString(),
            t.Priority, t.Type,
            t.Status == TaskItemStatus.InProgress ? t.SubStage : null,
            t.ProjectId, t.LabelId, t.MilestoneId, t.ReviewNotes,
            t.CreatedAt, t.CompletedAt, [], [],
            t.ContentRevision,
            t.HotfixSourceReleaseId,
            t.HotfixDeployedSha,
            t.HotfixTargetBranch,
            t.HotfixRequestId,
            t.ForwardPortOfTaskId));

        return Result.Ok((IList<TaskItemDto>)result.ToList());
    }
}
