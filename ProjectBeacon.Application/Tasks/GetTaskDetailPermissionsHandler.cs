namespace ProjectBeacon.Application.Tasks;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Enums;

public sealed class GetTaskDetailPermissionsHandler(
    IBeaconDbFactory dbFactory,
    IAuthorizationService authorization)
{
    public async Task<Result<TaskDetailPermissionsDto>> HandleAsync(
        GetTaskDetailPermissionsQuery query,
        CancellationToken ct = default)
    {
        await using var db = dbFactory.CreateDbContext();

        var read = await authorization.CanAsync(
            db, query.Actor, ResourceType.Task, AuthAction.Read,
            projectId: query.ProjectId, ct: ct);
        if (!read.Success)
            return Result.Failure<TaskDetailPermissionsDto>(read);

        var deleteTask = await authorization.CanAsync(
            db, query.Actor, ResourceType.Task, AuthAction.Delete,
            projectId: query.ProjectId, ct: ct);
        var submitReviewVerdict = await authorization.CanAsync(
            db, query.Actor, ResourceType.Project, AuthAction.Administer,
            projectId: query.ProjectId, ct: ct);
        var manageTaskSteps = await authorization.CanAsync(
            db, query.Actor, ResourceType.TaskStep, AuthAction.Update,
            projectId: query.ProjectId, ct: ct);
        var uploadAttachments = await authorization.CanAsync(
            db, query.Actor, ResourceType.Task, AuthAction.Update,
            projectId: query.ProjectId, ct: ct);

        return Result.Ok(new TaskDetailPermissionsDto(
            deleteTask.Success,
            submitReviewVerdict.Success,
            manageTaskSteps.Success,
            uploadAttachments.Success));
    }
}
