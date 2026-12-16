namespace ProjectBeacon.Application.Tasks;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Re-checks project execution permission and the server-pinned role/session scope
/// for short-lived pipeline harness actors at the Application boundary.
/// Manual project tokens have no pipeline role claims and are authorized by SessionDrive
/// plus their explicit project binding.
/// </summary>
internal static class PipelineExecutionAuthorization
{
    public static async Task<Result> CanDriveAsync(
        IBeaconDb db,
        IAuthorizationService authorization,
        ActorContext actor,
        TaskItem task,
        PipelineRole requiredHarnessRole,
        Guid? requiredSubtaskId,
        CancellationToken ct)
    {
        if (!actor.IsHuman && !actor.IsApiToken)
            return Result.Forbidden();

        var permission = await authorization.CanAsync(
            db, actor, ResourceType.Pipeline, AuthAction.Execute,
            projectId: task.ProjectId, ct: ct);
        if (!permission.Success)
            return permission;

        // Human actors and manual project tokens use normal project authorization.
        // Harness tokens are server-pinned and must match the exact task/session/role.
        if (!actor.IsApiToken || actor.PipelineRole is null)
            return Result.Ok();

        if (actor.PipelineRole != requiredHarnessRole
            || actor.PipelineTaskId != task.Id
            || actor.PipelineSubtaskId != requiredSubtaskId
            || actor.PipelineSessionId is not { } sessionId)
            return Result.Forbidden();

        var activeSession = await db.PipelineSessions.AsNoTracking().AnyAsync(session =>
            session.Id == sessionId
            && session.TaskId == task.Id
            && session.ProjectId == task.ProjectId
            && session.Role == requiredHarnessRole
            && session.SubtaskId == requiredSubtaskId
            && session.Status == SessionStatus.Active, ct);
        return activeSession ? Result.Ok() : Result.Forbidden();
    }

    /// <summary>
    /// Review verdicts are a governance action. Human callers must be Project/Org Owner/Admin,
    /// or hold an active, non-revoked human reviewer assignment for this exact task while
    /// remaining a project member (contract §10.8); machine callers must be a server-pinned
    /// Review token for this exact active task/session. General SessionDrive tokens and
    /// unassigned project Members cannot approve or reopen work. The assignment branch is
    /// re-evaluated on every verdict attempt inside the pipeline mutation coordinator, so a
    /// revocation lapses the right immediately.
    /// </summary>
    public static async Task<Result> CanSubmitReviewVerdictAsync(
        IBeaconDb db,
        IAuthorizationService authorization,
        ActorContext actor,
        TaskItem task,
        CancellationToken ct)
    {
        if (actor.IsHuman)
        {
            var management = await authorization.CanAsync(
                db, actor, ResourceType.Project, AuthAction.Administer,
                projectId: task.ProjectId, ct: ct);
            if (management.Success)
                return Result.Ok();

            if (actor.UserId is not { } reviewerUserId)
                return Result.Forbidden(
                    "A review verdict requires Project/Organization Owner/Admin, an active reviewer " +
                    "assignment for this task, or a task-scoped Review token.");

            var assigned = await db.TaskReviewerAssignments.AsNoTracking().AnyAsync(
                assignment => assignment.TaskId == task.Id
                    && assignment.ReviewerUserId == reviewerUserId
                    && assignment.RevokedAt == null, ct);
            if (!assigned)
                return Result.Forbidden(
                    "A review verdict requires Project/Organization Owner/Admin, an active reviewer " +
                    "assignment for this task, or a task-scoped Review token.");

            // The assignment only grants the right while the reviewer remains a member of the
            // task's project; losing membership lapses it even without an explicit revocation.
            var stillMember = await db.ProjectMembers.AsNoTracking().AnyAsync(
                member => member.ProjectId == task.ProjectId
                    && member.UserId == reviewerUserId, ct);
            return stillMember ? Result.Ok() : Result.Forbidden(
                "The reviewer assignment requires an active project membership.");
        }

        if (actor.IsApiToken && actor.PipelineRole == PipelineRole.Review)
        {
            return await CanDriveAsync(
                db, authorization, actor, task,
                PipelineRole.Review, requiredSubtaskId: null, ct);
        }

        return Result.Forbidden(
            "A review verdict requires Project/Organization Owner/Admin or a task-scoped Review token.");
    }

    /// <summary>
    /// Explicitly scopes trusted in-process queue dispatch to one project and task.
    /// Worker actors are never created from HTTP principals or accepted as general
    /// project actors by the authorization service.
    /// </summary>
    public static Result CanDispatchInternally(ActorContext actor, TaskItem task) =>
        actor.IsWorker
        && actor.ProjectId == task.ProjectId
        && actor.PipelineTaskId == task.Id
            ? Result.Ok()
            : Result.Forbidden();

    /// <summary>
    /// Authorizes a launch initiated by a human, a project-scoped SessionDrive token,
    /// the active Planner harness, or the internal task-scoped queue dispatcher.
    /// </summary>
    public static async Task<Result> CanLaunchAsync(
        IBeaconDb db,
        IAuthorizationService authorization,
        ActorContext actor,
        TaskItem task,
        PipelineSession session,
        CancellationToken ct)
    {
        if (session.TaskId != task.Id || session.ProjectId != task.ProjectId)
            return Result.Forbidden();

        if (actor.IsWorker)
            return session.Role is PipelineRole.Planner or PipelineRole.Actor
                ? CanDispatchInternally(actor, task)
                : Result.Forbidden();

        // The active Planner may auto-launch only the Review session it just created.
        // Actor and Reviewer harness tokens cannot launch other sessions.
        if (actor.IsApiToken && actor.PipelineRole is not null)
        {
            if (actor.PipelineRole != PipelineRole.Planner
                || session.Role != PipelineRole.Review)
                return Result.Forbidden();

            return await CanDriveAsync(
                db, authorization, actor, task, PipelineRole.Planner,
                requiredSubtaskId: null, ct);
        }

        return await CanManageLifecycleAsync(db, authorization, actor, task, ct);
    }

    /// <summary>
    /// Authorizes manual lifecycle operations initiated by a human or a project-scoped
    /// SessionDrive token. Short-lived harness tokens cannot manually retry sessions.
    /// </summary>
    public static async Task<Result> CanManageLifecycleAsync(
        IBeaconDb db,
        IAuthorizationService authorization,
        ActorContext actor,
        TaskItem task,
        CancellationToken ct)
    {
        if (!actor.IsHuman && !actor.IsApiToken)
            return Result.Forbidden();

        if (actor.IsApiToken && actor.PipelineRole is not null)
            return Result.Forbidden();

        return await authorization.CanAsync(
            db, actor, ResourceType.Pipeline, AuthAction.Execute,
            projectId: task.ProjectId, ct: ct);
    }
}
