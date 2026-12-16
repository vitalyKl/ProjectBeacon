namespace ProjectBeacon.Application.Devices;

using Application.Agents;
using Application.Auth;
using Application.Authorization;
using Application.Common;
using Application.Tasks;
using Application.Security;
using Domain.Entities.Devices;
using Domain.Entities.Projects;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Nodes;
/// <summary>
/// Queues a command for an online device. Project commands need a runtime, and the payload is sandboxed.
/// </summary>
public class EnqueueCommandHandler : ICommandHandler<EnqueueCommandCommand, Result<WorkstationCommandDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly TimeProvider _timeProvider;
    private readonly IAuthorizationService _authorization;

    public EnqueueCommandHandler(
        IBeaconDbFactory dbFactory,
        TimeProvider? timeProvider = null,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<WorkstationCommandDto>> HandleAsync(EnqueueCommandCommand command, CancellationToken ct = default)
    {
        var descriptor = WorkstationCommandCatalog.Get(command.Request.Kind);
        if (!descriptor.Enabled)
            return Result.Failure<WorkstationCommandDto>("This workstation command has been retired.", ErrorKind.Validation);
        if (command.Request.Kind == WorkstationCommandKind.GitSync)
            return Result.Forbidden<WorkstationCommandDto>(
                "GitSync must be requested through the project GitSync endpoint.");
        if (command.Request.Kind == WorkstationCommandKind.RunPipelineSession)
            return Result.Forbidden<WorkstationCommandDto>(
                "Pipeline session commands can only be queued by trusted Pipeline lifecycle workflows.");
        if (command.Request.Kind == WorkstationCommandKind.CancelRunningCommand)
            return Result.Forbidden<WorkstationCommandDto>(
                "Cancellation commands can only be queued by trusted server cancellation workflows.");
        if (command.Request.Kind == WorkstationCommandKind.GitLand && !command.Request.TrustedGitLand)
            return Result.Forbidden<WorkstationCommandDto>(
                "GitLand commands can only be queued by the landing workflow.");
        if (command.Request.Kind == WorkstationCommandKind.ReleasePrepare && !command.Request.TrustedReleasePrepare)
            return Result.Forbidden<WorkstationCommandDto>(
                "ReleasePrepare commands can only be queued by the authorized Release Management workflow.");
        if (command.Request.Kind == WorkstationCommandKind.ApplyProposalPatch)
            return Result.Forbidden<WorkstationCommandDto>(
                "Proposal patches can only be queued by the proposal review workflow.");
        await using var db = _dbFactory.CreateDbContext();
        var device = await db.DaemonDevices.FirstOrDefaultAsync(d => d.Id == command.Request.DeviceId, ct);
        if (device is null || device.IsRevoked || device.UserId != command.Request.UserId)
            return Result.Failure<WorkstationCommandDto>("Device not found.");
        if (!device.IsOnline(_timeProvider.GetUtcNow().UtcDateTime))
            return Result.Failure<WorkstationCommandDto>("Device is not connected.", ErrorKind.Conflict);

        if (command.Request.ProjectId is { } projectId
            && !await HasProjectRuntimeAccessAsync(db, projectId, command.Request.UserId, ct))
            return Result.Failure<WorkstationCommandDto>("Project not found.");

        string? payloadJson = command.Request.PayloadJson;
        string? localRoot = null;
        if (command.Request.Kind == WorkstationCommandKind.SaveWorkstation)
        {
            if (!DesiredState.TryStampWorkstation(payloadJson, out var stored, out var error))
                return Result.Failure<WorkstationCommandDto>(error ?? "Invalid payload.");
            // Optimistic concurrency: the payload must declare the revision its content was
            // based on. The JSON and the incremented revision commit as one UPDATE guarded by
            // that base revision, so a stale client's content can never be stamped as the
            // latest revision — it gets a conflict and must reload and re-apply its edits.
            var baseRevision = DesiredState.ReadRevision(payloadJson);
            if (baseRevision is null)
                return Result.Failure<WorkstationCommandDto>(
                    "payload must include the revision the content is based on.", ErrorKind.Conflict);
            // One short transaction over this single context: the guarded UPDATE and the
            // command INSERT commit together, so a failed insert rolls back the JSON and
            // the revision with it, and a retry with the same base revision succeeds.
            // The whole transaction sits inside the execution strategy: the production
            // Npgsql options enable retrying, which does not support user-initiated
            // transactions started outside a strategy (the ClaimTaskHandler pattern).
            var strategy = db.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                // A transient failure rolls the attempt back and re-enters this lambda
                // with the failed attempt's command still tracked; detach it so the
                // retried save cannot insert a second command row.
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var written = await db.DaemonDevices
                    .Where(d => d.Id == device.Id && d.DesiredRevision == baseRevision.Value)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.DesiredWorkstationJson, stored)
                        .SetProperty(d => d.DesiredRevision, baseRevision.Value + 1), ct);
                if (written == 0)
                {
                    // PostgreSQL READ COMMITTED snapshots per statement, so this reread sees
                    // the rival's committed revision for the error message.
                    var current = await db.DaemonDevices.AsNoTracking()
                        .Where(d => d.Id == device.Id)
                        .Select(d => (long?)d.DesiredRevision)
                        .FirstOrDefaultAsync(ct);
                    await tx.RollbackAsync(ct);
                    return Result.Failure<WorkstationCommandDto>(current is null
                        ? "Device not found."
                        : $"Workstation config moved from revision {baseRevision.Value} to {current} while saving; reload and re-apply your changes.",
                        ErrorKind.Conflict);
                }
                var queuedSave = WorkstationCommand.Create(
                    device.Id,
                    command.Request.Kind,
                    DesiredState.WithRevision(stored, baseRevision.Value + 1),
                    command.Request.ProjectId,
                    command.Request.UserId);
                db.WorkstationCommands.Add(queuedSave);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return Result.Ok(MapCommand(queuedSave));
            });
        }
        if (CommandSandbox.IsProjectKind(command.Request.Kind))
        {
            if (command.Request.ProjectId is not { } rootedProjectId)
                return Result.Failure<WorkstationCommandDto>(CommandSandbox.RuntimeRequired);

            var strategy = db.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);

                // Serialize project-runtime command creation with Attach/Detach, GitSync and
                // pipeline start. Once the immutable LocalRoot is resolved and the Pending row
                // is committed, runtime mutation sees that row and refuses to switch paths.
                if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, rootedProjectId, ct))
                    return Result.Failure<WorkstationCommandDto>("Project not found.", ErrorKind.NotFound);

                var currentDevice = await db.DaemonDevices
                    .FirstOrDefaultAsync(candidate => candidate.Id == command.Request.DeviceId, ct);
                if (currentDevice is null || currentDevice.IsRevoked || currentDevice.UserId != command.Request.UserId)
                    return Result.Failure<WorkstationCommandDto>("Device not found.");
                if (!currentDevice.IsOnline(_timeProvider.GetUtcNow().UtcDateTime))
                    return Result.Failure<WorkstationCommandDto>("Device is not connected.", ErrorKind.Conflict);

                if (!await HasProjectRuntimeAccessAsync(db, rootedProjectId, command.Request.UserId, ct))
                    return Result.Failure<WorkstationCommandDto>("Project not found.");

                var resolved = await ProjectRuntimeResolver.ResolveAsync(db, rootedProjectId, currentDevice.Id, ct);
                if (!resolved.Success)
                    return Result.Failure<WorkstationCommandDto>(resolved.Error ?? CommandSandbox.RuntimeRequired);

                // ReleasePrepare and GitLand share the repository mutation boundary.
                // The project row lock above makes this check atomic with Prepare's preflight;
                // do not enqueue a new GitLand while another repository operation is active.
                if (command.Request.Kind == WorkstationCommandKind.GitLand
                    && await ProjectRuntimeMutationGate.HasActiveRepositoryOperationAsync(
                        db, rootedProjectId, ct))
                    return Result.Failure<WorkstationCommandDto>(
                        "The project has an active repository operation or pipeline session. Resolve it before queueing GitLand.",
                        ErrorKind.Conflict);

                var sanitized = CommandSandbox.SanitizeProjectPayload(payloadJson, command.Request.Kind);
                if (!sanitized.Success)
                    return Result.Failure<WorkstationCommandDto>(sanitized.Error ?? "Invalid payload.");
                var queuedPayload = sanitized.Value;

                // Execute is authorized against the exact project policy revision pinned by Preview.
                // Re-read it after taking the project-row mutation lock and in the same transaction
                // that inserts the command. A concurrent policy update therefore serializes either
                // before this check (and makes the stale Execute fail) or after the command is durably
                // queued; there is no read/check/insert race across transactions.
                if (command.Request.Kind == WorkstationCommandKind.GitLand
                    && IsGitLandAction(queuedPayload, "Execute"))
                {
                    if (!command.Request.TrustedGitLand
                        || command.Request.TrustedGitPolicyRevision is not { } expectedPolicyRevision
                        || expectedPolicyRevision < 1)
                        return Result.Forbidden<WorkstationCommandDto>(
                            "GitLand Execute requires a server-pinned project policy revision.");

                    var currentPolicyRevision = await db.Projects.IgnoreQueryFilters()
                        .Where(project => project.Id == rootedProjectId)
                        .Select(project => (int?)project.GitPolicyRevision)
                        .FirstOrDefaultAsync(ct);
                    if (currentPolicyRevision is null)
                        return Result.Failure<WorkstationCommandDto>("Project not found.", ErrorKind.NotFound);
                    if (currentPolicyRevision.Value != expectedPolicyRevision)
                        return Result.Failure<WorkstationCommandDto>(
                            "Project Git policy changed after Preview. Request a fresh Preview before executing this attempt.",
                            ErrorKind.Conflict);
                }
                if (command.Request.Kind == WorkstationCommandKind.RunReviewCheck
                    || command.Request.Kind == WorkstationCommandKind.GitLand
                        && !IsGitLandRevert(queuedPayload))
                {
                    if (string.IsNullOrWhiteSpace(command.Request.TrustedCheckCommand))
                        return Result.Failure<WorkstationCommandDto>(
                            "A trusted project check command is required.", ErrorKind.Conflict);
                    var json = JsonNode.Parse(queuedPayload ?? "{}") as JsonObject ?? new JsonObject();
                    json["checkCommand"] = command.Request.TrustedCheckCommand.Trim();
                    queuedPayload = json.ToJsonString();
                }

                var queued = WorkstationCommand.Create(
                    currentDevice.Id,
                    command.Request.Kind,
                    queuedPayload,
                    rootedProjectId,
                    command.Request.UserId);
                db.WorkstationCommands.Add(queued);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Result.Ok(MapCommand(queued, resolved.Value!.LocalRoot));
            });
        }
        var queued = WorkstationCommand.Create(
            device.Id,
            command.Request.Kind,
            payloadJson,
            command.Request.ProjectId,
            command.Request.UserId);
        db.WorkstationCommands.Add(queued);
        await db.SaveChangesAsync(ct);
        return Result.Ok(MapCommand(queued, localRoot));
    }


    private async Task<bool> HasProjectRuntimeAccessAsync(
        IBeaconDb db, Guid projectId, Guid userId, CancellationToken ct)
    {
        // Keep the command owner's effective project access in one canonical policy path.
        // AuthorizationService checks the active Project and Organization lifecycle before
        // resolving direct ProjectMember or inherited Organization Owner/Admin access.
        var actor = new ActorContext(
            ActorType.Human,
            userId,
            false,
            null,
            null,
            projectId,
            null,
            ApiTokenCapability.None);
        var permission = await _authorization.CanAsync(
            db,
            actor,
            ResourceType.ProjectRuntime,
            AuthAction.Execute,
            projectId: projectId,
            ct: ct);
        return permission.Success;
    }

    private static bool IsGitLandRevert(string? payloadJson) =>
        IsGitLandAction(payloadJson, "Revert");

    private static bool IsGitLandAction(string? payloadJson, string expectedAction)
    {
        try
        {
            var json = JsonNode.Parse(payloadJson ?? "{}") as JsonObject;
            return string.Equals(json?["action"]?.GetValue<string>(), expectedAction, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static WorkstationCommandDto MapCommand(WorkstationCommand command, string? localRoot = null) =>
        new(command.Id, command.DeviceId, command.ProjectId, command.RequestedByUserId, command.Kind, command.Status,
            command.PayloadJson, command.ResultJson, command.Error, command.CreatedAt, command.StartedAt, command.CompletedAt, localRoot,
            command.Version, command.Attempts + 1);
}
/// <summary>
/// Returns the next pending command for the device, or null when the queue is empty.
/// Claiming is a guarded <c>UPDATE ... WHERE Id = @id AND Status = 'Pending'</c>; a concurrent
/// worker that claims the same row first makes the update affect zero rows, so the loser moves
/// on to the next command instead of double-claiming.
/// </summary>
public class ClaimNextCommandHandler : ICommandHandler<ClaimNextCommandCommand, Result<WorkstationCommandDto?>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly TimeProvider _timeProvider;

    public ClaimNextCommandHandler(IBeaconDbFactory dbFactory, TimeProvider? timeProvider = null)
    {
        _dbFactory = dbFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<Result<WorkstationCommandDto?>> HandleAsync(ClaimNextCommandCommand command, CancellationToken ct = default)
    {
        var wait = command.Request.Wait ?? TimeSpan.Zero;
        var deadline = _timeProvider.GetUtcNow().UtcDateTime + wait;
        string? instanceId = null;
        {
            await using var db = _dbFactory.CreateDbContext();
            instanceId = await db.DaemonDevices.AsNoTracking()
                .Where(d => d.Id == command.Request.DeviceId)
                .Select(d => d.ActiveInstanceId)
                .FirstOrDefaultAsync(ct);
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using var db = _dbFactory.CreateDbContext();
            await ProjectGitSyncPreflight.ExpireStalePendingCommandsAsync(
                db, _timeProvider.GetUtcNow().UtcDateTime, ct, deviceId: command.Request.DeviceId);

            var pending = db.WorkstationCommands.AsNoTracking()
                .Where(c => c.DeviceId == command.Request.DeviceId && c.Status == WorkstationCommandStatus.Pending);
            if (command.Request.ControlOnly)
            {
                // Control commands must be claimable while ChatPrompt occupies the normal lane.
                pending = pending.Where(c =>
                    c.Kind == WorkstationCommandKind.ChatAbort
                    || c.Kind == WorkstationCommandKind.ChatSwitchAgent
                    || c.Kind == WorkstationCommandKind.ChatReplyForm
                    || c.Kind == WorkstationCommandKind.CancelRunningCommand);
            }
            var next = await pending.OrderBy(c => c.CreatedAt).FirstOrDefaultAsync(ct);
            if (next is null)
            {
                if (_timeProvider.GetUtcNow().UtcDateTime >= deadline)
                    return Result.Ok<WorkstationCommandDto?>(null);

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), _timeProvider, ct);
                }
                catch (OperationCanceledException)
                {
                    return Result.Ok<WorkstationCommandDto?>(null);
                }
                continue;
            }

            string? localRoot = null;
            if (CommandSandbox.IsProjectKind(next.Kind))
            {
                localRoot = await ProjectRuntimeResolver.ResolveRootAsync(db, next, ct);
                if (string.IsNullOrWhiteSpace(localRoot))
                {
                    // Guarded fail: only take effect if the row is still pending.
                    var now = _timeProvider.GetUtcNow().UtcDateTime;
                    var updated = await db.WorkstationCommands
                        .Where(c => c.Id == next.Id && c.Status == WorkstationCommandStatus.Pending)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(c => c.Status, WorkstationCommandStatus.Failed)
                            .SetProperty(c => c.PendingSince, (DateTime?)null)
                            .SetProperty(c => c.Error, CommandSandbox.RuntimeRequired)
                            .SetProperty(c => c.CompletedAt, now)
                            .SetProperty(c => c.StartedAt, now), ct);
                    if (updated == 1)
                        continue;
                    // 0 rows: another worker already advanced this row; retry the queue.
                    continue;
                }
            }

            // Guarded claim: succeeds only if the row is still pending. The claim grants the
            // kind's execution lease and records the claiming process instance.
            var startedAt = _timeProvider.GetUtcNow().UtcDateTime;
            var lease = CommandLease.For(next.Kind);
            var claimed = await db.WorkstationCommands
                .Where(c => c.Id == next.Id && c.Status == WorkstationCommandStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, WorkstationCommandStatus.Running)
                    .SetProperty(c => c.PendingSince, (DateTime?)null)
                    .SetProperty(c => c.StartedAt, startedAt)
                    .SetProperty(c => c.LeaseExpiresAt, startedAt + lease)
                    .SetProperty(c => c.ClaimInstanceId, instanceId), ct);
            if (claimed != 1)
                continue; // lost the race; the next pending command (if any) is picked up next iteration.

            return Result.Ok<WorkstationCommandDto?>(new WorkstationCommandDto(
                next.Id, next.DeviceId, next.ProjectId, next.RequestedByUserId, next.Kind,
                WorkstationCommandStatus.Running, next.PayloadJson, next.ResultJson, null,
                next.CreatedAt, startedAt, null, localRoot, next.Version, next.Attempts + 1));
        }
    }
}
/// <summary>
/// Marks a device command succeeded or failed. The finish is a guarded
/// <c>UPDATE ... WHERE Id = @id AND Status = @expected</c>; a concurrent claim, re-queue,
/// or completion that moved the row first makes the update affect zero rows and the loser
/// reports failure without applying the completion effects.
/// </summary>
public class CompleteCommandHandler : ICommandHandler<CompleteCommandCommand, Result<WorkstationCommandDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly PipelineActorQueueDispatcher? _pipelineQueue;

    public CompleteCommandHandler(IBeaconDbFactory dbFactory, PipelineActorQueueDispatcher? pipelineQueue = null)
    {
        _dbFactory = dbFactory;
        _pipelineQueue = pipelineQueue;
    }

    public async Task<Result<WorkstationCommandDto>> HandleAsync(CompleteCommandCommand command, CancellationToken ct = default)
    {
        // Device endpoints do not carry a project route. Resolve the command's immutable
        // project binding first, then run completion under that exact tenant rather than
        // whichever project happens to be the device owner's default membership.
        await using var bootstrapDb = _dbFactory.CreateDbContext();
        var bootstrapRow = await bootstrapDb.WorkstationCommands.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == command.Request.CommandId, ct);
        if (bootstrapRow is null || bootstrapRow.DeviceId != command.Request.DeviceId)
            return Result.Failure<WorkstationCommandDto>("Command not found.");

        Guid? commandOrgId = null;
        if (bootstrapRow.ProjectId is { } commandProjectId)
        {
            // Workstation callbacks have no tenant route. Resolve only the organization
            // routing key for the immutable project bound to this device command, then
            // create the normal project-scoped context for all completion reads/writes.
            // The unscoped lookup returns metadata only; business data stays project-scoped.
            var metadataTenant = new TenantContext();
            metadataTenant.Assign(null, null, unscoped: true);
            await using var metadataDb = _dbFactory.CreateDbContext(metadataTenant);
            commandOrgId = await metadataDb.Projects.IgnoreQueryFilters()
                .Where(project => project.Id == commandProjectId && project.DeletedAtUtc == null)
                .Select(project => (Guid?)project.OrgId)
                .SingleOrDefaultAsync(ct);
            if (commandOrgId is null)
                return Result.Failure<WorkstationCommandDto>("Command not found.");
        }

        var commandTenant = new TenantContext();
        commandTenant.Assign(bootstrapRow.ProjectId, commandOrgId, unscoped: false);
        await using var db = _dbFactory.CreateDbContext(commandTenant);
        var strategy = db.Database.CreateExecutionStrategy();
        Guid? dispatchTaskId = null;
        Guid? completedSessionId = null;
        Guid? pipelineSessionTaskId = null;
        Guid? pipelineSessionSubtaskId = null;
        PipelineRole? pipelineSessionRoleBeforeCompletion = null;
        SessionStatus? pipelineSessionStatusBeforeCompletion = null;

        var result = await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            dispatchTaskId = null;
            completedSessionId = null;
            pipelineSessionTaskId = null;
            pipelineSessionSubtaskId = null;
            pipelineSessionRoleBeforeCompletion = null;
            pipelineSessionStatusBeforeCompletion = null;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var row = await db.WorkstationCommands.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == command.Request.CommandId, ct);
            if (row is null || row.DeviceId != command.Request.DeviceId)
                return Result.Failure<WorkstationCommandDto>("Command not found.");
            if (!CommandCompletions.AcceptsGeneration(row, command.Request.Generation))
                return Result.Failure<WorkstationCommandDto>("Command generation mismatch.");

            var expectedStatus = row.Status;
            if (command.Request.Cancelled)
            {
                if (command.Request.Success || row.Status != WorkstationCommandStatus.Running)
                    return Result.Failure<WorkstationCommandDto>("Only a running command can acknowledge cancellation.");
                if (row.Kind != WorkstationCommandKind.RunPipelineSession || row.ProjectId is null)
                    return Result.Failure<WorkstationCommandDto>("This command kind does not support stop acknowledgement.");

                var cancellationProjectId = row.ProjectId.Value;
                var cancellationGeneration = command.Request.Generation ?? row.Attempts + 1;
                var stopWasRequested = await PipelineSupport.HasMatchingStopRequestAsync(
                    db,
                    cancellationProjectId,
                    row.DeviceId,
                    row.Id,
                    cancellationGeneration,
                    ct);
                if (!stopWasRequested)
                    return Result.Failure<WorkstationCommandDto>(
                        "No matching server-issued cancellation request exists for this command generation.");
            }

            var error = command.Request.Cancelled
                ? "The workstation acknowledged that the command stopped."
                : command.Request.Success
                    ? null
                    : string.IsNullOrWhiteSpace(command.Request.Error) ? "Command failed." : command.Request.Error;
            try
            {
                if (command.Request.Cancelled)
                    row.Cancel();
                else if (command.Request.Success)
                    row.Succeed(command.Request.ResultJson);
                else
                    row.Fail(error!);
            }
            catch (InvalidOperationException ex)
            {
                return Result.Failure<WorkstationCommandDto>(ex.Message);
            }

            var finished = await db.WorkstationCommands
                .Where(c => c.Id == row.Id && c.Status == expectedStatus)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, row.Status)
                    .SetProperty(c => c.PendingSince, row.PendingSince)
                    .SetProperty(c => c.ResultJson, row.ResultJson)
                    .SetProperty(c => c.Error, row.Error)
                    .SetProperty(c => c.StartedAt, row.StartedAt)
                    .SetProperty(c => c.CompletedAt, row.CompletedAt)
                    .SetProperty(c => c.LeaseExpiresAt, row.LeaseExpiresAt), ct);
            if (finished == 0)
                return Result.Failure<WorkstationCommandDto>("Command state changed while completing; retry.");

            var harnessTokens = await db.ApiTokens.IgnoreQueryFilters()
                .Where(t => t.ClientKind == ApiTokenClientKind.Harness && t.CommandId == row.Id && t.RevokedAt == null)
                .ToListAsync(ct);
            foreach (var token in harnessTokens)
                token.Revoke();

            if (row.Kind == WorkstationCommandKind.RunPipelineSession)
            {
                completedSessionId = DevicePayloadReader.ReadGuid(row.PayloadJson, "sessionId");
                if (completedSessionId is { } pipelineSessionId)
                {
                    var pipelineSession = await db.PipelineSessions
                        .Where(session => session.Id == pipelineSessionId && session.ProjectId == row.ProjectId)
                        .Select(session => new
                        {
                            session.TaskId,
                            session.SubtaskId,
                            session.Role,
                            session.Status
                        })
                        .FirstOrDefaultAsync(ct);
                    pipelineSessionTaskId = pipelineSession?.TaskId;
                    pipelineSessionSubtaskId = pipelineSession?.SubtaskId;
                    pipelineSessionRoleBeforeCompletion = pipelineSession?.Role;
                    pipelineSessionStatusBeforeCompletion = pipelineSession?.Status;

                    // A manually cancelled Planner, Review or completed Actor subtask
                    // releases its queue only after this exact command has acknowledged its
                    // stop. Other running commands in the same role continue to block it.
                    if (command.Request.Cancelled
                        && pipelineSession is { Status: SessionStatus.Closed } closedPipelineSession)
                    {
                        var mayReleaseQueue = closedPipelineSession.Role is PipelineRole.Planner or PipelineRole.Review;
                        if (closedPipelineSession.Role == PipelineRole.Actor
                            && closedPipelineSession.SubtaskId is { } actorSubtaskId)
                        {
                            var actorSubtaskStatus = await db.Subtasks
                                .Where(subtask => subtask.Id == actorSubtaskId
                                    && subtask.TaskId == closedPipelineSession.TaskId)
                                .Select(subtask => (SubtaskStatus?)subtask.Status)
                                .FirstOrDefaultAsync(ct);
                            mayReleaseQueue = actorSubtaskStatus is SubtaskStatus.Done or SubtaskStatus.Failed;
                        }

                        if (mayReleaseQueue
                            && !await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                                db, row.ProjectId!.Value, closedPipelineSession.TaskId, closedPipelineSession.Role, ct))
                            dispatchTaskId = closedPipelineSession.TaskId;
                    }
                }
            }
            else if (row.Kind == WorkstationCommandKind.ApplyProposalPatch)
            {
                var proposalId = DevicePayloadReader.ReadGuid(row.PayloadJson, "proposalId");
                if (proposalId is { } appliedProposalId)
                {
                    var proposalScope = await db.Proposals.IgnoreQueryFilters()
                        .Where(proposal => proposal.Id == appliedProposalId
                            && proposal.ProjectId == row.ProjectId)
                        .Select(proposal => new { proposal.TaskId, proposal.SessionId })
                        .FirstOrDefaultAsync(ct);
                    dispatchTaskId = proposalScope?.TaskId;
                    completedSessionId = proposalScope?.SessionId;
                }
            }

            try
            {
                await CommandCompletions.ApplyAsync(
                    db, row, command.Request.Success && !command.Request.Cancelled,
                    command.Request.ResultJson, error, ct);
            }
            catch (InvalidOperationException ex)
            {
                return Result.Failure<WorkstationCommandDto>(ex.Message);
            }

            // A normal completion may arrive for a session already closed by a verdict
            // or manual cancellation. The completed command proves the local turn has exited;
            // it may release Planner/Review queues or a Done/Failed Actor subtask, but never
            // auto-restarts an Actor subtask that was returned to Pending by cancellation.
            if (!command.Request.Cancelled
                && row.Kind == WorkstationCommandKind.RunPipelineSession
                && completedSessionId is { } finishedSessionId
                && pipelineSessionRoleBeforeCompletion is { } completedRole
                && pipelineSessionTaskId is { } pipelineTaskId)
            {
                var persistedStatus = await db.PipelineSessions
                    .Where(session => session.Id == finishedSessionId && session.ProjectId == row.ProjectId)
                    .Select(session => (SessionStatus?)session.Status)
                    .FirstOrDefaultAsync(ct);
                var wasOpen = pipelineSessionStatusBeforeCompletion is
                    (SessionStatus.Ready or SessionStatus.Active or SessionStatus.WaitingForUser);
                var wasClosedPlannerOrReview = pipelineSessionStatusBeforeCompletion is
                    (SessionStatus.Closed or SessionStatus.Failed)
                    && (completedRole is PipelineRole.Planner or PipelineRole.Review);
                var actorWasHumanCompleted = false;
                if (completedRole == PipelineRole.Actor
                    && pipelineSessionSubtaskId is { } completedActorSubtaskId)
                {
                    var actorSubtaskStatus = await db.Subtasks
                        .Where(subtask => subtask.Id == completedActorSubtaskId
                            && subtask.TaskId == pipelineTaskId)
                        .Select(subtask => (SubtaskStatus?)subtask.Status)
                        .FirstOrDefaultAsync(ct);
                    actorWasHumanCompleted = pipelineSessionStatusBeforeCompletion is
                        (SessionStatus.Closed or SessionStatus.Failed)
                        && (actorSubtaskStatus is SubtaskStatus.Done or SubtaskStatus.Failed);
                }

                var isTerminal = persistedStatus is SessionStatus.Closed or SessionStatus.Failed;
                if (isTerminal
                    && (wasOpen || wasClosedPlannerOrReview || actorWasHumanCompleted)
                    && !await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                        db, row.ProjectId!.Value, pipelineTaskId, completedRole, ct))
                    dispatchTaskId = pipelineTaskId;
            }

            // The command terminal state, revoked harness token, pipeline transition and
            // mandatory workspace failure report are one durable completion.
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            var localRoot = await ProjectRuntimeResolver.ResolveRootAsync(db, row, ct);
            return Result.Ok(EnqueueCommandHandler.MapCommand(row, localRoot));
        });

        if (result.Success
            && dispatchTaskId is { } taskId && completedSessionId is { } sessionId
            && _pipelineQueue is not null)
            await _pipelineQueue.DispatchNextAsync(taskId, sessionId, ct);

        return result;
    }
}
/// <summary>
/// Loads one command the user owns.
/// </summary>
public class GetCommandHandler : ICommandHandler<GetCommandCommand, Result<WorkstationCommandDto>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public GetCommandHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<WorkstationCommandDto>> HandleAsync(GetCommandCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var row = await db.WorkstationCommands.FirstOrDefaultAsync(c => c.Id == command.Request.CommandId, ct);
        if (row is null)
            return Result.Failure<WorkstationCommandDto>("Command not found.");
        var device = await db.DaemonDevices.FirstOrDefaultAsync(d => d.Id == row.DeviceId, ct);
        if (device is null || device.UserId != command.Request.UserId)
            return Result.Failure<WorkstationCommandDto>("Command not found.");
        var localRoot = await ProjectRuntimeResolver.ResolveRootAsync(db, row, ct);
        return Result.Ok(EnqueueCommandHandler.MapCommand(row, localRoot));
    }
}
/// <summary>
/// Stores the latest progress snapshot for an active client-update attempt. The guarded update
/// cannot overwrite a terminal result or progress from a newer claim generation.
/// </summary>
public class ReportCommandProgressHandler : ICommandHandler<ReportCommandProgressCommand, Result<WorkstationCommandDto>>
{
    private const int MaxProgressJsonLength = 256 * 1024;
    private readonly IBeaconDbFactory _dbFactory;

