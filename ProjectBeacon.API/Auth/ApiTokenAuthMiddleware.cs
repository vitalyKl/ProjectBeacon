namespace ProjectBeacon.API.Auth;

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Authorization;
using Application.Devices;
using Domain.Common;
using Domain.Entities.Evals;
using Domain.Entities.Identity;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Authenticates <c>Bearer bcn_</c> API tokens and <c>Bearer bcd_</c> device tokens by replacing
/// <c>HttpContext.User</c> before later middleware. Harness credentials are additionally bound to
/// the live workstation command and, for pipeline/eval commands, to their persisted execution scope.
/// </summary>
public sealed class ApiTokenAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly TimeProvider _timeProvider;

    public ApiTokenAuthMiddleware(RequestDelegate next, TimeProvider? timeProvider = null)
    {
        _next = next;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task InvokeAsync(HttpContext ctx, BeaconDbContext db)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer bcn_", StringComparison.OrdinalIgnoreCase))
        {
            // ApiTokens is FORCE-RLS protected. Authentication runs before TenantIsolationMiddleware,
            // because the token's project claim is needed to establish that tenant scope. Bootstrap
            // this single hash lookup under an explicit unscoped GUC, then fail closed again before
            // handing the request to the remaining middleware. IgnoreQueryFilters alone does not
            // bypass PostgreSQL RLS.
            ClaimsPrincipal? apiPrincipal = null;
            try
            {
                using (TenantScope.EnterUnscoped())
                {
                    await TenantRlsSession.ApplyAsync(db, null, null, unscoped: true);

                    var raw = header["Bearer ".Length..].Trim();
                    var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
                    var token = await db.ApiTokens.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(t => t.TokenHash == hash, ctx.RequestAborted);

                    var now = _timeProvider.GetUtcNow().UtcDateTime;
                    var valid = token is not null && !token.IsExpired && !token.IsRevoked;
                    ClaimsIdentity? harnessIdentity = null;
                    if (valid && token!.ClientKind == ApiTokenClientKind.Harness)
                    {
                        // Build the identity before validating the persisted command scope. Scope
                        // claims are added to this identity and published only for a valid token.
                        harnessIdentity = new ClaimsIdentity(ActorContextFactory.ApiTokenAuthType);
                        valid = await IsHarnessTokenActiveAsync(
                            db, token, ctx, harnessIdentity, now, ctx.RequestAborted);
                    }

                    if (valid && token is not null)
                    {
                        // LastUsedAt is approximate: avoid a database write for every agent API call.
                        if (token.LastUsedAt is null || token.LastUsedAt < now.AddMinutes(-5))
                        {
                            token.RecordUsage();
                            await db.SaveChangesAsync(ctx.RequestAborted);
                        }

                        var identity = harnessIdentity ?? new ClaimsIdentity(ActorContextFactory.ApiTokenAuthType);
                        identity.AddClaim(new Claim("token_id", token.Id.ToString()));
                        identity.AddClaim(new Claim("project_id", token.ProjectId.ToString()));
                        identity.AddClaim(new Claim("capabilities", ((long)token.Capabilities).ToString()));
                        if (token.CreatedByUserId.HasValue)
                            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, token.CreatedByUserId.Value.ToString()));
                        apiPrincipal = new ClaimsPrincipal(identity);
                    }
                }
            }
            finally
            {
                // The request's actual scope is resolved by TenantIsolationMiddleware immediately
                // after this middleware. Do not leave the connection's RLS GUC in bootstrap mode.
                await TenantRlsSession.ApplyAsync(db, null, null, unscoped: false);
            }

            if (apiPrincipal is not null)
                ctx.User = apiPrincipal;
        }
        else if (header.StartsWith("Bearer bcd_", StringComparison.OrdinalIgnoreCase))
        {
            var raw = header["Bearer ".Length..].Trim();
            var hash = DeviceToken.Hash(raw);
            var device = await db.DaemonDevices.FirstOrDefaultAsync(
                d => d.TokenHash == hash && d.RevokedAt == null, ctx.RequestAborted);
            if (device is not null)
            {
                var identity = new ClaimsIdentity(
                    ActorContextFactory.DeviceTokenAuthType, ClaimTypes.Name, ClaimTypes.Role);
                identity.AddClaim(new Claim("device_id", device.Id.ToString()));
                identity.AddClaim(new Claim("device_owner_id", device.UserId.ToString()));
                ctx.User = new ClaimsPrincipal(identity);
            }
        }

        await _next(ctx);
    }

    private static async Task<bool> IsHarnessTokenActiveAsync(
        BeaconDbContext db,
        ApiToken token,
        HttpContext context,
        ClaimsIdentity identity,
        DateTime utcNow,
        CancellationToken ct)
    {
        if (token.DeviceId is not { } deviceId
            || token.CommandId is not { } commandId
            || token.ProjectId == Guid.Empty)
            return false;

        var work = await db.WorkstationCommands.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(c => c.Id == commandId && c.DeviceId == deviceId)
            .Select(c => new
            {
                c.ProjectId,
                c.Kind,
                c.PayloadJson,
                c.Status,
                c.StartedAt,
                c.LeaseExpiresAt,
                c.ClaimInstanceId
            })
            .FirstOrDefaultAsync(ct);

        if (work is null
            || work.ProjectId != token.ProjectId
            || work.Kind is not (WorkstationCommandKind.ChatPrompt
                or WorkstationCommandKind.RunPipelineSession
                or WorkstationCommandKind.RunEvalTurn)
            || work.Status != WorkstationCommandStatus.Running
            || work.StartedAt is not { } startedAt
            || token.CreatedAt < startedAt
            || work.LeaseExpiresAt is not { } leaseExpiresAt
            || leaseExpiresAt <= utcNow)
            return false;

        var expectedCapabilities = HarnessApiTokenCapabilities.For(work.Kind);
        if (token.Capabilities != expectedCapabilities)
            return false;

        var device = await db.DaemonDevices.IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (device is null
            || device.IsRevoked
            || !device.IsOnline(utcNow)
            || !string.Equals(work.ClaimInstanceId, device.ActiveInstanceId, StringComparison.Ordinal))
            return false;

        var scope = await ResolveCommandScopeAsync(db, work.Kind, work.PayloadJson, token.ProjectId, deviceId, ct);
        if (scope is null)
            return false;

        Guid? launchSessionTaskId = null;
        PipelineRole? launchSessionRole = null;
        SessionStatus? launchSessionStatus = null;
        if (work.Kind == WorkstationCommandKind.RunPipelineSession
            && IsLaunchSessionRequest(context.Request.Method, context.Request.Path.Value))
        {
            if (!TryGetGuidSegment(context.Request.Path.Value, 2, out var launchedSessionId))
                return false;

            var launched = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Id == launchedSessionId && s.ProjectId == token.ProjectId)
                .Select(s => new { s.TaskId, s.Role, s.Status })
                .FirstOrDefaultAsync(ct);
            if (launched is null)
                return false;

            launchSessionTaskId = launched.TaskId;
            launchSessionRole = launched.Role;
            launchSessionStatus = launched.Status;
        }

        var allowed = IsHarnessRequestAllowed(
            work.Kind,
            scope.Role,
            token.ProjectId,
            scope.TaskId,
            scope.SubtaskId,
            context.Request.Method,
            context.Request.Path.Value,
            launchSessionTaskId,
            launchSessionRole,
            launchSessionStatus,
            scope.AllowedMcpTools,
            scope.ProfileKey);
        if (!allowed)
            return false;

        // context_compile is a POST for transport reasons, but it is still a read operation.
        // Its taskId is part of the body, so pin it explicitly to the command's task rather
        // than relying on the client-provided tool arguments.
        if (work.Kind == WorkstationCommandKind.RunPipelineSession
            && scope.Role == PipelineRole.Planner
            && IsContextCompileRequest(context.Request.Method, context.Request.Path.Value)
            && !await IsContextCompileBodyScopedAsync(context.Request, scope.TaskId, ct))
            return false;

        if (work.Kind == WorkstationCommandKind.ChatPrompt && scope.TaskId is { } chatTaskId)
        {
            if (IsContextCompileRequest(context.Request.Method, context.Request.Path.Value)
                && !await IsContextCompileBodyScopedAsync(context.Request, chatTaskId, ct))
                return false;
            if (IsFinishWorkRequest(context.Request.Method, context.Request.Path.Value)
                && !await IsTaskBodyScopedAsync(context.Request, chatTaskId, ct))
                return false;
        }

        if (work.Kind == WorkstationCommandKind.RunPipelineSession && scope.Role is { } pipelineRole)
            ApplyHarnessPipelineClaims(identity, pipelineRole, scope.TaskId, scope.SubtaskId, scope.SessionId);

        return true;
    }

    internal static void ApplyHarnessPipelineClaims(
        ClaimsIdentity identity,
        PipelineRole pipelineRole,
        Guid? taskId,
        Guid? subtaskId,
        Guid? sessionId)
    {
        ArgumentNullException.ThrowIfNull(identity);
        identity.AddClaim(new Claim("pipeline_role", pipelineRole.ToString()));
        if (taskId is { } pipelineTaskId)
            identity.AddClaim(new Claim("pipeline_task_id", pipelineTaskId.ToString("D")));
        if (subtaskId is { } pipelineSubtaskId)
            identity.AddClaim(new Claim("pipeline_subtask_id", pipelineSubtaskId.ToString("D")));
        if (sessionId is { } pipelineSessionId)
            identity.AddClaim(new Claim("pipeline_session_id", pipelineSessionId.ToString("D")));
    }

    private static async Task<HarnessCommandScope?> ResolveCommandScopeAsync(
        BeaconDbContext db,
        WorkstationCommandKind kind,
        string payloadJson,
        Guid projectId,
        Guid deviceId,
        CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (kind == WorkstationCommandKind.ChatPrompt)
            {
                if (!WorkstationCommandPayloads.TryReadChatPrompt(payloadJson, out var chatPayload))
                    return null;

                var chat = await db.ChatSessions.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == chatPayload.ChatSessionId
                        && s.ProjectId == projectId
                        && s.DeviceId == deviceId
                        && s.ArchivedAt == null
                        && s.Status == ChatSessionStatus.Streaming
                        && s.ExternalSessionId == chatPayload.ExternalSessionId
                        && s.TaskId == chatPayload.TaskId, ct);
                if (chat?.TaskId is { } boundTaskId
                    && !await db.Tasks.IgnoreQueryFilters()
                        .AnyAsync(task => task.Id == boundTaskId && task.ProjectId == projectId, ct))
                    return null;
                return chat is null
                    ? null
                    : new HarnessCommandScope(kind, projectId, chat.TaskId, null, null, null);
            }

            if (kind == WorkstationCommandKind.RunPipelineSession)
            {
                if (!WorkstationCommandPayloads.TryReadPipelineSession(payloadJson, out var pipeline)
                    || pipeline.ProjectId != projectId)
                    return null;

                var session = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == pipeline.SessionId && s.ProjectId == projectId, ct);
                var taskExists = await db.Tasks.IgnoreQueryFilters()
                    .AnyAsync(t => t.Id == pipeline.TaskId && t.ProjectId == projectId, ct);
                if (session is null
                    || !taskExists
                    || session.Status != SessionStatus.Active
                    || session.TaskId != pipeline.TaskId
                    || session.Role != pipeline.Role
                    || session.SubtaskId != pipeline.SubtaskId)
                    return null;

                if (pipeline.Role == PipelineRole.Actor)
                {
                    if (pipeline.SubtaskId is not { } actorSubtaskId)
                        return null;
                    var actorSubtask = await db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                        .FirstOrDefaultAsync(s => s.Id == actorSubtaskId
                            && s.TaskId == pipeline.TaskId
                            && s.ProjectId == projectId
                            && s.Status == SubtaskStatus.InProgress, ct);
                    if (actorSubtask is null)
                        return null;
                    return new HarnessCommandScope(
                        kind, projectId, pipeline.TaskId, pipeline.SessionId,
                        pipeline.Role, pipeline.SubtaskId, actorSubtask.AllowedMcpTools, actorSubtask.ProfileKey);
                }
                else if (pipeline.SubtaskId is not null)
                {
                    return null;
                }

                return new HarnessCommandScope(kind, projectId, pipeline.TaskId, pipeline.SessionId, pipeline.Role, pipeline.SubtaskId, []);
            }

            if (kind == WorkstationCommandKind.RunEvalTurn)
            {
                if (!WorkstationCommandPayloads.TryReadEvalTurn(payloadJson, out var eval))
                    return null;

                var evalRun = await db.EvalRuns.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(run => run.Id == eval.EvalRunId
                        && run.ProjectId == projectId
                        && run.TaskId == eval.TaskId
                        && run.Runtime == eval.Runtime
                        && run.CompletedAt == null, ct);
                return evalRun is null
                    ? null
                    : new HarnessCommandScope(kind, projectId, eval.TaskId, null, null, null);
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Applies the server-side role boundary for a harness API token. MCP-side tool filtering is
    /// useful UX, but it is not an authorization boundary: callers can bypass MCP and invoke /v1
    /// directly. This method therefore maps each role onto the API routes it is allowed to call.
    /// </summary>
    internal static bool IsHarnessRequestAllowed(
        WorkstationCommandKind commandKind,
        PipelineRole? role,
        Guid projectId,
        Guid? taskId,
        Guid? subtaskId,
        string method,
        string? path,
        Guid? launchSessionTaskId = null,
        PipelineRole? launchSessionRole = null,
        SessionStatus? launchSessionStatus = null,
        IReadOnlyList<string>? allowedMcpTools = null,
        string? actorProfileKey = null)
    {
        if (projectId == Guid.Empty || string.IsNullOrWhiteSpace(path))
            return false;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments[0] != "v1")
            return false;

        if (commandKind == WorkstationCommandKind.ChatPrompt)
            return taskId is not { } boundTaskId
                || IsTaskBoundChatRequestAllowed(segments, projectId, boundTaskId, method);

        if (commandKind == WorkstationCommandKind.RunEvalTurn)
        {
            if (method == HttpMethods.Get
                && taskId is { } evalTaskId
                && TaskAttachmentToolForRequest(segments, projectId, evalTaskId, method) is not null)
                return true;
            return IsReadOnlyProjectRequest(segments, projectId, taskId, method, includePipelineStatus: false);
        }

        if (commandKind != WorkstationCommandKind.RunPipelineSession || taskId is not { } scopedTaskId || role is null)
            return false;

        if (role == PipelineRole.Actor)
        {
            // MCP needs the pinned task snapshot to derive the Actor's persisted tool allowlist
            // and re-check that its subtask is still active before every tool call.
            if (method == HttpMethods.Get
                && segments.Length == 4
                && segments[1] == "tasks"
                && GuidSegmentEquals(segments, 2, scopedTaskId)
                && segments[3] == "pipeline")
                return true;

            if (TaskAttachmentToolForRequest(segments, projectId, scopedTaskId, method) is { } attachmentTool)
                return IsMcpToolGranted(allowedMcpTools, attachmentTool);

            if (ActorVersionContextRequest(segments, projectId, scopedTaskId, method, allowedMcpTools))
                return true;

            if (ActorReadToolForRequest(segments, projectId, scopedTaskId, method) is { } actorReadTool)
                return IsMcpToolGranted(allowedMcpTools, actorReadTool);

            if (ActorVersionImpactToolForRequest(segments, scopedTaskId, method) is { } versionImpactTool)
                return IsMcpToolGranted(allowedMcpTools, versionImpactTool);

            if (ActorKnowledgeWriteToolForRequest(segments, projectId, method) is { } knowledgeWriteTool)
            {
                // Legacy Proposed/NeedsReview writes belong to knowledge-curator only.
                // Re-check the persisted profile as well as the tool grant so old active
                // subtasks cannot retain grants after the profile contract is tightened.
                if (knowledgeWriteTool is McpToolNames.ContextCreateDraft
                    or McpToolNames.ConstraintPropose
                    or McpToolNames.DecisionPropose)
                {
                    if (!string.Equals(actorProfileKey, "knowledge-curator", StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                return IsMcpToolGranted(allowedMcpTools, knowledgeWriteTool);
            }

            if (TaskWorkspaceToolForRequest(segments, scopedTaskId, method) is { } workspaceTool)
            {
                // The POST /workspace route predates the workspace note split and maps to the
                // legacy sentinel; any note-tool grant (or the legacy grant) covers the route.
                return workspaceTool == McpToolNames.WorkspaceWrite
                    ? IsWorkspaceNoteGranted(allowedMcpTools)
                    : IsMcpToolGranted(allowedMcpTools, workspaceTool);
            }

            return method == HttpMethods.Post
                && segments.Length == 6
                && segments[1] == "tasks"
                && GuidSegmentEquals(segments, 2, scopedTaskId)
                && segments[3] == "subtasks"
                && subtaskId is { } actorSubtaskId
                && GuidSegmentEquals(segments, 4, actorSubtaskId)
                && segments[5] is "result" or "fail";
        }

        if (role == PipelineRole.Planner)
        {
            if (TaskWorkspaceToolForRequest(segments, scopedTaskId, method) is { } plannerWorkspaceTool
                && (plannerWorkspaceTool != McpToolNames.WorkspaceWrite || method == HttpMethods.Post))
                return true;

            if (method == HttpMethods.Get
                && TaskAttachmentToolForRequest(segments, projectId, scopedTaskId, method) is not null)
                return true;

            if (IsReadOnlyProjectRequest(segments, projectId, taskId, method, includePipelineStatus: true))
                return true;

            if (method == HttpMethods.Post
                && segments.Length == 5
                && segments[1] == "projects"
                && GuidSegmentEquals(segments, 2, projectId)
                && segments[3] == "context"
                && segments[4] == "compile")
                return true;

            if (method == HttpMethods.Post
                && segments.Length == 4
                && segments[1] == "tasks"
                && GuidSegmentEquals(segments, 2, scopedTaskId)
                && segments[3] == "subtasks")
                return true;

            if (method == HttpMethods.Post
                && segments.Length == 6
                && segments[1] == "tasks"
                && GuidSegmentEquals(segments, 2, scopedTaskId)
                && segments[3] == "pipeline"
                && segments[4] == "review"
                && segments[5] == "start")
                return true;

            // Landing tools are task-scoped. Planner may request a verified Preview,
            // inspect only that task's attempt, and request its guarded Revert. Execute
            // remains human-only; target branch and merge identity are never caller-chosen.
            if (segments.Length >= 5
                && segments[1] == "tasks"
                && GuidSegmentEquals(segments, 2, scopedTaskId)
                && segments[3] == "pipeline"
                && segments[4] == "land")
            {
                if (method == HttpMethods.Post && segments.Length == 5)
                    return true;
                if (method == HttpMethods.Get && segments.Length == 6
                    && Guid.TryParse(segments[5], out var statusAttemptId)
                    && statusAttemptId != Guid.Empty)
                    return true;
                if (method == HttpMethods.Post && segments.Length == 7
                    && Guid.TryParse(segments[5], out var revertAttemptId)
                    && revertAttemptId != Guid.Empty
                    && segments[6] == "revert")
                    return true;
            }

            return false;
        }

        if (role == PipelineRole.Review)
        {
            if (TaskWorkspaceToolForRequest(segments, scopedTaskId, method) is { } reviewWorkspaceTool
                && reviewWorkspaceTool != McpToolNames.WorkspaceWrite)
                return true;

            if (method == HttpMethods.Get
                && TaskAttachmentToolForRequest(segments, projectId, scopedTaskId, method) is not null)
                return true;

            if (IsReadOnlyProjectRequest(segments, projectId, taskId, method, includePipelineStatus: true))
                return true;

            if (method == HttpMethods.Post
                && segments.Length == 5
                && segments[1] == "tasks"
                && GuidSegmentEquals(segments, 2, scopedTaskId)
                && segments[3] == "version-impact"
                && segments[4] == "review")
                return true;

            if (method != HttpMethods.Post
                || segments.Length < 5
                || segments[1] != "tasks"
                || !GuidSegmentEquals(segments, 2, scopedTaskId)
                || segments[3] != "pipeline")
                return false;

            return (segments.Length == 5 && segments[4] == "verdict")
                || (segments.Length == 6 && segments[4] == "review" && segments[5] == "check");
        }

        return false;
    }

    private static string? TaskAttachmentToolForRequest(
        string[] segments, Guid projectId, Guid taskId, string method)
    {
        if (segments.Length < 6
            || segments[0] != "v1"
            || segments[1] != "projects"
            || !GuidSegmentEquals(segments, 2, projectId)
            || segments[3] != "tasks"
            || !GuidSegmentEquals(segments, 4, taskId)
            || segments[5] != "attachments")
            return null;

        if (method == HttpMethods.Post && segments.Length == 6)
            return McpToolNames.TaskAttachFile;
        if (method != HttpMethods.Get)
            return null;
        if (segments.Length == 6)
            return McpToolNames.TaskListAttachments;

        return segments.Length == 7 && Guid.TryParse(segments[6], out _)
            ? McpToolNames.TaskReadAttachment
            : null;
    }

    private static string? ActorReadToolForRequest(
        string[] segments, Guid projectId, Guid taskId, string method)
    {
        if (method != HttpMethods.Get || segments.Length < 4
            || segments[0] != "v1" || segments[1] != "projects"
            || !GuidSegmentEquals(segments, 2, projectId))
            return null;

        if (segments.Length == 5 && segments[3] == "tasks"
            && GuidSegmentEquals(segments, 4, taskId))
            return McpToolNames.GetTask;
        if (segments.Length == 4 && segments[1] == "tasks"
            && GuidSegmentEquals(segments, 2, taskId) && segments[3] == "version-impact")
            return McpToolNames.GetTaskVersionImpact;
        if (segments.Length == 4 && segments[3] == "constraints")
            return McpToolNames.ListConstraints;
        if (segments.Length == 4 && segments[3] == "decisions")
            return McpToolNames.ListDecisions;
        if (segments.Length == 5 && segments[3] == "decisions" && Guid.TryParse(segments[4], out _))
            return McpToolNames.GetDecision;
        if (segments.Length == 5 && segments[3] == "constraints" && Guid.TryParse(segments[4], out _))
            return McpToolNames.GetConstraint;
        if (segments.Length == 5 && segments[3] == "context" && segments[4] == "nodes")
            return McpToolNames.ListContextNodes;
        if (segments.Length == 5 && segments[3] == "proposals" && segments[4] == "mine")
            return McpToolNames.KnowledgeProposals;
        if (segments.Length == 6 && segments[3] == "context" && segments[4] == "nodes"
            && Guid.TryParse(segments[5], out _))
            return McpToolNames.GetContextNode;
        return null;
    }

    private static bool ActorVersionContextRequest(
        string[] segments, Guid projectId, Guid taskId, string method, IReadOnlyList<string>? grants)
    {
        if (method != HttpMethods.Get || grants is null || segments.Length < 3)
            return false;
        if (segments.Length == 3 && segments[0] == "v1"
            && segments[1] == "tasks" && GuidSegmentEquals(segments, 2, taskId))
            return IsMcpToolGranted(grants, McpToolNames.ReleaseContext);
        if (segments.Length == 4 && segments[1] == "projects"
            && GuidSegmentEquals(segments, 2, projectId) && segments[3] == "version-policy")
            return IsMcpToolGranted(grants, McpToolNames.VersionCheck)
                || IsMcpToolGranted(grants, McpToolNames.ReleaseContext)
                || IsMcpToolGranted(grants, McpToolNames.WriteFile)
                || IsMcpToolGranted(grants, McpToolNames.ApplyPatch);
        if (segments.Length == 4 && segments[1] == "projects"
            && GuidSegmentEquals(segments, 2, projectId) && segments[3] == "milestones")
            return IsMcpToolGranted(grants, McpToolNames.ReleaseContext)
                || IsMcpToolGranted(grants, McpToolNames.ListMilestones);
        if (segments.Length == 4 && segments[1] == "projects"
            && GuidSegmentEquals(segments, 2, projectId) && segments[3] == "releases")
            return IsMcpToolGranted(grants, McpToolNames.ReleaseContext);
        if (segments.Length == 4 && segments[1] == "tasks"
            && GuidSegmentEquals(segments, 2, taskId) && segments[3] == "version-impact")
            return IsMcpToolGranted(grants, McpToolNames.ReleaseContext)
                || IsMcpToolGranted(grants, McpToolNames.GetTaskVersionImpact);
        return false;
    }

    private static string? ActorVersionImpactToolForRequest(
        string[] segments, Guid taskId, string method)
    {
        if (method != HttpMethods.Put || segments.Length != 4
            || segments[0] != "v1" || segments[1] != "tasks"
            || !GuidSegmentEquals(segments, 2, taskId)
            || segments[3] != "version-impact")
            return null;
        return McpToolNames.VersionImpact;
    }

    private static string? ActorKnowledgeWriteToolForRequest(string[] segments, Guid projectId, string method)
    {
        if (method != HttpMethods.Post || segments.Length < 4
            || segments[0] != "v1" || segments[1] != "projects"
            || !GuidSegmentEquals(segments, 2, projectId))
            return null;

        if (segments.Length == 4 && segments[3] == "proposals")
            return McpToolNames.KnowledgePropose;
        if (segments.Length == 6 && segments[3] == "proposals"
            && Guid.TryParse(segments[4], out _) && segments[5] == "withdraw")
            return McpToolNames.KnowledgeWithdraw;
        if (segments.Length != 5)
            return null;

        return (segments[3], segments[4]) switch
        {
            ("context", "drafts") => McpToolNames.ContextCreateDraft,
            ("constraints", "propose") => McpToolNames.ConstraintPropose,
            ("decisions", "propose") => McpToolNames.DecisionPropose,
            _ => null
        };
    }

    // POST /workspace returns the legacy WorkspaceWrite sentinel: the route cannot tell which
    // of the three workspace note tools the caller used, so write grants are checked as a set
    // (IsWorkspaceNoteGranted). Read routes map to their canonical catalog names.
    private static string? TaskWorkspaceToolForRequest(string[] segments, Guid taskId, string method)
    {
        if (segments.Length < 4 || segments[0] != "v1"
            || segments[1] != "tasks" || !GuidSegmentEquals(segments, 2, taskId)
            || segments[3] != "workspace")
            return null;

        if (method == HttpMethods.Get)
            return segments.Length == 4 ? McpToolNames.WorkspaceIndex
                : segments.Length >= 5 ? McpToolNames.WorkspaceRead : null;
        return method == HttpMethods.Post && segments.Length == 4
            ? McpToolNames.WorkspaceWrite : null;
    }

    private static bool IsMcpToolGranted(IReadOnlyList<string>? grants, string tool)
    {
        if (grants is null || !McpToolCatalog.TryGet(tool, out var descriptor))
            return false;
        return grants.Any(grant =>
            string.Equals(grant, tool, StringComparison.OrdinalIgnoreCase)
            || descriptor!.Aliases.Any(alias => string.Equals(grant, alias, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsWorkspaceNoteGranted(IReadOnlyList<string>? grants) =>
        grants is not null
        && (PipelineToolPolicy.WorkspaceNoteTools.Any(tool => IsMcpToolGranted(grants, tool))
            || grants.Any(grant => string.Equals(grant, McpToolNames.WorkspaceWrite, StringComparison.OrdinalIgnoreCase)));

    private static bool IsReadOnlyProjectRequest(
        string[] segments,
        Guid projectId,
        Guid? taskId,
        string method,
        bool includePipelineStatus)
    {
        if (method != HttpMethods.Get)
            return false;

        if (segments.Length >= 3 && segments[1] == "projects"
            && !GuidSegmentEquals(segments, 2, projectId))
            return false;

        // Project, task list/detail, context, constraints, decisions, milestones, labels, reports.
        if (segments.Length == 3 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId))
            return true;
        if (segments.Length == 4 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId)
            && segments[3] is "tasks" or "constraints" or "decisions" or "milestones" or "releases" or "labels" or "reports" or "version-policy")
            return true;
        if (segments.Length == 5 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId)
            && segments[3] == "tasks" && Guid.TryParse(segments[4], out _))
            return true;
        if (segments.Length == 5 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId)
            && (segments[3] == "constraints" || segments[3] == "decisions")
            && Guid.TryParse(segments[4], out _))
            return true;
        if (segments.Length == 5 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId)
            && segments[3] == "context" && segments[4] == "nodes")
            return true;
        if (segments.Length == 6 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId)
            && segments[3] == "context" && segments[4] == "nodes" && Guid.TryParse(segments[5], out _))
            return true;
        if (segments.Length == 6 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId)
            && segments[3] == "context" && segments[4] == "export" && segments[5] == "agents-md")
            return true;
        if (segments.Length == 5 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId)
            && segments[3] == "labels" && segments[4] == "match")
            return true;
        if (segments.Length == 5 && segments[1] == "projects" && GuidSegmentEquals(segments, 2, projectId)
            && segments[3] == "reports" && Guid.TryParse(segments[4], out _))
            return true;

        // A task-scoped route must resolve to the task pinned to the eval or pipeline session.
        if (taskId is { } scopedTaskId && segments.Length == 3 && segments[1] == "tasks"
            && GuidSegmentEquals(segments, 2, scopedTaskId))
            return true;
        if (taskId is { } scopedTask && segments.Length == 4 && segments[1] == "tasks"
            && GuidSegmentEquals(segments, 2, scopedTask)
            && segments[3] == "steps")
            return true;
        if (includePipelineStatus && taskId is { } pipelineTask && segments.Length == 4
            && segments[1] == "tasks" && GuidSegmentEquals(segments, 2, pipelineTask)
            && segments[3] is "pipeline" or "version-impact")
            return true;

        // Milestone details are tenant-scoped by RLS and used by Eval's get_milestone tool.
        return segments.Length == 3 && segments[1] == "milestones" && Guid.TryParse(segments[2], out _);
    }

    private static bool IsTaskBoundChatRequestAllowed(
        string[] segments,
        Guid projectId,
        Guid taskId,
        string method)
    {
        if (projectId == Guid.Empty || taskId == Guid.Empty || segments.Length < 2)
            return false;

        // A task-bound chat gets read access to selected project-level context needed
        // to work on its task, but never project-wide task/roadmap enumeration.
        if (segments.Length == 3 && segments[1] == "projects"
            && GuidSegmentEquals(segments, 2, projectId))
            return method == HttpMethods.Get;

        if (segments.Length >= 4 && segments[1] == "projects"
            && GuidSegmentEquals(segments, 2, projectId))
        {
            if (segments.Length == 4 && segments[3] is "version-policy" or "milestones" or "releases" or "constraints" or "decisions")
                return method == HttpMethods.Get;
            if (segments.Length == 5 && segments[3] is "constraints" or "decisions"
                && Guid.TryParse(segments[4], out _))
                return method == HttpMethods.Get;

            if (segments.Length == 5 && segments[3] == "context" && segments[4] == "nodes")
                return method == HttpMethods.Get;
            if (segments.Length == 6 && segments[3] == "context"
                && segments[4] == "nodes" && Guid.TryParse(segments[5], out _))
                return method == HttpMethods.Get;
            if (segments.Length == 6 && segments[3] == "context"
                && segments[4] == "export" && segments[5] == "agents-md")
                return method == HttpMethods.Get;
            if (segments.Length == 5 && segments[3] == "context" && segments[4] == "compile")
                return method == HttpMethods.Post;

            if (segments.Length >= 5 && segments[3] == "tasks"
                && GuidSegmentEquals(segments, 4, taskId))
                return IsTaskBoundResourceRoute(segments, 5, method);
        }

        if (segments.Length >= 3 && segments[1] == "tasks"
            && GuidSegmentEquals(segments, 2, taskId))
            return IsTaskBoundResourceRoute(segments, 3, method);

        // FinishWork is body-scoped rather than route-scoped; the request body is
        // checked against the exact task after route validation.
        return segments.Length == 3
            && segments[1] == "work"
            && segments[2] == "finish_work"
            && method == HttpMethods.Post;
    }

    private static bool IsTaskBoundResourceRoute(string[] segments, int suffixIndex, string method)
    {
        if (segments.Length == suffixIndex)
            return method is "GET" or "PUT";

        if (segments.Length == suffixIndex + 1)
        {
            return (segments[suffixIndex], method) switch
            {
                ("status", "PATCH") => true,
                ("substage", "PATCH") => true,
                ("claim", "PATCH") => true,
                ("dependencies", "PUT") => true,
                ("review-notes", "PATCH") => true,
                ("steps", "GET" or "POST") => true,
                ("attachments", "GET" or "POST") => true,
                ("version-impact", "GET" or "PUT") => true,
                ("pipeline", "GET") => true,
                ("workspace", "GET" or "POST") => true,
                _ => false
            };
        }

        if (segments.Length == suffixIndex + 2)
        {
            if (segments[suffixIndex] == "attachments"
                && Guid.TryParse(segments[suffixIndex + 1], out _))
                return method == "GET";
            if (segments[suffixIndex] == "workspace")
                return method == "GET";
        }

        return false;
    }

    private static bool IsFinishWorkRequest(string method, string? path)
    {
        var segments = (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        return method == HttpMethods.Post
            && segments.Length == 3
            && segments[0] == "v1"
            && segments[1] == "work"
            && segments[2] == "finish_work";
    }

    internal static bool IsTaskBodyScoped(string payloadJson, Guid expectedTaskId)
    {
        if (expectedTaskId == Guid.Empty)
            return false;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && TryReadGuid(document.RootElement, "taskId", out var requestedTaskId)
                && requestedTaskId == expectedTaskId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<bool> IsTaskBodyScopedAsync(
        HttpRequest request,
        Guid expectedTaskId,
        CancellationToken ct)
    {
        if (expectedTaskId == Guid.Empty || request.ContentLength is > 64 * 1024)
            return false;

        request.EnableBuffering();
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && TryReadGuid(document.RootElement, "taskId", out var requestedTaskId)
                && requestedTaskId == expectedTaskId;
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            if (request.Body.CanSeek)
                request.Body.Position = 0;
        }
    }

    private static bool IsContextCompileRequest(string method, string? path)
    {
        var segments = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return method == HttpMethods.Post
            && segments.Length == 5
            && segments[0] == "v1"
            && segments[1] == "projects"
            && Guid.TryParse(segments[2], out _)
            && segments[3] == "context"
            && segments[4] == "compile";
    }

    private static async Task<bool> IsContextCompileBodyScopedAsync(
        HttpRequest request,
        Guid? scopedTaskId,
        CancellationToken ct)
    {
        if (scopedTaskId is not { } expectedTaskId || expectedTaskId == Guid.Empty
            || request.ContentLength is > 64 * 1024)
            return false;

        request.EnableBuffering();
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && TryReadGuid(document.RootElement, "taskId", out var requestedTaskId)
                && requestedTaskId == expectedTaskId;
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            if (request.Body.CanSeek)
                request.Body.Position = 0;
        }
    }

    internal static bool IsContextCompileBodyScoped(string payloadJson, Guid scopedTaskId)
    {
        if (scopedTaskId == Guid.Empty)
            return false;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && TryReadGuid(document.RootElement, "taskId", out var requestedTaskId)
                && requestedTaskId == scopedTaskId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsLaunchSessionRequest(string method, string? path)
    {
        var segments = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return method == HttpMethods.Post
            && segments.Length == 4
            && segments[0] == "v1"
            && segments[1] == "sessions"
            && segments[3] == "launch";
    }

    private static bool TryReadGuid(JsonElement root, string name, out Guid value)
    {
        value = Guid.Empty;
        return root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.String
            && Guid.TryParse(element.GetString(), out value)
            && value != Guid.Empty;
    }

    private static bool TryGetGuidSegment(string? path, int index, out Guid value)
    {
        value = Guid.Empty;
        var segments = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return index >= 0 && index < segments.Length && Guid.TryParse(segments[index], out value) && value != Guid.Empty;
    }

    private static bool GuidSegmentEquals(string[] segments, int index, Guid expected) =>
        expected != Guid.Empty && index >= 0 && index < segments.Length
        && Guid.TryParse(segments[index], out var actual) && actual == expected;

    private sealed record HarnessCommandScope(
        WorkstationCommandKind Kind,
        Guid ProjectId,
        Guid? TaskId,
        Guid? SessionId,
        PipelineRole? Role,
        Guid? SubtaskId,
        IReadOnlyList<string>? AllowedMcpTools = null,
        string? ProfileKey = null);
}
