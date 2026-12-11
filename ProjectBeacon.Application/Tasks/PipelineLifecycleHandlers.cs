namespace ProjectBeacon.Application.Tasks;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Agents;
using Application.Authorization;
using Application.Common;
using Application.Devices;
using Application.Releases;
using Application.Runtime;
using Application.Security;
using Domain.Entities.Tasks;
using Domain.Entities.Devices;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Starts the pipeline and creates the planner session.
/// </summary>
public class StartPipelineHandler : ICommandHandler<StartPipelineCommand, Result<PipelineSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ISessionSpawner _spawner;
    private readonly IAuthorizationService _authorization;

    public StartPipelineHandler(
        IBeaconDbFactory dbFactory,
        ISessionSpawner spawner,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _spawner = spawner;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<PipelineSessionDto>> HandleAsync(StartPipelineCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // Resolve the project id, then lock the same project row used by GitSync enqueue
            // and LaunchSession. The final preflight, stage transition, and Planner session
            // creation are committed atomically with respect to repository synchronization.
            var initialTask = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == command.Request.TaskId, ct);
            if (initialTask is null)
                return Result.Failure<PipelineSessionDto>("Task not found.");

            if (!command.Actor.IsHuman && !command.Actor.IsApiToken)
                return Result.Failure<PipelineSessionDto>("Forbidden.", ErrorKind.Forbidden);
            if (command.Actor.IsApiToken && command.Actor.PipelineRole is not null)
                return Result.Failure<PipelineSessionDto>("Forbidden.", ErrorKind.Forbidden);

            var initialPermission = await _authorization.CanAsync(
                db, command.Actor, ResourceType.Pipeline, AuthAction.Execute,
                projectId: initialTask.ProjectId, ct: ct);
            if (!initialPermission.Success)
                return Result.Failure<PipelineSessionDto>(initialPermission);

            var projectLocked = await db.Projects.IgnoreQueryFilters()
                .Where(project => project.Id == initialTask.ProjectId && project.DeletedAtUtc == null)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(project => project.Revision, project => project.Revision), ct);
            if (projectLocked != 1)
                return Result.Failure<PipelineSessionDto>("Project not found.", ErrorKind.NotFound);

            var task = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == command.Request.TaskId, ct);
            if (task is null)
                return Result.Failure<PipelineSessionDto>("Task not found.");

            if (!command.Actor.IsHuman && !command.Actor.IsApiToken)
                return Result.Failure<PipelineSessionDto>("Forbidden.", ErrorKind.Forbidden);
            if (command.Actor.IsApiToken && command.Actor.PipelineRole is not null)
                return Result.Failure<PipelineSessionDto>("Forbidden.", ErrorKind.Forbidden);

            var permission = await _authorization.CanAsync(
                db, command.Actor, ResourceType.Pipeline, AuthAction.Execute,
                projectId: task.ProjectId, ct: ct);
            if (!permission.Success)
                return Result.Failure<PipelineSessionDto>(permission);

            var releaseBlock = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
                db, task.ProjectId, [task.MilestoneId], ct);
            if (releaseBlock is not null)
                return Result.Failure<PipelineSessionDto>(releaseBlock, ErrorKind.Conflict);

            // Do not rely on the Web button to enforce these prerequisites: API callers
            // must not be able to move a task into Planning when there is no online supported
            // agent workstation or no usable Planner backend.
            var readiness = await PipelineSupport.StateAsync(db, task, ct);
            if (!readiness.CanStart)
            {
                var message = readiness.StartBlockedReason switch
                {
                    "PipelineNoSupportedWorkstation" => "No supported agent workstation is attached to this project.",
                    "PipelineWorkstationOffline" => "The assigned pipeline workstation is offline.",
                    "PipelineNoPlannerModelConfigured" => "No Planner model is configured for this project.",
                    "PipelinePlannerModelMissing" => "The configured Planner model no longer exists.",
                    "PipelineContextSizeInvalid" => "The configured Planner model has an invalid context size.",
                    _ => "The pipeline prerequisites are not satisfied."
                };
                return Result.Failure<PipelineSessionDto>(message, ErrorKind.Conflict);
            }

            var workstation = await ProjectGitSyncPreflight.ResolveTaskWorkstationAsync(
                db, task, DateTime.UtcNow, ct, command.Request.DeviceId);
            if (workstation.BlockedReason is not null || workstation.Device is null)
                return Result.Failure<PipelineSessionDto>(
                    ProjectGitSyncPreflight.WorkstationBlockedMessage(workstation.BlockedReason),
                    ErrorKind.Conflict);
            var pipelineDevice = workstation.Device;
            var repositorySync = await ProjectGitSyncPreflight.EvaluateAsync(
                db, task.ProjectId, pipelineDevice, ct);
            if (repositorySync.InProgress)
                return Result.Failure<PipelineSessionDto>(
                    "GitSync is still pending or running on the workstation pinned to this task. Wait for it to finish before starting the pipeline.",
                    ErrorKind.Conflict);
            // Validate the domain transition before resolving the model; the guarded update below remains the durable concurrency boundary.
            var expectedStatus = task.Status;
            try
            {
                task.StartPipeline();
            }
            catch (InvalidOperationException exception)
            {
                return Result.Failure<PipelineSessionDto>(exception.Message, ErrorKind.Conflict);
            }

            SpawnedSession spawned;
            try
            {
                spawned = await _spawner.SpawnAsync(
                    db, task.ProjectId, PipelineRole.Planner, task.Id, ct);
                if (spawned.ModelBackendId is null)
                    return Result.Failure<PipelineSessionDto>(
                        "The Planner model could not be resolved. Check the project's Planner model binding.",
                        ErrorKind.Conflict);
            }
            catch (Exception exception)
            {
                if (exception is OperationCanceledException && ct.IsCancellationRequested)
                    throw;
                return Result.Failure<PipelineSessionDto>(exception.Message, ErrorCodes.InternalError);
            }


            var plannerBackendOwnerId = await db.LocalModelBackends
                .Where(backend => backend.Id == spawned.ModelBackendId.Value)
                .Select(backend => (Guid?)backend.UserId)
                .FirstOrDefaultAsync(ct);
            if (plannerBackendOwnerId is { } backendOwnerId && backendOwnerId != pipelineDevice.UserId)
                return Result.Failure<PipelineSessionDto>(
                    "The selected workstation belongs to a different user than the configured Planner model backend. Select a workstation owned by the model owner, or bind a model owned by the selected workstation user before starting this task.",
                    ErrorCodes.PipelineModelRuntimeOwnerMismatch, ErrorKind.Conflict);

            if (!await ProjectGitSyncPreflight.TryPinTaskWorkstationAsync(db, task.Id, pipelineDevice.Id, ct))
                return Result.Failure<PipelineSessionDto>(
                    "The task was pinned to a different workstation concurrently. Reload the task before starting the pipeline.",
                    ErrorKind.Conflict);

            // Retain the guarded update as a defense against task-state changes by writers
            // that do not participate in the project-level GitSync lock.
            var transition = await GuardedTransition.TryAsync(
                db.Tasks.Where(candidate => candidate.Id == task.Id),
                candidate => candidate.PipelineStage == null && candidate.Status == expectedStatus,
                candidate => candidate.PipelineStage == task.PipelineStage && candidate.Status == task.Status,
                update => update
                    .SetProperty(candidate => candidate.PipelineStage, candidate => task.PipelineStage)
                    .SetProperty(candidate => candidate.Status, candidate => task.Status),
                ct);
            if (transition != GuardedTransitionResult.Applied)
                return Result.Failure<PipelineSessionDto>(
                    "Pipeline state changed while starting; retry.", ErrorKind.Conflict);

            var projectName = await PipelineSupport.ProjectNameAsync(db, task.ProjectId, ct);
            var profileInstructions = await PipelineSupport.RoleInstructionsAsync(
                db, task.ProjectId, PipelineRole.Planner, ct);
            var session = PipelineSession.Create(
                task.Id,
                task.ProjectId,
                PipelineRole.Planner,
                SessionPrompts.Planner(task, projectName, profileInstructions),
                null,
                spawned.ModelBackendId,
                spawned.LaunchSpec);
            db.PipelineSessions.Add(session);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            return Result.Ok(PipelineMappers.ToDto(session));
        });
    }
}
/// <summary>
/// Marks a Ready pipeline session launched.
/// </summary>
public class LaunchSessionHandler : ICommandHandler<LaunchSessionCommand, Result<PipelineSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly ISecretProtector? _secrets;

    public LaunchSessionHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? authorization = null,
        ISecretProtector? secrets = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
        _secrets = secrets;
    }

    public async Task<Result<PipelineSessionDto>> HandleAsync(LaunchSessionCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            // Reset state before a strategy retry and keep reads, state transition, and command insert
            // in the same transaction. This is required by Npgsql's retrying execution strategy.
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var session = await db.PipelineSessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == command.Request.SessionId, ct);
            if (session is null)
                return Result.Failure<PipelineSessionDto>("Session not found.");

            var initialTask = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == session.TaskId && t.ProjectId == session.ProjectId, ct);
            if (initialTask is null)
                return Result.Failure<PipelineSessionDto>("Task not found.");

            var initialPermission = await PipelineExecutionAuthorization.CanLaunchAsync(
                db, _authorization, command.Actor, initialTask, session, ct);
            if (!initialPermission.Success)
                return Result.Failure<PipelineSessionDto>(initialPermission);

            // Authorize before taking the project lock. The same authorization is
            // repeated after reloading the session/task below to close the race window.
            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, session.ProjectId, ct))
                return Result.Failure<PipelineSessionDto>("Project not found.", ErrorKind.NotFound);

            var task = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == session.TaskId && t.ProjectId == session.ProjectId, ct);
            if (task is null)
                return Result.Failure<PipelineSessionDto>("Task not found.");

            var permission = await PipelineExecutionAuthorization.CanLaunchAsync(
                db, _authorization, command.Actor, task, session, ct);
            if (!permission.Success)
                return Result.Failure<PipelineSessionDto>(permission);

            var releaseBlock = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
                db, task.ProjectId, [task.MilestoneId], ct);
            if (releaseBlock is not null)
                return Result.Failure<PipelineSessionDto>(releaseBlock, ErrorKind.Conflict);

            if (await PipelineSupport.HasRunningPipelineCommandForTaskAsync(
                db, task.ProjectId, task.Id, ct))
                return Result.Failure<PipelineSessionDto>(
                    "A previous Pipeline workstation command is still running. Wait for its stop acknowledgement or command recovery before launching another session.",
                    ErrorKind.Conflict);

            if (session.Role == PipelineRole.Planner)
            {
                if (task.PipelineStage is not (TaskPipelineStage.Planning or TaskPipelineStage.Executing))
                    return Result.Failure<PipelineSessionDto>(
                        $"Cannot launch Planner while the pipeline is in stage {task.PipelineStage ?? TaskPipelineStage.None}.");

                // Serialize Planner launches against Actor starts on the task row.
                var locked = await PipelineSupport.LockPlannerPipelineAsync(db, task.Id, ct);
                if (locked == 0)
                    return Result.Failure<PipelineSessionDto>("Pipeline state changed while launching Planner; retry.");

                var anotherPlannerIsOpen = await db.PipelineSessions.AnyAsync(s =>
                    s.TaskId == task.Id
                    && s.Role == PipelineRole.Planner
                    && s.Id != session.Id
                    && (s.Status == SessionStatus.Ready
                        || s.Status == SessionStatus.Active
                        || s.Status == SessionStatus.WaitingForUser), ct);
                if (anotherPlannerIsOpen)
                    return Result.Failure<PipelineSessionDto>("Another Planner session is already queued or running for this task.");

                if (await PipelineSupport.HasOpenActorSessionAsync(db, task.Id, null, ct))
                    return Result.Failure<PipelineSessionDto>(
                        "An Actor session is still open. Wait for it to finish before launching Planner.");
            }
            else if (session.Role == PipelineRole.Actor)
            {
                // Serialize Actor launches against Planner starts on the task row.
                var entered = await PipelineSupport.EnterExecutingClaimAsync(db, task.Id, ct);
                if (entered == 0)
                    return Result.Failure<PipelineSessionDto>("Pipeline state changed while launching; retry.");

                if (await PipelineSupport.HasOpenPlannerSessionAsync(db, task.Id, ct))
                    return Result.Failure<PipelineSessionDto>(
                        "The Planner session is still open. Wait for it to finish before launching an Actor.");

                if (session.SubtaskId is not { } boundActorSubtaskId)
                    return Result.Failure<PipelineSessionDto>("Actor session is not bound to a subtask.");

                var actorSubtask = await db.Subtasks.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == boundActorSubtaskId && s.TaskId == task.Id, ct);
                if (actorSubtask is null)
                    return Result.Failure<PipelineSessionDto>("Actor subtask not found.");

                if (await PipelineSupport.HasOpenActorSessionAsync(db, task.Id, session.Id, ct))
                    return Result.Failure<PipelineSessionDto>(
                        "Another Actor session is already queued or running for this task.");

                if (await PipelineSupport.HasEarlierUnfinishedSubtaskAsync(
                    db, task.Id, actorSubtask.Id, ct))
                    return Result.Failure<PipelineSessionDto>(
                        "An earlier subtask is still unfinished. Complete or recover it before launching the next Actor.");
            }
            else if (session.Role == PipelineRole.Review && task.PipelineStage != TaskPipelineStage.Reviewing)
            {
                return Result.Failure<PipelineSessionDto>(
                    $"Cannot launch Review while the pipeline is in stage {task.PipelineStage ?? TaskPipelineStage.None}.");
            }

            var workstation = await ProjectGitSyncPreflight.ResolveTaskWorkstationAsync(
                db, task, DateTime.UtcNow, ct, command.Request.DeviceId);
            if (workstation.BlockedReason is not null || workstation.Device is null)
                return Result.Failure<PipelineSessionDto>(
                    ProjectGitSyncPreflight.WorkstationBlockedMessage(workstation.BlockedReason),
                    ErrorKind.Conflict);
            var selectedDevice = workstation.Device;
            var configuredRuntime = ProjectGitSyncPreflight.ReadAgentRuntime(selectedDevice.WorkstationJson);
            var activeRuntime = ProjectGitSyncPreflight.ReadActiveAgentRuntime(selectedDevice.ProbeJson);
            if (configuredRuntime is null
                || activeRuntime is null
                || !string.Equals(configuredRuntime, activeRuntime, StringComparison.Ordinal))
            {
                return Result.Failure<PipelineSessionDto>(
                    $"The configured and active workstation runtimes do not match. Configured: '{configuredRuntime ?? "unknown"}'; active: '{activeRuntime ?? "unknown"}'. Restart the workstation client after changing its runtime.",
                    ErrorKind.Conflict);
            }
            if (!ProjectGitSyncPreflight.IsActiveAgentRuntimeReady(selectedDevice.ProbeJson))
            {
                return Result.Failure<PipelineSessionDto>(
                    $"The active '{activeRuntime}' workstation runtime reports that it is unavailable or unhealthy. Check runtime diagnostics and retry after it becomes ready.",
                    ErrorKind.Conflict);
            }
            if (session.Role == PipelineRole.Actor && session.SubtaskId is { } mcpSubtaskId)
            {
                var actorGrants = await db.Subtasks.AsNoTracking()
                    .Where(subtask => subtask.Id == mcpSubtaskId && subtask.TaskId == task.Id)
                    .Select(subtask => subtask.AllowedMcpTools)
                    .FirstOrDefaultAsync(ct) ?? [];
                var externalGrants = actorGrants
                    .Where(tool => tool.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (externalGrants.Length > 0)
                {
                    if (_secrets is null)
                        return Result.Failure<PipelineSessionDto>(
                            "The server cannot verify local MCP approval for this Actor. The launch was rejected.", ErrorKind.Conflict);

                    if (!TryReadMasterMcpSwitch(selectedDevice.WorkstationJson))
                        return Result.Failure<PipelineSessionDto>(
                            "The workstation-wide AllowProjectMcpServers master switch is off on the task's pinned workstation.", ErrorKind.Conflict);

                    var project = await db.Projects.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(row => row.Id == task.ProjectId, ct);
                    if (project is null)
                        return Result.Failure<PipelineSessionDto>("Project not found.", ErrorKind.NotFound);

                    var loadedServers = ListProjectMcpServersHandler.ReadStored(project.McpServersCipher, _secrets);
                    if (!loadedServers.Success)
                        return Result.Failure<PipelineSessionDto>(loadedServers.Error ?? "Project MCP configuration could not be read.", ErrorKind.Conflict);

                    var servers = loadedServers.Value ?? [];
                    var names = servers.Select(server => server.Name).ToArray();
                    foreach (var grant in externalGrants)
                    {
                        var server = servers.FirstOrDefault(candidate => candidate.Enabled
                            && McpServerGrantPolicy.IsGrantedToServer(candidate.Name, names, [grant]));
                        if (server is null)
                            return Result.Failure<PipelineSessionDto>(
                                $"Actor MCP grant '{grant}' no longer matches an enabled project server. Recreate the subtask with an explicit valid grant.", ErrorKind.Conflict);

                        var descriptor = ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(task.ProjectId, server);
                        if (!ProjectMcpApprovalFingerprint.IsReportedApproved(
                            selectedDevice.WorkstationJson, task.ProjectId, server.Name, descriptor))
                            return Result.Failure<PipelineSessionDto>(
                                $"MCP server '{server.Name}' is no longer reported as locally approved by the workstation pinned to this task. Approve it locally and recreate or retry the Actor launch.", ErrorKind.Conflict);
                    }
                }
            }

            var repositorySync = await ProjectGitSyncPreflight.EvaluateAsync(
                db, session.ProjectId, selectedDevice, ct);
            if (repositorySync.InProgress)
                return Result.Failure<PipelineSessionDto>(
                    "GitSync is still pending or running on the workstation pinned to this task. Wait for it to finish before launching the pipeline session.",
                    ErrorKind.Conflict);
            if (session.ModelBackendId is not { } backendId)
                return Result.Failure<PipelineSessionDto>("No model backend is configured for this pipeline session.");
            var backend = await db.LocalModelBackends
                .FirstOrDefaultAsync(b => b.Id == backendId, ct);
            if (backend is null)
                return Result.Failure<PipelineSessionDto>("The configured pipeline model backend was not found.");

            if (backend.UserId != selectedDevice.UserId)
            {
                const string mismatchReason =
                    "The selected workstation is owned by a different user than this session's model backend. " +
                    "Bind a model owned by the pinned workstation user; provider credentials and local model assets are not shared across users.";

                var failedSession = await db.PipelineSessions
                    .FirstOrDefaultAsync(row => row.Id == session.Id && row.Status == SessionStatus.Ready, ct);
                if (failedSession is null)
                    return Result.Failure<PipelineSessionDto>(
                        "Session state changed while validating model ownership; reload before retrying.",
                        ErrorKind.Conflict);
                failedSession.Fail(mismatchReason);

                if (session.Role == PipelineRole.Actor && session.SubtaskId is { } mismatchedActorSubtaskId)
                {
                    var actorSubtask = await db.Subtasks
                        .FirstOrDefaultAsync(row => row.Id == mismatchedActorSubtaskId && row.TaskId == task.Id, ct);
                    if (actorSubtask is not null
                        && actorSubtask.Status is not (SubtaskStatus.Done or SubtaskStatus.Failed))
                    {
                        actorSubtask.ForceFail(mismatchReason);
                        var reportAttempt = await db.TaskWorkspaceSections.CountAsync(section =>
                            section.TaskId == task.Id
                            && section.AuthorSubtaskId == actorSubtask.Id
                            && section.Kind == "Report", ct) + 1;
                        db.TaskWorkspaceSections.Add(TaskWorkspaceReports.Create(
                            task.Id, task.ProjectId, actorSubtask.Id, reportAttempt,
                            mismatchReason, null, failedSession.Id, actorSubtask.ProfileKey));
                        await PipelineSupport.StopActorSessionsAndCancelCommandsAsync(
                            db, task.ProjectId, task.Id, actorSubtask.Id, ct);
                    }
                }

                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Result.Failure<PipelineSessionDto>(
                    mismatchReason,
                    ErrorCodes.PipelineModelRuntimeOwnerMismatch,
                    ErrorKind.Conflict);
            }

            if (!await ProjectGitSyncPreflight.TryPinTaskWorkstationAsync(db, task.Id, selectedDevice.Id, ct))
                return Result.Failure<PipelineSessionDto>(
                    "The task was pinned to a different workstation concurrently. Reload the task before launching the pipeline session.",
                    ErrorKind.Conflict);

            if (backend.ContextSize <= 0)
                return Result.Failure<PipelineSessionDto>("PipelineContextSizeInvalid");

            var model = ChatModelSelection.ResolveBackendModelId(
                backend.BackendType, backend.Name, backend.ProviderModelId);
            var profileKey = session.Role == PipelineRole.Actor && session.SubtaskId is { } actorSubtaskId
                ? await db.Subtasks.Where(subtask => subtask.Id == actorSubtaskId && subtask.TaskId == task.Id)
                    .Select(subtask => subtask.ProfileKey).FirstOrDefaultAsync(ct)
                : null;
            var profile = BuiltInAgentProfiles.Resolve(profileKey, session.SubtaskId is { } subId
                ? await db.Subtasks.Where(subtask => subtask.Id == subId && subtask.TaskId == task.Id)
                    .Select(subtask => subtask.ProfileSnapshotJson).FirstOrDefaultAsync(ct)
                : null);
            var agentMode = profile?.Mode == AgentProfileMode.Plan ? "plan" : "build";
            var commandsEnabled = profile?.CommandsEnabled ?? true;
            // Only explicit levels supported by OpenAI-compatible APIs are forwarded.
            // "medium", "low-medium" and unset values are not portable across local model
            // chat templates; omission preserves the model/template default.
            var payloadFields = new Dictionary<string, object?>
            {
                ["projectId"] = session.ProjectId,
                ["taskId"] = session.TaskId,
                ["subtaskId"] = session.SubtaskId,
                ["sessionId"] = session.Id,
                ["role"] = session.Role.ToString(),
                ["title"] = $"{session.Role} · {task.Title}",
                ["prompt"] = session.PromptContext,
                ["model"] = model,
                ["contextLimit"] = backend.ContextSize,
                ["agentMode"] = agentMode,
                ["commandsEnabled"] = commandsEnabled,
                ["reportsDiff"] = profile?.ReportsDiff ?? true,
                ["runtime"] = configuredRuntime
            };
            if (BuiltInAgentProfiles.ResolveApiReasoningEffort(profile?.Effort) is { } reasoningEffort)
                payloadFields["reasoningEffort"] = reasoningEffort;

            var payload = JsonSerializer.Serialize(payloadFields);
            var pipelineCommand = WorkstationCommand.Create(
                selectedDevice.Id,
                WorkstationCommandKind.RunPipelineSession,
                payload,
                session.ProjectId,
                selectedDevice.UserId);

            try
            {
                session.Launch();
            }
            catch (InvalidOperationException ex)
            {
                return Result.Failure<PipelineSessionDto>(ex.Message, ErrorCodes.InternalError);
            }

            var launched = await db.PipelineSessions
                .Where(s => s.Id == session.Id && s.Status == SessionStatus.Ready)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(s => s.Status, session.Status)
                    .SetProperty(s => s.ExternalSessionId, session.ExternalSessionId)
                    .SetProperty(s => s.LaunchedAt, session.LaunchedAt), ct);
            if (launched == 0)
                return Result.Failure<PipelineSessionDto>("Session state changed while launching; retry.");

            db.WorkstationCommands.Add(pipelineCommand);
            await db.SaveChangesAsync(ct);

            await transaction.CommitAsync(ct);
            return Result.Ok(PipelineMappers.ToDto(session));
        });
    }

    private static bool TryReadMasterMcpSwitch(string? workstationJson)
    {
        if (string.IsNullOrWhiteSpace(workstationJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(workstationJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "allowProjectMcpServers", StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind == JsonValueKind.True;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }

}
/// <summary>
/// Closes an approved pipeline. Requires review notes and a completed review check.
/// </summary>
public class ApprovePipelineHandler : ICommandHandler<ApprovePipelineCommand, Result<PipelineStateDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuthorizationService _authorization;

    public ApprovePipelineHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null)
    {
    }

    public ApprovePipelineHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
        : this(dbFactory, new ContentWriter(), authorization)
    {
    }

    public ApprovePipelineHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<PipelineStateDto>> HandleAsync(ApprovePipelineCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var task = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == command.Request.TaskId, ct);
            if (task is null)
                return Result.Failure<PipelineStateDto>("Task not found.");
            if (!command.Actor.IsHuman || command.Actor.UserId is null)
                return Result.Forbidden<PipelineStateDto>("A verified human actor is required to approve a pipeline.");

            var permission = await _authorization.CanAsync(
                db, command.Actor, ResourceType.Pipeline, AuthAction.Administer,
                projectId: task.ProjectId, ct: ct);
            if (!permission.Success)
                return Result.Failure<PipelineStateDto>(permission);

            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, task.ProjectId, ct))
                return Result.Failure<PipelineStateDto>("Project not found.", ErrorKind.NotFound);
            var releaseBlock = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
                db, task.ProjectId, [task.MilestoneId], ct);
            if (releaseBlock is not null)
                return Result.Failure<PipelineStateDto>(releaseBlock, ErrorKind.Conflict);
            task = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == command.Request.TaskId, ct);
            if (task is null)
                return Result.Failure<PipelineStateDto>("Task not found.");
            permission = await _authorization.CanAsync(
                db, command.Actor, ResourceType.Pipeline, AuthAction.Administer,
                projectId: task.ProjectId, ct: ct);
            if (!permission.Success)
                return Result.Failure<PipelineStateDto>(permission);
            if (task.PipelineStage != TaskPipelineStage.Approved)
                return Result.Failure<PipelineStateDto>("Pipeline is not approved.");

            var notes = command.Request.Note;
            if (string.IsNullOrWhiteSpace(notes))
            {
                notes = await db.ReviewVerdicts
                    .Where(v => v.TaskId == task.Id && v.Kind == ReviewVerdictKind.Approve)
                    .OrderByDescending(v => v.CreatedAt).ThenByDescending(v => v.Id)
                    .Select(v => v.Note)
                    .FirstOrDefaultAsync(ct);
            }
            if (string.IsNullOrWhiteSpace(notes))
                return Result.Failure<PipelineStateDto>("No review notes available to close the pipeline.");
            notes = await PipelineSupport.AppendProposalInboxSummaryAsync(
                db, task.ProjectId, task.Id, notes, ct);

            var runs = await db.ReviewRuns.Where(r => r.TaskId == task.Id).ToListAsync(ct);
            if (!runs.Any(r => r.IsCheckProof()))
                return Result.Failure<PipelineStateDto>("Close requires a completed review check.");

            var expectedStatus = task.Status;
            var expectedContentRevision = task.ContentRevision;
            try
            {
                task.ClosePipeline(notes);
            }
            catch (InvalidOperationException ex)
            {
                return Result.Failure<PipelineStateDto>(ex.Message, ErrorKind.Conflict);
            }

            foreach (var session in await PipelineSupport.OpenSessionsAsync(db, task.Id, null, ct))
                session.Close();

            var updated = await db.Tasks
                .Where(t => t.Id == task.Id
                    && t.PipelineStage == TaskPipelineStage.Approved
                    && t.Status == expectedStatus
                    && t.ContentRevision == expectedContentRevision)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.PipelineStage, task.PipelineStage)
                    .SetProperty(t => t.Status, task.Status)
                    .SetProperty(t => t.ReviewNotes, task.ReviewNotes)
                    .SetProperty(t => t.CompletedAt, task.CompletedAt)
                    .SetProperty(t => t.ContentRevision, task.ContentRevision), ct);
            if (updated == 0)
                return Result.Failure<PipelineStateDto>("Pipeline state or content changed while closing; retry.");

            if (task.ContentRevision != expectedContentRevision)
            {
                var attribution = ContentAttribution.FromActor(command.Actor);
                if (attribution.Type is null || attribution.Id is null)
                    return Result.Failure<PipelineStateDto>("A verified human actor is required to approve a pipeline.", ErrorKind.Forbidden);
                _contentWriter.AddVersion(db, task, attribution.Type, attribution.Id);
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Result.Ok(await PipelineSupport.StateAsync(db, task, ct));
        });
    }
}
/// <summary>
/// Closes a pipeline without that check. Fails unless the actor is privileged.
/// </summary>
public class ForceClosePipelineHandler : ICommandHandler<ForceClosePipelineCommand, Result<PipelineStateDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ContentWriter _contentWriter;
    private readonly IAuthorizationService _authorization;

    public ForceClosePipelineHandler(IBeaconDbFactory dbFactory)
        : this(dbFactory, new ContentWriter(), null)
    {
    }

    public ForceClosePipelineHandler(
        IBeaconDbFactory dbFactory,
        ContentWriter contentWriter,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _contentWriter = contentWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<PipelineStateDto>> HandleAsync(ForceClosePipelineCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var task = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == command.Request.TaskId, ct);
            if (task is null)
                return Result.Failure<PipelineStateDto>("Task not found.");

            var initialPermission = await AuthorizeForceCloseAsync(
                db, command.Actor, command.WorkerToken, task, ct);
            if (!initialPermission.Success)
                return Result.Failure<PipelineStateDto>(initialPermission);

            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, task.ProjectId, ct))
                return Result.Failure<PipelineStateDto>("Project not found.", ErrorKind.NotFound);
            var releaseBlock = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
                db, task.ProjectId, [task.MilestoneId], ct);
            if (releaseBlock is not null)
                return Result.Failure<PipelineStateDto>(releaseBlock, ErrorKind.Conflict);
            task = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == command.Request.TaskId, ct);
            if (task is null)
                return Result.Failure<PipelineStateDto>("Task not found.");

            var permission = await AuthorizeForceCloseAsync(
                db, command.Actor, command.WorkerToken, task, ct);
            if (!permission.Success)
                return Result.Failure<PipelineStateDto>(permission);

            var reason = command.Request.Reason?.Trim();
            var marker = string.IsNullOrEmpty(reason)
                ? "force-closed without review"
                : $"force-closed without review: {reason}";
            marker = await PipelineSupport.AppendProposalInboxSummaryAsync(
                db, task.ProjectId, task.Id, marker, ct);

            var expectedStatus = task.Status;
            var expectedStage = task.PipelineStage;
            var expectedContentRevision = task.ContentRevision;
            try
            {
                task.ClosePipeline(marker);
            }
            catch (InvalidOperationException ex)
            {
                return Result.Failure<PipelineStateDto>(ex.Message, ErrorKind.Conflict);
            }

            foreach (var session in await PipelineSupport.OpenSessionsAsync(db, task.Id, null, ct))
                session.Close();

            var updated = await db.Tasks
                .Where(t => t.Id == task.Id
                    && t.Status == expectedStatus
                    && t.PipelineStage == expectedStage
                    && t.ContentRevision == expectedContentRevision)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.PipelineStage, task.PipelineStage)
                    .SetProperty(t => t.Status, task.Status)
                    .SetProperty(t => t.ReviewNotes, task.ReviewNotes)
                    .SetProperty(t => t.CompletedAt, task.CompletedAt)
                    .SetProperty(t => t.ContentRevision, task.ContentRevision), ct);
            if (updated == 0)
                return Result.Failure<PipelineStateDto>("Pipeline state or content changed while force-closing; retry.");

            if (task.ContentRevision != expectedContentRevision)
            {
                var attribution = ContentAttribution.FromActor(command.Actor);
                if (attribution.Type is null)
                    attribution = ("System", "pipeline-force-close");
                _contentWriter.AddVersion(db, task, attribution.Type, attribution.Id);
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Result.Ok(await PipelineSupport.StateAsync(db, task, ct));
        });
    }

    private async Task<Result> AuthorizeForceCloseAsync(
        IBeaconDb db,
        ActorContext actor,
        string? workerToken,
        TaskItem task,
        CancellationToken ct)
    {
        if (actor.IsWorker)
        {
            var workerAuthorized = WorkerHasAccess(workerToken)
                && PipelineExecutionAuthorization.CanDispatchInternally(actor, task).Success;
            return workerAuthorized
                ? Result.Ok()
                : Result.Forbidden("Force close requires admin privileges.");
        }

        var permission = await _authorization.CanAsync(
            db, actor, ResourceType.Pipeline, AuthAction.Administer,
            projectId: task.ProjectId, ct: ct);
        if (permission.Success)
            return permission;
        return permission.Kind == ErrorKind.Forbidden
            ? Result.Forbidden("Force close requires admin privileges.")
            : permission;
    }

    private static bool WorkerHasAccess(string? suppliedWorkerToken)
    {
        var workerToken = Environment.GetEnvironmentVariable("BEACON_WORKER_TOKEN");
        if (string.IsNullOrEmpty(workerToken) || string.IsNullOrEmpty(suppliedWorkerToken))
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(suppliedWorkerToken),
            Encoding.UTF8.GetBytes(workerToken));
    }
}
/// <summary>
/// Creates a fresh session from a failed or closed pipeline attempt while preserving the original attempt.
/// </summary>
public sealed class RetryPipelineSessionHandler : ICommandHandler<RetryPipelineSessionCommand, Result<PipelineSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ISessionSpawner _spawner;
    private readonly IAuthorizationService _authorization;

    public RetryPipelineSessionHandler(
        IBeaconDbFactory dbFactory,
        ISessionSpawner spawner,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _spawner = spawner;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<PipelineSessionDto>> HandleAsync(RetryPipelineSessionCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var previous = await db.PipelineSessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == command.Request.SessionId, ct);
            if (previous is null)
                return Result.Failure<PipelineSessionDto>("Session not found.");

            var initialTask = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == previous.TaskId && t.ProjectId == previous.ProjectId, ct);
            if (initialTask is null)
                return Result.Failure<PipelineSessionDto>("Task not found.");

            var initialPermission = await PipelineExecutionAuthorization.CanManageLifecycleAsync(
                db, _authorization, command.Actor, initialTask, ct);
            if (!initialPermission.Success)
                return Result.Failure<PipelineSessionDto>(initialPermission);

            if (previous.Status is not (SessionStatus.Failed or SessionStatus.Closed))
                return Result.Failure<PipelineSessionDto>("Only failed or closed sessions can be retried.");

            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, previous.ProjectId, ct))
                return Result.Failure<PipelineSessionDto>("Project not found.", ErrorKind.NotFound);

            var task = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == previous.TaskId && t.ProjectId == previous.ProjectId, ct);
            if (task is null)
                return Result.Failure<PipelineSessionDto>("Task not found.");
            if (previous.ProjectId != task.ProjectId)
                return Result.Failure<PipelineSessionDto>("Forbidden.", ErrorKind.Forbidden);

            var permission = await PipelineExecutionAuthorization.CanManageLifecycleAsync(
                db, _authorization, command.Actor, task, ct);
            if (!permission.Success)
                return Result.Failure<PipelineSessionDto>(permission);

            var releaseBlock = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
                db, task.ProjectId, [task.MilestoneId], ct);
            if (releaseBlock is not null)
                return Result.Failure<PipelineSessionDto>(releaseBlock, ErrorKind.Conflict);

            if (await PipelineSupport.HasRunningPipelineCommandForTaskAsync(
                db, task.ProjectId, task.Id, ct))
                return Result.Failure<PipelineSessionDto>(
                    "A previous Pipeline workstation command is still running. Wait for its stop acknowledgement or command recovery before retrying a session.",
                    ErrorKind.Conflict);

            var expectedStage = previous.Role switch
            {
                PipelineRole.Planner => task.PipelineStage is TaskPipelineStage.Planning or TaskPipelineStage.Executing,
                PipelineRole.Actor => task.PipelineStage is TaskPipelineStage.Executing or TaskPipelineStage.ReopenedForRevision,
                PipelineRole.Review => task.PipelineStage == TaskPipelineStage.Reviewing,
                _ => false
            };
            if (!expectedStage)
                return Result.Failure<PipelineSessionDto>($"Cannot retry {previous.Role} session while the pipeline is in stage {task.PipelineStage}.");
            if (previous.AttemptNumber == int.MaxValue)
                return Result.Failure<PipelineSessionDto>(
                    "The Pipeline retry lineage counter is exhausted for this session.",
                    ErrorKind.Conflict);

            if (previous.Role == PipelineRole.Planner)
            {
                // Planner retries share the task-row claim with Actor starts/launches.
                var locked = await PipelineSupport.LockPlannerPipelineAsync(db, task.Id, ct);
                if (locked == 0)
                    return Result.Failure<PipelineSessionDto>("Pipeline state changed while retrying Planner; retry.");

                if (await PipelineSupport.HasOpenActorSessionAsync(db, task.Id, null, ct))
                    return Result.Failure<PipelineSessionDto>(
                        "Cannot retry Planner while an Actor session is queued or running.");

                if (await PipelineSupport.HasOpenPlannerSessionAsync(db, task.Id, ct))
                    return Result.Failure<PipelineSessionDto>(
                        "Cannot retry Planner while another Planner session is queued or running.");
            }
            else if (previous.Role == PipelineRole.Actor)
            {
                // Manual retries must obey the same single-Actor slot and Planner exclusion
                // as automatic dispatch.
                var entered = await PipelineSupport.EnterExecutingClaimAsync(db, task.Id, ct);
                if (entered == 0)
                    return Result.Failure<PipelineSessionDto>("Pipeline state changed while retrying Actor; retry.");

                if (await PipelineSupport.HasOpenPlannerSessionAsync(db, task.Id, ct))
                    return Result.Failure<PipelineSessionDto>(
                        "Cannot retry Actor while the Planner session is still open.");

                if (await PipelineSupport.HasOpenActorSessionAsync(db, task.Id, previous.Id, ct))
                    return Result.Failure<PipelineSessionDto>("Cannot retry this Actor while another Actor session is queued or running.");
            }

            if (previous.SubtaskId is { } subtaskId)
            {
                var originalSubtask = await db.Subtasks
                    .FirstOrDefaultAsync(s => s.Id == subtaskId && s.TaskId == task.Id, ct);
                if (originalSubtask is null)
                    return Result.Failure<PipelineSessionDto>("The original subtask no longer exists.");
                if (originalSubtask.Status == SubtaskStatus.Done)
                    return Result.Failure<PipelineSessionDto>("A completed subtask cannot be retried.");
                if (previous.Role == PipelineRole.Actor)
                {
                    if (await PipelineSupport.HasEarlierUnfinishedSubtaskAsync(
                        db, task.Id, originalSubtask.Id, ct))
                        return Result.Failure<PipelineSessionDto>(
                            "An earlier subtask is still unfinished. Complete or recover it before retrying the next Actor.");
                    originalSubtask.PrepareRetry();
                }
            }

            var hasOpenAttempt = await db.PipelineSessions.AnyAsync(s =>
                s.TaskId == previous.TaskId
                && s.SubtaskId == previous.SubtaskId
                && s.Role == previous.Role
                && (s.Status == SessionStatus.Ready || s.Status == SessionStatus.Active || s.Status == SessionStatus.WaitingForUser), ct);
            if (hasOpenAttempt)
                return Result.Failure<PipelineSessionDto>("An open session already exists for this pipeline role.");

            SpawnedSession spawned;
            try
            {
                spawned = await _spawner.SpawnAsync(db, previous.ProjectId, previous.Role, previous.TaskId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Result.Failure<PipelineSessionDto>(ex.Message, ErrorCodes.InternalError);
            }

            if (spawned.ModelBackendId is null)
                return Result.Failure<PipelineSessionDto>("No model is configured for this pipeline role. Configure the matching phase or role binding before retrying.");

            var retry = PipelineSession.Create(
                previous.TaskId,
                previous.ProjectId,
                previous.Role,
                previous.PromptContext,
                previous.SubtaskId,
                spawned.ModelBackendId,
                spawned.LaunchSpec,
                retryOfSessionId: previous.Id,
                attemptNumber: previous.AttemptNumber + 1);
            db.PipelineSessions.Add(retry);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Result.Ok(PipelineMappers.ToDto(retry));
        });
    }
}