    public ReportCommandProgressHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<WorkstationCommandDto>> HandleAsync(
        ReportCommandProgressCommand command, CancellationToken ct = default)
    {
        var request = command.Request;
        if (request.Generation < 1 || string.IsNullOrWhiteSpace(request.ProgressJson)
            || request.ProgressJson.Length > MaxProgressJsonLength)
            return Result.Failure<WorkstationCommandDto>("Invalid command progress payload.");

        bool waitingForUser;
        try
        {
            using var progress = JsonDocument.Parse(request.ProgressJson);
            if (progress.RootElement.ValueKind != JsonValueKind.Object)
                return Result.Failure<WorkstationCommandDto>("Command progress must be a JSON object.");
            waitingForUser = progress.RootElement.TryGetProperty("forms", out var forms)
                && forms.ValueKind == JsonValueKind.Array
                && forms.GetArrayLength() > 0;
        }
        catch (JsonException)
        {
            return Result.Failure<WorkstationCommandDto>("Command progress must be valid JSON.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var row = await db.WorkstationCommands
            .FirstOrDefaultAsync(c => c.Id == request.CommandId && c.DeviceId == request.DeviceId, ct);
        if (row is null)
            return Result.Failure<WorkstationCommandDto>("Command not found.");
        if (row.Kind is not (WorkstationCommandKind.UpdateClient or WorkstationCommandKind.RunPipelineSession
            or WorkstationCommandKind.ChatPrompt or WorkstationCommandKind.ApplyProposalPatch))
            return Result.Failure<WorkstationCommandDto>("Progress reporting is not supported for this command.", ErrorKind.Conflict);
        if (row.Status != WorkstationCommandStatus.Running || row.Attempts + 1 != request.Generation)
            return Result.Failure<WorkstationCommandDto>("Command is no longer running in this generation.", ErrorKind.Conflict);

        if (row.Kind == WorkstationCommandKind.RunPipelineSession)
            return await ReportPipelineProgressAsync(db, request, waitingForUser, ct);

        if (row.Kind == WorkstationCommandKind.ApplyProposalPatch)
        {
            // Applying an approved patch may wait for an active isolated Actor worktree
            // to finish. Renew the lease and persist a small activity snapshot so that
            // long waits are not mistaken for a lost daemon command.
            var leaseExpiresAt = DateTime.UtcNow + CommandLease.For(row.Kind);
            var renewedPatchCommand = await db.WorkstationCommands
                .Where(commandRow => commandRow.Id == request.CommandId
                    && commandRow.DeviceId == request.DeviceId
                    && commandRow.Status == WorkstationCommandStatus.Running
                    && commandRow.Attempts + 1 == request.Generation)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(commandRow => commandRow.LeaseExpiresAt, leaseExpiresAt)
                    .SetProperty(commandRow => commandRow.ResultJson, request.ProgressJson), ct);
            if (renewedPatchCommand != 1)
                return Result.Failure<WorkstationCommandDto>("Command state changed while reporting progress.", ErrorKind.Conflict);
            var currentPatchCommand = await db.WorkstationCommands.AsNoTracking()
                .FirstAsync(commandRow => commandRow.Id == request.CommandId
                    && commandRow.DeviceId == request.DeviceId, ct);
            return Result.Ok(EnqueueCommandHandler.MapCommand(currentPatchCommand));
        }

        if (row.Kind == WorkstationCommandKind.ChatPrompt)
        {
            // Native chat uses this lightweight heartbeat only while an ask_user form is open.
            // The chat turn itself retains its normal bounded timeout once the form is answered.
            var chatLeaseExpiresAt = DateTime.UtcNow
                + (waitingForUser ? TimeSpan.FromDays(7) : CommandLease.For(row.Kind));
            var renewedChatCommand = await db.WorkstationCommands
                .Where(commandRow => commandRow.Id == request.CommandId
                    && commandRow.DeviceId == request.DeviceId
                    && commandRow.Status == WorkstationCommandStatus.Running
                    && commandRow.Attempts + 1 == request.Generation)
                .ExecuteUpdateAsync(update => update.SetProperty(commandRow => commandRow.LeaseExpiresAt, chatLeaseExpiresAt), ct);
            if (renewedChatCommand != 1)
                return Result.Failure<WorkstationCommandDto>("Command state changed while reporting progress.", ErrorKind.Conflict);
            var currentChatCommand = await db.WorkstationCommands.AsNoTracking()
                .FirstAsync(c => c.Id == request.CommandId && c.DeviceId == request.DeviceId, ct);
            return Result.Ok(EnqueueCommandHandler.MapCommand(currentChatCommand));
        }

        var updated = await db.WorkstationCommands
            .Where(c => c.Id == request.CommandId
                && c.DeviceId == request.DeviceId
                && c.Kind == WorkstationCommandKind.UpdateClient
                && c.Status == WorkstationCommandStatus.Running
                && c.Attempts + 1 == request.Generation)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ResultJson, request.ProgressJson), ct);
        if (updated != 1)
            return Result.Failure<WorkstationCommandDto>("Command state changed while reporting progress.", ErrorKind.Conflict);

