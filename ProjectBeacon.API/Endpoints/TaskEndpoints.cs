namespace ProjectBeacon.API.Endpoints;

using ProjectBeacon.API;

using Application.Common;
using Application.Context;
using Application.Tasks;
using Application.Projects; // ClaimTaskHandler
using Application.Persistence;
using Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProjectBeacon.API.Auth;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Task board HTTP endpoints.
/// </summary>
public static class TaskEndpoints
{
    /// <summary>
    /// Maps <c>GET /v1/projects/{projectId:guid}/tasks</c>, <c>GET /v1/projects/{projectId:guid}/tasks/{taskId:guid}</c>, <c>GET /v1/tasks/{taskId:guid}</c>, and <c>GET /v1/tasks/{taskId:guid}/steps</c> with <c>RequireHumanOrApiToken(ApiTokenCapability.TaskRead)</c>.
    /// Maps <c>POST /v1/projects/{projectId:guid}/tasks</c>, <c>PUT /v1/projects/{projectId:guid}/tasks/{taskId:guid}</c>, <c>PUT /v1/tasks/{taskId:guid}</c>, <c>DELETE /v1/projects/{projectId:guid}/tasks/{taskId:guid}</c>, <c>DELETE /v1/tasks/{taskId:guid}</c>, <c>PATCH /v1/projects/{projectId:guid}/tasks/{taskId:guid}/status</c>, <c>PATCH /v1/tasks/{taskId:guid}/status</c>, <c>PATCH /v1/projects/{projectId:guid}/tasks/{taskId:guid}/substage</c>, <c>PATCH /v1/tasks/{taskId:guid}/substage</c>, <c>PATCH /v1/projects/{projectId:guid}/tasks/{taskId:guid}/claim</c>, <c>PATCH /v1/tasks/{taskId:guid}/claim</c>, <c>POST /v1/projects/{projectId:guid}/tasks/{taskId:guid}/comments</c>, <c>POST /v1/tasks/{taskId:guid}/comments</c>, <c>PUT /v1/projects/{projectId:guid}/tasks/{taskId:guid}/dependencies</c>, <c>PUT /v1/tasks/{taskId:guid}/dependencies</c>, <c>PATCH /v1/projects/{projectId:guid}/tasks/{taskId:guid}/review-notes</c>, <c>PATCH /v1/tasks/{taskId:guid}/review-notes</c>, <c>POST /v1/tasks/{taskId:guid}/steps</c>, <c>PATCH /v1/steps/{stepId:guid}</c>, and <c>DELETE /v1/steps/{stepId:guid}</c> with <c>RequireHumanOrApiToken(ApiTokenCapability.TaskWrite)</c>. Task deletion requires a human user.
    /// </summary>
    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/projects/{projectId:guid}/tasks", CreateTask).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPut("/v1/projects/{projectId:guid}/tasks/{taskId:guid}", UpdateTask).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPut("/v1/tasks/{taskId:guid}", UpdateTask).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapDelete("/v1/projects/{projectId:guid}/tasks/{taskId:guid}", DeleteTask).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapDelete("/v1/tasks/{taskId:guid}", DeleteTask).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/projects/{projectId:guid}/tasks", ListTasks).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskRead);
        app.MapGet("/v1/projects/{projectId:guid}/tasks/{taskId:guid}", GetTaskInProject).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskRead);
        app.MapGet("/v1/tasks/{taskId:guid}", GetTask).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskRead);
        app.MapGet("/v1/projects/{projectId:guid}/tasks/{taskId:guid}/content-versions", ListTaskContentVersions)
            .RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskRead);
        app.MapPost("/v1/projects/{projectId:guid}/tasks/{taskId:guid}/content-versions/{versionId:guid}/restore", RestoreTaskContentVersion)
            .RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPatch("/v1/projects/{projectId:guid}/tasks/{taskId:guid}/status", ChangeStatusInProject).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPatch("/v1/tasks/{taskId:guid}/status", ChangeStatus).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPatch("/v1/projects/{projectId:guid}/tasks/{taskId:guid}/substage", ChangeSubStage).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPatch("/v1/tasks/{taskId:guid}/substage", ChangeSubStage).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPatch("/v1/projects/{projectId:guid}/tasks/{taskId:guid}/claim", ClaimTask).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPatch("/v1/tasks/{taskId:guid}/claim", ClaimTask).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPost("/v1/projects/{projectId:guid}/tasks/{taskId:guid}/comments", AddComment).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPost("/v1/tasks/{taskId:guid}/comments", AddComment).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPut("/v1/projects/{projectId:guid}/tasks/{taskId:guid}/dependencies", SetDependencies).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPut("/v1/tasks/{taskId:guid}/dependencies", SetDependencies).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPatch("/v1/projects/{projectId:guid}/tasks/{taskId:guid}/review-notes", AddReviewNotes).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPatch("/v1/tasks/{taskId:guid}/review-notes", AddReviewNotes).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapGet("/v1/tasks/{taskId:guid}/version-impact", GetVersionImpact).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskRead);
        app.MapPut("/v1/tasks/{taskId:guid}/version-impact", SetVersionImpact).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPost("/v1/tasks/{taskId:guid}/version-impact/review", ReviewVersionImpact).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapGet("/v1/tasks/{taskId:guid}/steps", ListSteps).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskRead);
        app.MapPost("/v1/tasks/{taskId:guid}/steps", AddStep).RequireAuthorization().DisableAntiforgery().RequireHumanOrApiToken(ApiTokenCapability.TaskWrite);
        app.MapPatch("/v1/steps/{stepId:guid}", ToggleStep).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapDelete("/v1/steps/{stepId:guid}", DeleteStep).RequireAuthorization().DisableAntiforgery().RequireHuman();

        return app;
    }

    private static async Task<IResult> CreateTask(
        Guid projectId,
        [FromBody] CreateTaskRequest request,
        HttpContext ctx,
        ICommandDispatcher dispatcher,
        CancellationToken ct)
    {
        if (projectId != request.ProjectId)
            return ProblemResults.Bad("ProjectId mismatch.");

        var result = await dispatcher.SendAsync<Result<TaskItemDto>>(
            new CreateTaskCommand(request, ctx.GetActor()), ct);

        return result.Success
            ? Results.Created($"/v1/projects/{projectId}/tasks/{result.Value!.Id}", MapTaskResponse(result.Value!))
            : result.FromResult();
    }

    private static async Task<IResult> ListTaskContentVersions(
        Guid projectId,
        Guid taskId,
        [FromQuery] int? limit,
        HttpContext ctx,
        ListContentVersionsHandler handler,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            projectId, ContentTargetKind.TaskDescription, taskId, ctx.GetActor(), limit ?? 50, ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> RestoreTaskContentVersion(
        Guid projectId,
        Guid taskId,
        Guid versionId,
        [FromBody] ContextEndpoints.RestoreContentVersionRequest request,
        HttpContext ctx,
        RestoreContentVersionHandler handler,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(new RestoreContentVersionCommand(
            projectId,
            versionId,
            request.ExpectedRevision,
            ctx.GetActor(),
            ContentTargetKind.TaskDescription,
            taskId), ct);

        return result.Success ? Results.Ok(result.Value) : result.FromResult(404);
    }

    private static async Task<IResult> UpdateTask(
        Guid taskId,
        [FromBody] UpdateTaskRequest request,
        HttpContext ctx,
        ICommandDispatcher dispatcher,
        CancellationToken ct)
    {
        if (taskId != request.TaskId)
            return ProblemResults.Bad("TaskId mismatch.");

        var result = await dispatcher.SendAsync<Result<TaskItemDto>>(new UpdateTaskCommand(request, ctx.GetActor()), ct);

        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult(404);
    }

    private static async Task<IResult> DeleteTask(
        Guid taskId,
        HttpContext ctx,
        ICommandDispatcher dispatcher,
        CancellationToken ct)
    {
        var result = await dispatcher.SendAsync<Result>(
            new DeleteTaskCommand(new DeleteTaskRequest(taskId), ctx.GetActor()), ct);

        return result.Success
            ? Results.NoContent()
            : result.FromResult(404);
    }

    private static async Task<IResult> ListTasks(Guid projectId, [FromQuery] string? status, HttpContext ctx, CancellationToken ct, ICommandDispatcher dispatcher)
    {
        var result = await dispatcher.SendAsync<Result<IList<TaskItemDto>>>(
            new ListProjectTasksCommand(new ListProjectTasksRequest(projectId), ctx.GetActor()), ct);

        if (!result.Success)
            return result.FromResult();

        var tasks = result.Value!;
        if (status is not null)
        {
            tasks = tasks.Where(t => t.Status.Equals(status, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return Results.Ok(tasks.Select(MapTaskResponse));
    }

    private static async Task<IResult> GetTask(Guid taskId, HttpContext ctx, ICommandDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.SendAsync<Result<TaskItemDto>>(
            new GetTaskCommand(new GetTaskRequest(taskId), ctx.GetActor()), ct);

        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult(404);
    }

    private static async Task<IResult> GetTaskInProject(Guid projectId, Guid taskId, HttpContext ctx, ICommandDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.SendAsync<Result<TaskItemDto>>(
            new GetTaskCommand(new GetTaskRequest(taskId, projectId), ctx.GetActor()), ct);

        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult(404);
    }

    private static async Task<IResult> ChangeStatus(Guid taskId, [FromBody] ChangeTaskStatusBody body, HttpContext ctx, ChangeTaskStatusHandler handler, CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new ChangeTaskStatusCommand(new ChangeTaskStatusRequest(taskId, body.Status), ctx.GetActor()), ct);
        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult();
    }

    private static async Task<IResult> ChangeStatusInProject(Guid projectId, Guid taskId, [FromBody] ChangeTaskStatusBody body, HttpContext ctx, ChangeTaskStatusHandler handler, CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new ChangeTaskStatusCommand(new ChangeTaskStatusRequest(taskId, body.Status, projectId), ctx.GetActor()), ct);
        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult();
    }

    /// <summary>JSON body for the task status PATCH routes.</summary>
    public record ChangeTaskStatusBody(TaskItemStatus Status);

    private static async Task<IResult> ChangeSubStage(Guid taskId, [FromBody] TaskSubStage subStage, HttpContext ctx, ChangeSubStageHandler handler, CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new ChangeSubStageCommand(new ChangeSubStageRequest(taskId, subStage), ctx.GetActor()), ct);

        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult();
    }

    private static async Task<IResult> ClaimTask(Guid projectId, Guid taskId, ITenantContext tenant, HttpContext ctx, ClaimTaskHandler handler, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var targetProject = projectId != Guid.Empty ? projectId : tenant.ProjectId ?? actor.ProjectId ?? Guid.Empty;
        var result = await handler.HandleAsync(
            new ClaimTaskCommand(new ClaimTaskRequest(taskId, Guid.Empty, targetProject), actor), ct);

        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult(404);
    }

    private static async Task<IResult> AddComment(Guid taskId, [FromBody] AddCommentRequest request, HttpContext ctx, AddCommentHandler handler)
    {
        if (taskId != request.TaskId)
            return ProblemResults.Bad("TaskId mismatch.");

        var result = await handler.HandleAsync(new AddCommentCommand(request, ctx.GetActor()));

        return result.Success
            ? Results.Created($"/v1/tasks/{taskId}/comments/{result.Value!.Id}", MapCommentResponse(result.Value!))
            : result.FromResult();
    }

    private static async Task<IResult> SetDependencies(Guid taskId, [FromBody] SetDependenciesRequest request, HttpContext ctx, SetDependenciesHandler handler, CancellationToken ct)
    {
        if (taskId != request.TaskId)
            return ProblemResults.Bad("TaskId mismatch.");

        var result = await handler.HandleAsync(new SetDependenciesCommand(request, ctx.GetActor()), ct);

        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult();
    }

    private static async Task<IResult> AddReviewNotes(
        Guid taskId,
        [FromBody] string reviewNotes,
        [FromHeader(Name = "If-Match")] int? expectedContentRevision,
        HttpContext ctx,
        AddReviewNotesHandler handler)
    {
        var result = await handler.HandleAsync(new AddReviewNotesCommand(
            new AddReviewNotesRequest(taskId, reviewNotes, expectedContentRevision), ctx.GetActor()));

        return result.Success
            ? Results.Ok(MapTaskResponse(result.Value!))
            : result.FromResult();
    }

    private static async Task<IResult> GetVersionImpact(
        Guid taskId, GetTaskVersionImpactHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var result = await handler.HandleAsync(taskId, ctx.GetActor(), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> SetVersionImpact(
        Guid taskId, [FromBody] SetVersionImpactBody body,
        SetTaskVersionImpactHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var result = await handler.HandleAsync(new SetTaskVersionImpactCommand(
            taskId, body.Impact, body.Rationale, body.ExpectedRevision, ctx.GetActor()), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    public sealed record SetVersionImpactBody(string Impact, string Rationale, int ExpectedRevision);

    private static async Task<IResult> ReviewVersionImpact(
        Guid taskId, [FromBody] ReviewVersionImpactBody body,
        ReviewTaskVersionImpactHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var role = Enum.TryParse<PipelineRole>(
            ctx.User.FindFirst("pipeline_role")?.Value, true, out var parsedRole)
                ? parsedRole
                : (PipelineRole?)null;
        var reviewSessionId = Guid.TryParse(
            ctx.User.FindFirst("pipeline_session_id")?.Value, out var parsedSessionId)
                ? parsedSessionId
                : (Guid?)null;
        var result = await handler.HandleAsync(new ReviewTaskVersionImpactCommand(
            taskId, body.Decision, body.Note, body.ExpectedRevision,
            reviewSessionId, role, ctx.GetActor()), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    public sealed record ReviewVersionImpactBody(string Decision, string Note, int ExpectedRevision);

    private static TaskItemDto MapTaskResponse(TaskItemDto dto) =>
        new(dto.Id, dto.Title, dto.Description, dto.Status, dto.Priority, dto.Type, dto.SubStage,
            dto.ProjectId, dto.LabelId, dto.MilestoneId, dto.ReviewNotes, dto.CreatedAt, dto.CompletedAt,
            dto.Comments, dto.Dependencies, dto.ContentRevision);

    private static TaskCommentDto MapCommentResponse(TaskCommentDto dto) =>
        new(dto.Id, dto.Content, dto.UserId, dto.CreatedAt, dto.UpdatedAt);

    private static async Task<IResult> ListSteps(Guid taskId, HttpContext ctx, ListTaskStepsHandler handler, CancellationToken ct)
    {
        var result = await handler.HandleAsync(new ListTaskStepsCommand(new ListTaskStepsRequest(taskId), ctx.GetActor()), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult(404);
    }

    /// <summary>JSON body for <c>POST /v1/tasks/{taskId:guid}/steps</c>.</summary>
    public record AddStepBody(string Title);

    private static async Task<IResult> AddStep(Guid taskId, [FromBody] AddStepBody body, HttpContext ctx, AddTaskStepHandler handler, CancellationToken ct)
    {
        var result = await handler.HandleAsync(new AddTaskStepCommand(new AddTaskStepRequest(taskId, body.Title), ctx.GetActor()), ct);
        return result.Success
            ? Results.Created($"/v1/steps/{result.Value!.Id}", result.Value)
            : result.FromResult();
    }

    /// <summary>JSON body for <c>PATCH /v1/steps/{stepId:guid}</c>.</summary>
    public record ToggleStepBody(bool Done);

    private static async Task<IResult> ToggleStep(Guid stepId, [FromBody] ToggleStepBody body, HttpContext ctx, ToggleTaskStepHandler handler, CancellationToken ct)
    {
        var result = await handler.HandleAsync(new ToggleTaskStepCommand(new ToggleTaskStepRequest(stepId, body.Done), ctx.GetActor()), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult(404);
    }

    private static async Task<IResult> DeleteStep(Guid stepId, HttpContext ctx, DeleteTaskStepHandler handler, CancellationToken ct)
    {
        var result = await handler.HandleAsync(new DeleteTaskStepCommand(new DeleteTaskStepRequest(stepId), ctx.GetActor()), ct);
        return result.Success ? Results.NoContent() : result.FromResult(404);
    }
}
