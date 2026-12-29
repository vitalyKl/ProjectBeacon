namespace ProjectBeacon.API.Endpoints;

using ProjectBeacon.API;

using Application.Agents;
using Application.Devices;
using Domain.Enums;
using Domain.Common;
using Microsoft.AspNetCore.Mvc;
using ProjectBeacon.API.Auth;

/// <summary>Workstation enrollment, heartbeat, command queue, per-device project roots, and AutoSync targets.</summary>
public static class DeviceEndpoints
{
    /// <summary>
    /// <c>RequireDevice</c> covers heartbeat, claim, complete, AutoSync target discovery, llama-swap config, and provider connections.
    /// Create, list, revoke, enqueue, and runtime attach are <c>RequireHuman</c>.
    /// </summary>
    public static IEndpointRouteBuilder MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/devices", CreateDevice).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/devices", ListDevices).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapDelete("/v1/devices/{id:guid}", RevokeDevice).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPost(ApiRoutes.DeviceHeartbeatRoute, Heartbeat).RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapGet(ApiRoutes.DeviceCommandsRoute, ClaimCommand).RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapPost(ApiRoutes.CommandCompleteRoute, CompleteCommand).RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapPost(ApiRoutes.CommandProgressRoute, ReportCommandProgress).RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapPost(ApiRoutes.CommandHarnessTokenRoute, IssueHarnessToken).RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapPost("/v1/devices/{id:guid}/commands", EnqueueCommand).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPost("/v1/projects/{projectId:guid}/git-sync", EnqueueGitSync).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/projects/{projectId:guid}/git-sync/{commandId:guid}", GetGitSyncCommand).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapDelete("/v1/projects/{projectId:guid}/git-sync/{commandId:guid}", CancelGitSync).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/commands/{id:guid}", GetCommand).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/projects/{projectId:guid}/runtimes", ListRuntimes).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/projects/{projectId:guid}/runtimes/{id:guid}/diagnostics", GetRuntimeDiagnostics).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPost("/v1/projects/{projectId:guid}/runtimes", AttachRuntime).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapDelete("/v1/projects/{projectId:guid}/runtimes/{id:guid}", DetachRuntime).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/devices/me/auto-sync-targets", GetAutoSyncTargets).RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapPost("/v1/devices/me/remote-landings/reconcile", ReconcileRemoteLanding)
            .RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapPost("/v1/devices/me/remote-landings/failure", ReportRemoteLandingFailure)
            .RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapPost("/v1/devices/me/remote-landings/status", ReportRemoteLandingStatus)
            .RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapGet("/v1/devices/me/tasks/{taskId:guid}/workspace-bootstrap", GetTaskWorkspaceBootstrap)
            .RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapGet("/v1/devices/me/llamaswap-config", GetModelRuntimeConfig).RequireAuthorization().DisableAntiforgery().RequireDevice();
        app.MapGet(ApiRoutes.DeviceProviderConnections, GetAgentProviderConnections).RequireAuthorization().DisableAntiforgery().RequireDevice();
        return app;
    }
    /// <summary>
    /// Body for enrolling a device: name and fingerprint.
    /// </summary>
    public record CreateDeviceBody(string Name, string Fingerprint);
    /// <summary>
    /// Body for a device heartbeat: optional probe JSON, workstation JSON, and process instance id.
    /// </summary>
    /// <summary>
    /// Body for queueing a device command. Kind is a WorkstationCommandKind name.
    /// </summary>
    public record EnqueueBody(WorkstationCommandKind Kind, string? PayloadJson, Guid? ProjectId);
    /// <summary>
    /// Body for finishing a device command: success, optional result JSON, optional error,
    /// and the claim generation the client received.
    /// </summary>
    /// <summary>Claim generation for which a short-lived harness token is requested.</summary>
    /// <summary>Progress snapshot reported by a device for the current command generation.</summary>
    /// <summary>
    /// Body for binding a project to a device and a local root.
    /// </summary>
    public record AttachRuntimeBody(Guid DeviceId, string LocalRoot);
    public record GitSyncBody(GitSyncMode Mode);

    private static async Task<IResult> CreateDevice(
        [FromBody] CreateDeviceBody body, CreateDeviceHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest(body.Name, body.Fingerprint, actor.UserId!.Value, Actor: actor)), ct);
        return result.Success
            ? Results.Created($"/v1/devices/{result.Value!.Id}", result.Value)
            : result.FromResult();
    }

    private static async Task<IResult> ListDevices(ListDevicesHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new ListDevicesCommand(new ListDevicesRequest(actor.UserId!.Value)), ct);
        return Results.Ok(result.Value);
    }

    private static async Task<IResult> RevokeDevice(
        Guid id, RevokeDeviceHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new RevokeDeviceCommand(new RevokeDeviceRequest(id, actor.UserId!.Value, actor)), ct);
        return result.Success ? Results.NoContent() : result.FromResult(404);
    }

    private static async Task<IResult> Heartbeat(
        [FromBody] WorkstationHeartbeatRequest? body, HeartbeatDeviceHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(actor.DeviceId!.Value, body?.ProbeJson, body?.WorkstationJson, body?.InstanceId)), ct);
        return result.Success ? Results.Ok(result.Value) : ProblemResults.Unauthorized();
    }

    private static async Task<IResult> ClaimCommand(
        ClaimNextCommandHandler handler, HttpContext ctx, int? wait, bool? controlOnly, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var seconds = wait is > 0 and <= 30 ? wait.Value : 0;
        var result = await handler.HandleAsync(
            new ClaimNextCommandCommand(new ClaimNextCommandRequest(
                actor.DeviceId!.Value, TimeSpan.FromSeconds(seconds), controlOnly == true)), ct);
        return result.Value is null ? Results.NoContent() : Results.Ok(result.Value);
    }

    private static async Task<IResult> CompleteCommand(
        Guid id, [FromBody] CommandCompletionRequest body, CompleteCommandHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(
            new CompleteCommandCommand(new CompleteCommandRequest(id, actor.DeviceId!.Value, body.Success, body.ResultJson, body.Error, body.Generation, body.Cancelled)), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult(404);
    }

    private static async Task<IResult> ReportCommandProgress(
        Guid id, [FromBody] CommandProgressRequest body, ReportCommandProgressHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(
            new ReportCommandProgressCommand(new ReportCommandProgressRequest(
                id, actor.DeviceId!.Value, body.Generation, body.ProgressJson)), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> IssueHarnessToken(
        Guid id,
        [FromBody] HarnessTokenRequest body,
        IssueHarnessTokenHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(new IssueHarnessTokenCommand(id, body.Generation, ctx.GetActor()), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> EnqueueCommand(
        Guid id, [FromBody] EnqueueBody body, EnqueueCommandHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(id, actor.UserId!.Value, body.Kind, body.PayloadJson, body.ProjectId)), ct);
        if (!result.Success)
        {
            return result.FromResult();
        }
        return Results.Accepted($"/v1/commands/{result.Value!.Id}", result.Value);
    }

    private static async Task<IResult> EnqueueGitSync(
        Guid projectId,
        [FromBody] GitSyncBody body,
        EnqueueProjectGitSyncHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(projectId, ctx.GetActor(), body.Mode, ct);
        return result.Success
            ? Results.Accepted($"/v1/projects/{projectId}/git-sync/{result.Value!.Id}", result.Value)
            : result.FromResult();
    }

    private static async Task<IResult> GetGitSyncCommand(
        Guid projectId,
        Guid commandId,
        GetProjectGitSyncCommandHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(projectId, commandId, ctx.GetActor(), ct);
        return result.Success
            ? Results.Ok(result.Value)
            : result.FromResult();
    }

    private static async Task<IResult> CancelGitSync(
        Guid projectId,
        Guid commandId,
        CancelPendingProjectGitSyncCommandHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(projectId, commandId, ctx.GetActor(), ct);
        return result.Success
            ? Results.Ok(result.Value)
            : result.FromResult();
    }

    private static async Task<IResult> GetCommand(
        Guid id, GetCommandHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new GetCommandCommand(new GetCommandRequest(id, actor.UserId!.Value)), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult(404);
    }

    private static async Task<IResult> ListRuntimes(
        Guid projectId, ListRuntimesHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(
            new ListRuntimesCommand(new ListRuntimesRequest(projectId, actor)), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult(404);
    }

    private static async Task<IResult> GetRuntimeDiagnostics(
        Guid projectId, Guid id, GetRuntimeDiagnosticsHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(projectId, id, actor)), ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult(404);
    }

    private static async Task<IResult> AttachRuntime(
        Guid projectId, [FromBody] AttachRuntimeBody body, AttachRuntimeHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        if (actor.UserId is not { } userId)
            return ProblemResults.Unauthorized();
        var result = await handler.HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(projectId, body.DeviceId, userId, body.LocalRoot, actor)), ct);
        return result.Success
            ? Results.Ok(result.Value)
            : result.FromResult();
    }

    private static async Task<IResult> DetachRuntime(
        Guid projectId, Guid id, DetachRuntimeHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        if (actor.UserId is not { } userId)
            return ProblemResults.Unauthorized();
        var result = await handler.HandleAsync(
            new DetachRuntimeCommand(new DetachRuntimeRequest(projectId, id, userId, actor)), ct);
        return result.Success ? Results.NoContent() : result.FromResult(404);
    }

    private static async Task<IResult> GetTaskWorkspaceBootstrap(
        Guid taskId, GetDeviceTaskWorkspaceBootstrapHandler handler,
        HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(actor.DeviceId!.Value, taskId, ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> GetAutoSyncTargets(
        GetDeviceAutoSyncTargetsHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(actor.DeviceId!.Value, ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> ReconcileRemoteLanding(
        [FromBody] DeviceRemoteLandingReconciliationRequest body,
        ReconcileDeviceRemoteLandingHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(actor.DeviceId!.Value, body, ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> ReportRemoteLandingStatus(
        [FromBody] DeviceRemoteLandingStatusRequest body,
        ReconcileDeviceRemoteLandingHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.ReportAsyncMergeStatusAsync(actor.DeviceId!.Value, body, ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> ReportRemoteLandingFailure(
        [FromBody] DeviceRemoteLandingFailureRequest body,
        ReconcileDeviceRemoteLandingHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.ReportFailureAsync(actor.DeviceId!.Value, body, ct);
        return result.Success ? Results.Ok(result.Value) : result.FromResult();
    }

    private static async Task<IResult> GetAgentProviderConnections(
        DeviceProviderConnectionsHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new DeviceProviderConnectionsCommand(actor.DeviceId!.Value), ct);
        return result.Success ? Results.Ok(result.Value) : ProblemResults.Unauthorized();
    }

    private static async Task<IResult> GetModelRuntimeConfig(
        GetModelRuntimeConfigHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new GetModelRuntimeConfigCommand(new GetModelRuntimeConfigRequest(actor.DeviceId!.Value)), ct);
        return result.Success ? Results.Ok(result.Value) : ProblemResults.Unauthorized();
    }
}