        var current = await db.WorkstationCommands.AsNoTracking()
            .FirstAsync(c => c.Id == request.CommandId && c.DeviceId == request.DeviceId, ct);
        return Result.Ok(EnqueueCommandHandler.MapCommand(current));
    }

    private static async Task<Result<WorkstationCommandDto>> ReportPipelineProgressAsync(
        IBeaconDb db,
        ReportCommandProgressRequest request,
        bool waitingForUser,
        CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            // This transaction serializes the Actor subtask -> session -> command progress
            // transitions. FailSubtask uses the same row order, so a late heartbeat cannot
            // restore InProgress/Active after a human or operator has failed the subtask.
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var command = await db.WorkstationCommands
                .FirstOrDefaultAsync(row => row.Id == request.CommandId
                    && row.DeviceId == request.DeviceId, ct);
            if (command is null)
                return Result.Failure<WorkstationCommandDto>("Command not found.");
            if (command.Kind != WorkstationCommandKind.RunPipelineSession
                || command.Status != WorkstationCommandStatus.Running
                || command.Attempts + 1 != request.Generation)
                return Result.Failure<WorkstationCommandDto>(
                    "Command is no longer running in this generation.", ErrorKind.Conflict);

            if (command.ProjectId is not { } projectId)
                return Result.Failure<WorkstationCommandDto>(
                    "Pipeline command has no project scope.", ErrorKind.Conflict);
            var sessionId = DevicePayloadReader.ReadGuid(command.PayloadJson, "sessionId");
            if (sessionId is null)
                return Result.Failure<WorkstationCommandDto>(
                    "Pipeline command has no session id.", ErrorKind.Conflict);

            var session = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(item => item.Id == sessionId.Value && item.ProjectId == projectId, ct);
            if (session is null)
                return Result.Failure<WorkstationCommandDto>(
                    "Pipeline session not found.", ErrorKind.Conflict);

            if (session.Status == SessionStatus.Closed)
            {
                // subtask_report_result closes an Actor session before the model emits its
                // final assistant message. Let that already-reported success finish normally,
                // but reject progress for any other closed session so the daemon aborts it.
                var actorReportedDone = session.Role == PipelineRole.Actor
                    && session.SubtaskId is { } completedSubtaskId
                    && await db.Subtasks.IgnoreQueryFilters().AnyAsync(
                        subtask => subtask.Id == completedSubtaskId
                            && subtask.TaskId == session.TaskId
                            && subtask.Status == SubtaskStatus.Done,
                        ct);
                if (!actorReportedDone)
                    return Result.Failure<WorkstationCommandDto>(
                        "Pipeline session is closed and no successful Actor result was reported.",
                        ErrorKind.Conflict);

                var completedLease = DateTime.UtcNow + CommandLease.For(command.Kind);
                var renewedCompletedActor = await db.WorkstationCommands
                    .Where(row => row.Id == request.CommandId
                        && row.DeviceId == request.DeviceId
                        && row.Kind == WorkstationCommandKind.RunPipelineSession
                        && row.Status == WorkstationCommandStatus.Running
                        && row.Attempts + 1 == request.Generation)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.LeaseExpiresAt, completedLease), ct);
                if (renewedCompletedActor != 1)
                    return Result.Failure<WorkstationCommandDto>(
                        "Command state changed while reporting progress.", ErrorKind.Conflict);

                await transaction.CommitAsync(ct);
                var completedActorCommand = await db.WorkstationCommands.AsNoTracking()
                    .FirstAsync(row => row.Id == request.CommandId
                        && row.DeviceId == request.DeviceId, ct);
                return Result.Ok(EnqueueCommandHandler.MapCommand(completedActorCommand));
            }

            if (session.Status is not (SessionStatus.Active or SessionStatus.WaitingForUser))
                return Result.Failure<WorkstationCommandDto>(
                    $"Pipeline session cannot report progress from status {session.Status}.",
                    ErrorKind.Conflict);

            ProjectBeacon.Domain.Common.PipelineActivityV1 incomingActivity;
            try
            {
                incomingActivity = ProjectBeacon.Domain.Common.PipelineActivityV1.Parse(request.ProgressJson);
            }
            catch (JsonException)
            {
                return Result.Failure<WorkstationCommandDto>(
                    "Pipeline activity snapshot must be a valid version 1 JSON object.");
            }

            // Keep answered forms in the durable task transcript even after the runtime removes
            // them from its pending-form registry on the next poll.
            ProjectBeacon.Domain.Common.PipelineActivityV1.TryParse(session.ActivityJson, out var previousActivity);
            var activity = incomingActivity.PreserveAnsweredForms(previousActivity) with
            {
                DeviceId = request.DeviceId.ToString("D"),
                CommandId = request.CommandId.ToString("D")
            };
            var activityJson = activity.ToJson();
            if (string.IsNullOrWhiteSpace(activityJson) || activityJson.Length > 262144)
                return Result.Failure<WorkstationCommandDto>(
                    "Pipeline activity snapshot must be a non-empty JSON payload of at most 256 KiB.");

            var now = DateTime.UtcNow;
            if (session.Role == PipelineRole.Actor)
            {
                if (session.SubtaskId is not { } subtaskId)
                    return Result.Failure<WorkstationCommandDto>(
                        "Actor session has no subtask scope.", ErrorKind.Conflict);

                // Match FailSubtask's write order and guard the transition against terminal
                // states. Exactly one side of a concurrent fail/progress race can win.
                var nextSubtaskStatus = waitingForUser
                    ? SubtaskStatus.WaitingForUser
                    : SubtaskStatus.InProgress;
                var updatedSubtask = await db.Subtasks.IgnoreQueryFilters()
                    .Where(subtask => subtask.Id == subtaskId
                        && subtask.TaskId == session.TaskId
                        && (subtask.Status == SubtaskStatus.InProgress
                            || subtask.Status == SubtaskStatus.WaitingForUser))
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(subtask => subtask.Status, nextSubtaskStatus)
                        .SetProperty(subtask => subtask.UpdatedAt, now), ct);
                if (updatedSubtask != 1)
                    return Result.Failure<WorkstationCommandDto>(
                        "Actor subtask is already terminal or no longer active; the workstation turn must stop.",
                        ErrorKind.Conflict);
            }

            var nextSessionStatus = waitingForUser
                ? SessionStatus.WaitingForUser
                : SessionStatus.Active;
            var updatedSession = await db.PipelineSessions.IgnoreQueryFilters()
                .Where(item => item.Id == session.Id
                    && item.ProjectId == projectId
                    && (item.Status == SessionStatus.Active
                        || item.Status == SessionStatus.WaitingForUser))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.ActivityJson, activityJson)
                    .SetProperty(item => item.LastActivityAt, now)
                    .SetProperty(item => item.FailureReason, (string?)null)
                    .SetProperty(item => item.Status, nextSessionStatus), ct);
            if (updatedSession != 1)
                return Result.Failure<WorkstationCommandDto>(
                    "Pipeline session state changed while reporting progress.", ErrorKind.Conflict);

            // Family 2 staging (notifications contract §10.1): a NEW transition into
            // WaitingForUser with an unanswered form stages the attention pointer for the
            // form-pinned responder inside the same transaction. Re-polls of an already
            // waiting session do not restage. A concurrent duplicate delivery of the same
            // command generation can still race past this guard (both loads see the session
            // as Active); the feed suppresses the extra row because the newest revision per
            // source wins, so the race leaves one dead invisible pointer, never a visible
            // duplicate.
            if (waitingForUser
                && session.Status != SessionStatus.WaitingForUser
                && Application.Attention.PipelineFormAttention.HasUnansweredForm(activity))
            {
                var attentionOrgId = await db.Projects.IgnoreQueryFilters().AsNoTracking()
                    .Where(project => project.Id == projectId)
                    .Select(project => project.OrgId)
                    .FirstOrDefaultAsync(ct);
                if (attentionOrgId != Guid.Empty)
                {
                    await Application.Attention.CustomerAttentionStager
                        .StagePipelineFormAwaitingAnswerAsync(db, session, activity, attentionOrgId, now, ct);

                    // The progress lane persists everything else through guarded ExecuteUpdate
                    // calls; the tracked pointer rows need an explicit flush before the
                    // transaction commits, otherwise the commit would silently drop them.
                    await db.SaveChangesAsync(ct);
                }
            }

            // Renew only while this generation remains Running. This also prevents a heartbeat
            // racing cancellation/completion from resurrecting an execution lease.
            var lease = waitingForUser ? TimeSpan.FromDays(7) : CommandLease.For(command.Kind);
            var leaseExpiresAt = DateTime.UtcNow + lease;
            var renewed = await db.WorkstationCommands
                .Where(row => row.Id == request.CommandId
                    && row.DeviceId == request.DeviceId
                    && row.Kind == WorkstationCommandKind.RunPipelineSession
                    && row.Status == WorkstationCommandStatus.Running
                    && row.Attempts + 1 == request.Generation)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.LeaseExpiresAt, leaseExpiresAt), ct);
            if (renewed != 1)
                return Result.Failure<WorkstationCommandDto>(
                    "Command state changed while reporting progress.", ErrorKind.Conflict);

            await transaction.CommitAsync(ct);
            var currentPipelineCommand = await db.WorkstationCommands.AsNoTracking()
                .FirstAsync(row => row.Id == request.CommandId
                    && row.DeviceId == request.DeviceId, ct);
            return Result.Ok(EnqueueCommandHandler.MapCommand(currentPipelineCommand));
        });
    }
}

