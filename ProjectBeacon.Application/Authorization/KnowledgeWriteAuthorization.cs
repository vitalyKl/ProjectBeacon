namespace ProjectBeacon.Application.Authorization;

using Application.Common;
using Application.Persistence;
using Application.Tasks;
using Domain.Common;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Allows project members to propose knowledge and permits only an active, task-pinned
/// Actor harness to submit agent proposals. It never grants project-wide token write access.
/// </summary>
internal static class KnowledgeWriteAuthorization
{
    public static async Task<Result> CanWriteAsync(
        IBeaconDb db,
        IAuthorizationService authorization,
        ActorContext actor,
        ResourceType resource,
        AuthAction action,
        Guid projectId,
        string requiredMcpTool,
        CancellationToken ct)
    {
        if (actor.IsHuman)
            return await authorization.CanAsync(db, actor, resource, action, projectId: projectId, ct: ct);

        if (!actor.IsApiToken
            || actor.ProjectId != projectId
            || !actor.Capabilities.HasFlag(ApiTokenCapability.ContextRead)
            || actor.PipelineRole != PipelineRole.Actor
            || actor.PipelineTaskId is not { } taskId
            || actor.PipelineSubtaskId is not { } subtaskId
            || string.IsNullOrWhiteSpace(requiredMcpTool))
            return Result.Forbidden(
                "Knowledge writes require a project-bound ContextRead token from the active Actor session.");

        var task = await db.Tasks.FirstOrDefaultAsync(
            item => item.Id == taskId && item.ProjectId == projectId, ct);
        if (task is null)
            return Result.Forbidden();

        var subtask = await db.Subtasks.AsNoTracking().FirstOrDefaultAsync(item =>
            item.Id == subtaskId
            && item.TaskId == taskId
            && item.ProjectId == projectId
            && item.Status == SubtaskStatus.InProgress, ct);
        if (subtask is null
            || !subtask.AllowedMcpTools.Contains(requiredMcpTool, StringComparer.Ordinal))
            return Result.Forbidden(
                $"The active Actor subtask is not granted the '{requiredMcpTool}' knowledge tool.");

        if ((requiredMcpTool is McpToolNames.ContextCreateDraft
                or McpToolNames.ConstraintPropose
                or McpToolNames.DecisionPropose)
            && !string.Equals(
                subtask.ProfileKey,
                "knowledge-curator",
                StringComparison.OrdinalIgnoreCase))
            return Result.Forbidden(
                "Context draft, Decision and Constraint submissions require the knowledge-curator profile.");

        // ContextRead is a read capability at the authorization layer. The write
        // permission for this Actor is the separate exact MCP grant above, plus
        // SessionDrive and the active task/subtask/session tuple below.
        var contextPermission = await authorization.CanAsync(
            db, actor, ResourceType.Context, AuthAction.Read,
            projectId: projectId, ct: ct);
        if (!contextPermission.Success)
            return contextPermission;

        return await PipelineExecutionAuthorization.CanDriveAsync(
            db, authorization, actor, task, PipelineRole.Actor, subtaskId, ct);
    }
}
