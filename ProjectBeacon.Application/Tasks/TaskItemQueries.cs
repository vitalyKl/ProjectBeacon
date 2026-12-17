namespace ProjectBeacon.Application.Tasks;

using Application.Common;
using Application.Authorization;
/// <summary>
/// Fields for get task.
/// </summary>
public record GetTaskRequest(Guid TaskId, Guid? ProjectId = null);
/// <summary>
/// Command for get task.
/// </summary>
public record GetTaskCommand(GetTaskRequest Request, ActorContext Actor = default) : ICommand<Result<TaskItemDto>>;
/// <summary>
/// Fields for list project tasks.
/// </summary>
public record ListProjectTasksRequest(Guid ProjectId);
/// <summary>
/// Command for list project tasks.
/// </summary>
public record ListProjectTasksCommand(ListProjectTasksRequest Request, ActorContext Actor = default) : ICommand<Result<IList<TaskItemDto>>>;
/// <summary>
/// Fields for list tasks by status.
/// </summary>
public record ListTasksByStatusRequest(Guid ProjectId, string Status);
/// <summary>
/// Command for list tasks by status.
/// </summary>
public record ListTasksByStatusCommand(ListTasksByStatusRequest Request, ActorContext Actor = default) : ICommand<Result<IList<TaskItemDto>>>;

/// <summary>UI affordances derived from the same Application authorization policy as task commands.</summary>
public sealed record TaskDetailPermissionsDto(
    bool CanDeleteTask,
    bool CanSubmitReviewVerdict,
    bool CanManageTaskSteps,
    bool CanUploadAttachments);

/// <summary>Checks the permissions used by the task detail page for one project.</summary>
/// <remarks>
/// <paramref name="TaskId"/> is optional: when supplied, the review-verdict affordance is
/// resolved per task through the canonical verdict gate, so an assigned non-admin reviewer
/// sees the Approve/Reopen controls exactly when the handler would accept their verdict.
/// </remarks>
public sealed record GetTaskDetailPermissionsQuery(Guid ProjectId, ActorContext Actor, Guid? TaskId = null)
    : ICommand<Result<TaskDetailPermissionsDto>>;