/// <summary>
/// Lists recent commands for a device the user owns.
/// </summary>
public class ListCommandsHandler : ICommandHandler<ListCommandsCommand, Result<IList<WorkstationCommandDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListCommandsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<WorkstationCommandDto>>> HandleAsync(ListCommandsCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var device = await db.DaemonDevices.FirstOrDefaultAsync(d => d.Id == command.Request.DeviceId, ct);
        if (device is null || device.IsRevoked || device.UserId != command.Request.UserId)
            return Result.Failure<IList<WorkstationCommandDto>>("Device not found.");
        var limit = Math.Clamp(command.Request.Limit, 1, 100);
        var rows = await db.WorkstationCommands
            .Where(c => c.DeviceId == command.Request.DeviceId)
            .OrderByDescending(c => c.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);
        var projectIds = rows
            .Where(r => r.ProjectId is not null && CommandSandbox.IsProjectKind(r.Kind))
            .Select(r => r.ProjectId!.Value)
            .Distinct()
            .ToList();
        var roots = await ProjectRuntimeResolver.ResolveRootsAsync(db, command.Request.DeviceId, projectIds, ct);
        var mapped = rows.Select(row =>
        {
            string? root = null;
            if (row.ProjectId is { } projectId && CommandSandbox.IsProjectKind(row.Kind))
                roots.TryGetValue(projectId, out root);
            return EnqueueCommandHandler.MapCommand(row, root);
        }).ToList();
        return Result.Ok((IList<WorkstationCommandDto>)mapped);
    }
}
