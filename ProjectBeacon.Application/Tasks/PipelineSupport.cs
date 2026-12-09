namespace ProjectBeacon.Application.Tasks;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Domain.Entities.Agents;
using Domain.Entities.Evals;
using Domain.Entities.Devices;
using Domain.Common;
using Application.Common;
using Application.Devices;
using Domain.Entities.Tasks;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Maps pipeline entities to DTOs and loads pipeline state. Also compares actor ids in constant time for the privileged close path.
/// </summary>
public static class PipelineMappers
{
    public static SubtaskDto ToDto(Subtask s)
    {
        var profile = BuiltInAgentProfiles.Resolve(s.ProfileKey, s.ProfileSnapshotJson);
        return new SubtaskDto(s.Id, s.Instructions, s.Status, s.DiffRef, s.Summary, s.ReopenCount,
            s.AllowedMcpTools, s.AllowedPaths, s.CreatedAt, s.UpdatedAt, s.TaskPhaseId,
            s.ProfileKey, s.WakePlannerAfter, profile?.Name, profile?.Mode.ToString() ?? "Act");
    }

    public static PipelineSessionDto ToDto(PipelineSession s) =>
        new(s.Id, s.TaskId, s.SubtaskId, s.Role, s.Status, s.ModelBackendId,
            s.LaunchSpec, s.PromptContext, s.LaunchedAt, s.ClosedAt, s.ActivityJson, s.LastActivityAt, s.FailureReason,
            HasExternalResult: s.ExternalSessionId is not null);

    public static ReviewVerdictDto ToDto(ReviewVerdict v) =>
        new(v.Id, v.TaskId, v.SubtaskId, v.Kind, v.Note, v.CreatedAt);

    public static PipelineStateDto ToState(
        TaskItem task,
        IReadOnlyList<Subtask> subtasks,
        IReadOnlyList<PipelineSession> sessions,
        IReadOnlyList<ReviewVerdict> verdicts) =>
        new(task.Id, task.Title, task.Status, task.PipelineStage, task.ReviewNotes,
            subtasks.Select(ToDto).ToList(),
            sessions.Select(ToDto).ToList(),
            verdicts.Select(ToDto).ToList());
}

internal static class PipelineSupport
{
    public static Task<TaskItem?> FindTaskAsync(IBeaconDb db, Guid taskId, CancellationToken ct)
        => db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);

    /// <summary>
    /// Adds a non-blocking proposal Inbox snapshot to pipeline close notes. Expired pending
    /// rows are excluded even when their durable status transition has not yet been materialized.
    /// </summary>
    public static async Task<string> AppendProposalInboxSummaryAsync(
        IBeaconDb db,
        Guid projectId,
        Guid taskId,
        string notes,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var pending = await db.Proposals.CountAsync(proposal =>
            proposal.ProjectId == projectId
            && proposal.TaskId == taskId
            && proposal.Status == ProposalStatus.Pending
            && proposal.ExpiresAt > now, ct);
        var conflicted = await db.Proposals.CountAsync(proposal =>
            proposal.ProjectId == projectId
            && proposal.TaskId == taskId
            && proposal.Status == ProposalStatus.Conflicted, ct);
        return notes.TrimEnd()
            + $"\n\nProposal Inbox at pipeline close (informational; does not block completion): {pending} Pending; {conflicted} Conflicted.";
    }

    public static Task<string?> RoleInstructionsAsync(
        IBeaconDb db, Guid projectId, PipelineRole role, CancellationToken ct)
        => db.RoleBindings.AsNoTracking()
            .Where(binding => binding.ProjectId == projectId && binding.Role == role)
            .Select(binding => binding.ProfileInstructions)
            .FirstOrDefaultAsync(ct);

    public static Task<string?> ProjectNameAsync(IBeaconDb db, Guid projectId, CancellationToken ct)
        => db.Projects.IgnoreQueryFilters()
            .Where(p => p.Id == projectId)
            .Select(p => p.Name)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Enters the executing stage while the task is in <see cref="TaskPipelineStage.ReopenedForRevision"/>,
    /// confirming the stage when it is already <see cref="TaskPipelineStage.Executing"/>. Returns the
    /// number of updated rows; zero means a concurrent transition moved the stage to something else.
    /// </summary>
    public static Task<int> EnterExecutingClaimAsync(IBeaconDb db, Guid taskId, CancellationToken ct)
        => db.Tasks
            .Where(t => t.Id == taskId
                && (t.PipelineStage == TaskPipelineStage.ReopenedForRevision
                    || t.PipelineStage == TaskPipelineStage.Executing))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PipelineStage, TaskPipelineStage.Executing), ct);

    /// <summary>
    /// Serializes Planner session creation/launch against Actor claims using the task row.
    /// This keeps the mutual-exclusion checks valid across concurrent manual and automatic actions.
    /// </summary>
    public static Task<int> LockPlannerPipelineAsync(IBeaconDb db, Guid taskId, CancellationToken ct)
        => db.Tasks
            .Where(t => t.Id == taskId
                && (t.PipelineStage == TaskPipelineStage.Planning
                    || t.PipelineStage == TaskPipelineStage.Executing))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PipelineStage, t => t.PipelineStage), ct);

    public static Task<int> LockPipelineStageAsync(
        IBeaconDb db, Guid taskId, TaskPipelineStage expectedStage, CancellationToken ct)
        => db.Tasks
            .Where(t => t.Id == taskId && t.PipelineStage == expectedStage)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PipelineStage, t => t.PipelineStage), ct);

    public static Task<bool> HasOpenPlannerSessionAsync(IBeaconDb db, Guid taskId, CancellationToken ct)
        => db.PipelineSessions.AnyAsync(s => s.TaskId == taskId
            && s.Role == PipelineRole.Planner
            && (s.Status == SessionStatus.Ready
                || s.Status == SessionStatus.Active
                || s.Status == SessionStatus.WaitingForUser), ct);

    public static Task<bool> HasOpenActorSessionAsync(IBeaconDb db, Guid taskId, Guid? exceptSessionId, CancellationToken ct)
        => db.PipelineSessions.AnyAsync(s => s.TaskId == taskId
            && s.Role == PipelineRole.Actor
            && (exceptSessionId == null || s.Id != exceptSessionId.Value)
            && (s.Status == SessionStatus.Ready
                || s.Status == SessionStatus.Active
                || s.Status == SessionStatus.WaitingForUser), ct);

    public static async Task<bool> HasEarlierUnfinishedSubtaskAsync(
        IBeaconDb db, Guid taskId, Guid subtaskId, CancellationToken ct)
    {
        // Let the database apply the same CreatedAt/Id ordering used by queue dispatch.
        // Include the candidate even when it is Failed so retries retain their FIFO slot.
        var firstQueuedId = await db.Subtasks
            .Where(s => s.TaskId == taskId
                && (s.Status == SubtaskStatus.Pending
                    || s.Status == SubtaskStatus.InProgress
                    || s.Status == SubtaskStatus.WaitingForUser
                    || s.Id == subtaskId))
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .Select(s => s.Id)
            .FirstOrDefaultAsync(ct);
        return firstQueuedId != subtaskId;
    }

    /// <summary>
    /// Rolls back a guarded stage claim made before an external side effect (spawn) failed:
    /// sets <paramref name="toStage"/> while the stage is still <paramref name="fromStage"/>.
    /// A concurrent transition that moved the stage first makes this a no-op.
    /// </summary>
    public static Task<int> RollbackStageAsync(
        IBeaconDb db, Guid taskId, TaskPipelineStage fromStage, TaskPipelineStage? toStage, CancellationToken ct)
        => db.Tasks
            .Where(t => t.Id == taskId && t.PipelineStage == fromStage)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PipelineStage, toStage), ct);

    public static async Task<PipelineStateDto> StateAsync(IBeaconDb db, TaskItem task, CancellationToken ct)
    {
        var subtasks = await db.Subtasks
            .Where(s => s.TaskId == task.Id)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .ToListAsync(ct);
        var sessions = await db.PipelineSessions
            .Where(s => s.TaskId == task.Id)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);
        var verdicts = await db.ReviewVerdicts
            .Where(v => v.TaskId == task.Id)
            .OrderBy(v => v.CreatedAt).ThenBy(v => v.Id)
            .ToListAsync(ct);

        var queuedSessionIds = new HashSet<Guid>();
        var pendingPipelinePayloads = await db.WorkstationCommands.IgnoreQueryFilters()
            .Where(c => c.ProjectId == task.ProjectId
                && c.Kind == WorkstationCommandKind.RunPipelineSession
                && c.Status == WorkstationCommandStatus.Pending)
            .Select(c => c.PayloadJson)
            .ToListAsync(ct);
        foreach (var payload in pendingPipelinePayloads)
        {
            try
            {
                using var command = JsonDocument.Parse(payload);
                if (command.RootElement.ValueKind == JsonValueKind.Object
                    && command.RootElement.TryGetProperty("sessionId", out var value)
                    && value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(value.GetString(), out var queuedId))
                    queuedSessionIds.Add(queuedId);
            }
            catch (JsonException)
            {
                // Malformed legacy commands are not displayed as queued sessions.
            }
        }

        var runtimeDeviceIds = await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(r => r.ProjectId == task.ProjectId)
            .Select(r => r.DeviceId)
            .Distinct()
            .ToListAsync(ct);
        var devices = runtimeDeviceIds.Count == 0
            ? new List<Domain.Entities.Devices.DaemonDevice>()
            : await db.DaemonDevices.IgnoreQueryFilters()
                .Where(d => runtimeDeviceIds.Contains(d.Id))
                .ToListAsync(ct);
        var nativeDevices = devices.Where(d => ProjectGitSyncPreflight.IsNativeRuntime(d.WorkstationJson)).ToList();
        var hasNativeWorkstation = nativeDevices.Count > 0;
        var hasOnlineNativeWorkstation = nativeDevices.Any(d => d.IsOnline(DateTime.UtcNow));

        var phases = await db.TaskPhases.Where(p => p.TaskId == task.Id).ToListAsync(ct);
        Guid? plannerBackendId = phases.Count > 0
            ? phases.FirstOrDefault(p => p.Key == "understand")?.ModelBackendId
            : await db.RoleBindings
                .Where(b => b.ProjectId == task.ProjectId && b.Role == PipelineRole.Planner)
                .Select(b => (Guid?)b.ModelBackendId)
                .FirstOrDefaultAsync(ct);
        var backendIds = sessions.Where(s => s.ModelBackendId is not null)
            .Select(s => s.ModelBackendId!.Value)
            .Append(plannerBackendId ?? Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        var modelBackends = await db.LocalModelBackends.AsNoTracking()
            .Where(b => backendIds.Contains(b.Id))
            .Select(b => new ModelBackendSummary(b.Id, b.Name, b.ContextSize))
            .ToListAsync(ct);
        var modelBackendsById = modelBackends.ToDictionary(backend => backend.Id);
        var existingBackendIds = modelBackendsById.Keys.ToHashSet();

        string? startBlockedReason = null;
        if (!hasNativeWorkstation)
            startBlockedReason = "PipelineNoNativeWorkstation";
        else if (!hasOnlineNativeWorkstation)
            startBlockedReason = "PipelineNativeWorkstationOffline";
        else if (plannerBackendId is null)
            startBlockedReason = "PipelineNoPlannerModelConfigured";
        else if (!existingBackendIds.Contains(plannerBackendId.Value))
            startBlockedReason = "PipelinePlannerModelMissing";
        else if (modelBackendsById[plannerBackendId.Value].ContextSize <= 0)
            startBlockedReason = "PipelineContextSizeInvalid";

        var state = PipelineMappers.ToState(task, subtasks, sessions, verdicts);
        var latestLanding = await db.LandingAttempts
            .Where(attempt => attempt.ProjectId == task.ProjectId && attempt.TaskId == task.Id)
            .OrderByDescending(attempt => attempt.CreatedAt)
            .ThenByDescending(attempt => attempt.Id)
            .FirstOrDefaultAsync(ct);

        var latestReviewRun = await db.ReviewRuns.AsNoTracking()
            .Where(run => run.ProjectId == task.ProjectId && run.TaskId == task.Id)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync(ct);
        var latestReviewRunDto = latestReviewRun is null
            ? null
            : new ReviewRunProofDto(
                latestReviewRun.Id,
                latestReviewRun.ReviewerType,
                latestReviewRun.Status,
                latestReviewRun.StartedAt,
                latestReviewRun.CompletedAt,
                latestReviewRun.IsCheckProof(),
                latestReviewRun.IsLandingProof(),
                latestReviewRun.CheckedSourceSha,
                latestReviewRun.CheckedTreeSha,
                latestReviewRun.CheckedBaseBranch);

        // A task can retain immutable proof after later task transitions. With a Beacon
        // LandingAttempt, require exact attempt/review/source/device/target identity.
        // AutoSync also permits a workstation-verified external merge without a Beacon
        // attempt; expose that proof only for the closed task's latest approved landing ReviewRun.
        RemoteLandingProofDto? remoteLandingProof = null;
        if (latestLanding is not null)
        {
            remoteLandingProof = await db.RemoteLandingProofs.AsNoTracking()
                .Where(proof => proof.ProjectId == task.ProjectId
                    && proof.TaskId == task.Id
                    && proof.ReviewRunId == latestLanding.ReviewRunId
                    && proof.SourceSha == latestLanding.SourceSha
                    && proof.DeviceId == latestLanding.DeviceId
                    && proof.TargetBranch == latestLanding.TargetBranch)
                .Select(proof => new RemoteLandingProofDto(
                    proof.GitHubRepository,
                    proof.PullRequestNumber,
                    proof.PullRequestUrl,
                    proof.SourceBranch,
                    proof.TargetBranch,
                    proof.SourceSha,
                    proof.MergeCommitSha,
                    proof.RemoteBaseSha,
                    proof.MergedAtUtc,
                    proof.VerifiedAtUtc))
                .SingleOrDefaultAsync(ct);
        }
        else if (task.Status == TaskItemStatus.Done
            && task.PipelineStage == TaskPipelineStage.Closed)
        {
            var latestReview = await db.ReviewRuns.AsNoTracking()
                .Where(run => run.ProjectId == task.ProjectId && run.TaskId == task.Id)
                .OrderByDescending(run => run.StartedAt)
                .ThenByDescending(run => run.Id)
                .FirstOrDefaultAsync(ct);
            var latestVerdict = await db.ReviewVerdicts.AsNoTracking()
                .Where(verdict => verdict.ProjectId == task.ProjectId && verdict.TaskId == task.Id)
                .OrderByDescending(verdict => verdict.CreatedAt)
                .ThenByDescending(verdict => verdict.Id)
                .FirstOrDefaultAsync(ct);

            if (latestReview is not null && latestReview.IsLandingProof()
                && latestVerdict?.Kind == ReviewVerdictKind.Approve
                && latestReview.StartedAt >= latestVerdict.CreatedAt)
            {
                remoteLandingProof = await db.RemoteLandingProofs.AsNoTracking()
                    .Where(proof => proof.ProjectId == task.ProjectId
                        && proof.TaskId == task.Id
                        && proof.ReviewRunId == latestReview.Id
                        && proof.SourceSha == latestReview.CheckedSourceSha
                        && proof.DeviceId == latestReview.CheckedDeviceId
                        && proof.TargetBranch == latestReview.CheckedBaseBranch)
                    .Select(proof => new RemoteLandingProofDto(
                        proof.GitHubRepository,
                        proof.PullRequestNumber,
                        proof.PullRequestUrl,
                        proof.SourceBranch,
                        proof.TargetBranch,
                        proof.SourceSha,
                        proof.MergeCommitSha,
                        proof.RemoteBaseSha,
                        proof.MergedAtUtc,
                        proof.VerifiedAtUtc))
                    .SingleOrDefaultAsync(ct);
            }
        }

        return state with
        {
            LatestLandingAttempt = latestLanding is null ? null : RequestLandingHandler.ToDto(latestLanding),
            RemoteLandingProof = remoteLandingProof,
            LatestReviewRun = latestReviewRunDto,
            CanStart = startBlockedReason is null,
            StartBlockedReason = startBlockedReason,
            Sessions = sessions.Select(session =>
            {
                string? blockedReason = null;
                if (session.Status == SessionStatus.Ready)
                {
                    if (!hasNativeWorkstation)
                        blockedReason = "PipelineNoNativeWorkstation";
                    else if (!hasOnlineNativeWorkstation)
                        blockedReason = "PipelineNativeWorkstationOffline";
                    else if (session.ModelBackendId is null)
                        blockedReason = "PipelineNoModelConfigured";
                    else if (!existingBackendIds.Contains(session.ModelBackendId.Value))
                        blockedReason = "PipelineModelMissing";
                }

                ModelBackendSummary? backend = session.ModelBackendId is { } modelId
                    && modelBackendsById.TryGetValue(modelId, out var foundBackend)
                        ? foundBackend
                        : null;
                if (session.Status == SessionStatus.Ready && blockedReason is null)
                {
                    if (session.ModelBackendId is null)
                        blockedReason = "PipelineNoModelConfigured";
                    else if (backend is null)
                        blockedReason = "PipelineModelMissing";
                    else if (backend.ContextSize <= 0)
                        blockedReason = "PipelineContextSizeInvalid";
                }
                var subtask = session.SubtaskId is { } subtaskId
                    ? subtasks.FirstOrDefault(item => item.Id == subtaskId)
                    : null;
                return PipelineMappers.ToDto(session) with
                {
                    CanLaunch = session.Status == SessionStatus.Ready && blockedReason is null,
                    LaunchBlockedReason = blockedReason,
                    IsQueued = queuedSessionIds.Contains(session.Id),
                    ModelName = backend?.Name,
                    AgentMode = session.Role == PipelineRole.Actor && subtask is not null
                        ? PipelineMappers.ToDto(subtask).AgentMode
                        : "Act"
                };
            }).ToList()
        };
    }

    public static async Task<List<PipelineSession>> OpenSessionsAsync(
        IBeaconDb db, Guid taskId, PipelineRole? role, CancellationToken ct)
    {
        var sessions = await db.PipelineSessions
            .Where(s => s.TaskId == taskId
                && (s.Status == SessionStatus.Ready || s.Status == SessionStatus.Active || s.Status == SessionStatus.WaitingForUser))
            .OrderBy(s => s.Id)
            .ToListAsync(ct);
        if (role is not null)
            sessions.RemoveAll(s => s.Role != role);
        return sessions;
    }

    public static async Task<int> StopActorSessionsAndCancelCommandsAsync(
        IBeaconDb db,
        Guid projectId,
        Guid taskId,
        Guid subtaskId,
        CancellationToken ct)
    {
        var sessions = await db.PipelineSessions.IgnoreQueryFilters()
            .Where(session => session.ProjectId == projectId
                && session.TaskId == taskId
                && session.Role == PipelineRole.Actor
                && session.SubtaskId == subtaskId)
            .ToListAsync(ct);

        foreach (var session in sessions.Where(session =>
            session.Status is SessionStatus.Ready or SessionStatus.Active or SessionStatus.WaitingForUser))
            session.Close();

        await db.SaveChangesAsync(ct);
        var changed = await CancelPipelineCommandsAsync(
            db, projectId, sessions.Select(session => session.Id).ToArray(), ct);
        await db.SaveChangesAsync(ct);
        return changed;
    }

    public static async Task<bool> HasRunningPipelineCommandAsync(
        IBeaconDb db,
        Guid projectId,
        Guid sessionId,
        CancellationToken ct)
    {
        var payloads = await db.WorkstationCommands
            .Where(command => command.ProjectId == projectId
                && command.Kind == WorkstationCommandKind.RunPipelineSession
                && command.Status == WorkstationCommandStatus.Running)
            .Select(command => command.PayloadJson)
            .ToListAsync(ct);
        return payloads.Any(payload => TryReadPipelineSessionId(payload) == sessionId);
    }

    public static async Task<int> CancelPipelineCommandsAsync(
        IBeaconDb db,
        Guid projectId,
        IReadOnlyCollection<Guid> sessionIds,
        CancellationToken ct)
    {
        if (sessionIds.Count == 0)
            return 0;

        var wantedSessions = sessionIds.ToHashSet();
        var candidates = await db.WorkstationCommands.IgnoreQueryFilters()
            .Where(command => command.ProjectId == projectId
                && command.Kind == WorkstationCommandKind.RunPipelineSession
                && (command.Status == WorkstationCommandStatus.Pending
                    || command.Status == WorkstationCommandStatus.Running))
            .ToListAsync(ct);
        var matching = candidates
            .Where(command => TryReadPipelineSessionId(command.PayloadJson) is { } sessionId
                && wantedSessions.Contains(sessionId))
            .ToArray();
        if (matching.Length == 0)
            return 0;

        var commandIds = matching.Select(command => command.Id).ToArray();
        var now = DateTime.UtcNow;

        // Revoke the command-bound credential immediately so no new Harness writes can be
        // accepted while the daemon is stopping the local turn.
        await db.ApiTokens
            .Where(token => token.ProjectId == projectId
                && token.ClientKind == ApiTokenClientKind.Harness
                && token.CommandId != null
                && commandIds.Contains(token.CommandId.Value)
                && token.RevokedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(token => token.RevokedAt, now), ct);

        var targetDeviceIds = matching.Select(command => command.DeviceId).Distinct().ToArray();
        var deviceProbeById = await db.DaemonDevices.AsNoTracking()
            .Where(device => targetDeviceIds.Contains(device.Id))
            .Select(device => new { device.Id, device.ProbeJson })
            .ToDictionaryAsync(device => device.Id, device => device.ProbeJson, ct);

        var existingStopPayloads = await db.WorkstationCommands
            .Where(command => command.ProjectId == projectId
                && command.Kind == WorkstationCommandKind.CancelRunningCommand
                && targetDeviceIds.Contains(command.DeviceId)
                && (command.Status == WorkstationCommandStatus.Pending
                    || command.Status == WorkstationCommandStatus.Running
                    || command.Status == WorkstationCommandStatus.Succeeded))
            .Select(command => command.PayloadJson)
            .ToListAsync(ct);
        var alreadyRequested = existingStopPayloads
            .Select(TryReadCancelRunningTarget)
            .Where(target => target is not null)
            .Select(target => target!.Value)
            .ToHashSet();

        var changed = 0;
        foreach (var candidate in matching)
        {
            var settled = false;
            for (var recheck = 0; recheck < 5; recheck++)
            {
                // Recovery and claim are allowed to race cancellation. Always make the
                // decision against the latest persisted state and generation.
                var current = await db.WorkstationCommands.AsNoTracking()
                    .Where(row => row.Id == candidate.Id && row.ProjectId == projectId)
                    .Select(row => new
                    {
                        row.Id,
                        row.DeviceId,
                        row.RequestedByUserId,
                        row.Status,
                        row.Attempts
                    })
                    .FirstOrDefaultAsync(ct);

                if (current is null
                    || current.Status is not (WorkstationCommandStatus.Pending or WorkstationCommandStatus.Running))
                {
                    settled = true;
                    break;
                }

                if (current.Status == WorkstationCommandStatus.Pending)
                {
                    // A pending command has not started locally. Cancel it with a
                    // compare-and-swap on both state and attempt count.
                    var cancelled = await db.WorkstationCommands
                        .Where(row => row.Id == current.Id
                            && row.ProjectId == projectId
                            && row.Status == WorkstationCommandStatus.Pending
                            && row.Attempts == current.Attempts)
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(row => row.Status, WorkstationCommandStatus.Cancelled)
                            .SetProperty(row => row.PendingSince, (DateTime?)null)
                            .SetProperty(row => row.CompletedAt, now)
                            .SetProperty(row => row.LeaseExpiresAt, (DateTime?)null), ct);
                    if (cancelled == 1)
                    {
                        changed++;
                        settled = true;
                        break;
                    }

                    continue;
                }

                var generation = current.Attempts + 1;
                var supportsStopAcknowledgement = deviceProbeById.TryGetValue(current.DeviceId, out var probeJson)
                    && WorkstationCapabilities.Supports(probeJson, WorkstationCapabilities.PipelineStopAckV1);
                var diagnostic = supportsStopAcknowledgement
                    ? "Pipeline cancellation requested; waiting for the workstation to acknowledge that this command generation has stopped."
                    : "The workstation does not advertise pipeline stop acknowledgement; Harness access was revoked, but local stop is unconfirmed.";

                var marked = await db.WorkstationCommands
                    .Where(row => row.Id == current.Id
                        && row.ProjectId == projectId
                        && row.Status == WorkstationCommandStatus.Running
                        && row.Attempts == current.Attempts)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(row => row.Error, diagnostic), ct);
                if (marked == 0)
                    continue;

                changed++;
                settled = true;
                if (supportsStopAcknowledgement)
                {
                    var target = (CommandId: current.Id, Generation: generation);
                    if (alreadyRequested.Add(target))
                    {
                        var payload = JsonSerializer.Serialize(new
                        {
                            targetCommandId = current.Id,
                            generation
                        });
                        db.WorkstationCommands.Add(WorkstationCommand.Create(
                            current.DeviceId,
                            WorkstationCommandKind.CancelRunningCommand,
                            payload,
                            projectId,
                            current.RequestedByUserId));
                    }
                }

                break;
            }

            if (!settled)
                throw new InvalidOperationException(
                    $"Pipeline command {candidate.Id} kept changing state during cancellation; retry the operation.");
        }
        // A Running command remains Running until the workstation stops its exact
        // generation and posts completion with Cancelled=true. This is the stop acknowledgement.
        await db.SaveChangesAsync(ct);
        return changed;
    }

    public static async Task<bool> HasRunningPipelineCommandForRoleAsync(
        IBeaconDb db,
        Guid projectId,
        Guid taskId,
        PipelineRole role,
        CancellationToken ct)
    {
        var sessionIds = (await db.PipelineSessions
            .Where(session => session.ProjectId == projectId
                && session.TaskId == taskId
                && session.Role == role)
            .Select(session => session.Id)
            .ToListAsync(ct)).ToHashSet();
        if (sessionIds.Count == 0)
            return false;

        var runningPayloads = await db.WorkstationCommands
            .Where(command => command.ProjectId == projectId
                && command.Kind == WorkstationCommandKind.RunPipelineSession
                && command.Status == WorkstationCommandStatus.Running)
            .Select(command => command.PayloadJson)
            .ToListAsync(ct);
        return runningPayloads.Any(payload =>
            TryReadPipelineSessionId(payload) is { } sessionId
            && sessionIds.Contains(sessionId));
    }

    public static async Task<bool> HasMatchingStopRequestAsync(
        IBeaconDb db,
        Guid projectId,
        Guid deviceId,
        Guid targetCommandId,
        int generation,
        CancellationToken ct)
    {
        if (projectId == Guid.Empty || deviceId == Guid.Empty
            || targetCommandId == Guid.Empty || generation < 1)
            return false;

        var payloads = await db.WorkstationCommands.AsNoTracking()
            .Where(command => command.ProjectId == projectId
                && command.DeviceId == deviceId
                && command.Kind == WorkstationCommandKind.CancelRunningCommand
                && (command.Status == WorkstationCommandStatus.Running
                    || command.Status == WorkstationCommandStatus.Succeeded
                    // An idempotent stop request may be requeued after its first claim.
                    // Attempts > 0 proves that the server previously delivered the request;
                    // a fresh, never-claimed Pending row must not authorize an acknowledgement.
                    || (command.Status == WorkstationCommandStatus.Pending && command.Attempts > 0)))
            .Select(command => command.PayloadJson)
            .ToListAsync(ct);
        return payloads.Any(payload =>
            TryReadCancelRunningTarget(payload) is { } target
            && target.CommandId == targetCommandId
            && target.Generation == generation);
    }

    private static (Guid CommandId, int Generation)? TryReadCancelRunningTarget(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            return null;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("targetCommandId", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || !Guid.TryParse(idElement.GetString(), out var commandId)
                || commandId == Guid.Empty
                || !root.TryGetProperty("generation", out var generationElement)
                || !generationElement.TryGetInt32(out var generation)
                || generation < 1)
                return null;
            return (commandId, generation);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static async Task<bool> HasActivePipelineWorkForTaskAsync(
        IBeaconDb db,
        Guid projectId,
        Guid taskId,
        CancellationToken ct)
    {
        var sessions = (await db.PipelineSessions
            .Where(session => session.ProjectId == projectId && session.TaskId == taskId)
            .Select(session => new { session.Id, session.Status })
            .ToListAsync(ct)).ToArray();
        if (sessions.Any(session =>
            session.Status is SessionStatus.Ready or SessionStatus.Active or SessionStatus.WaitingForUser))
            return true;

        var sessionIds = sessions.Select(session => session.Id).ToHashSet();
        var reviewRunIds = (await db.ReviewRuns
            .Where(run => run.ProjectId == projectId && run.TaskId == taskId)
            .Select(run => run.Id)
            .ToListAsync(ct)).ToHashSet();
        var commands = await db.WorkstationCommands
            .Where(command => command.ProjectId == projectId
                && (command.Kind == WorkstationCommandKind.RunPipelineSession
                    || command.Kind == WorkstationCommandKind.RunReviewCheck)
                && (command.Status == WorkstationCommandStatus.Pending
                    || command.Status == WorkstationCommandStatus.Running))
            .Select(command => new { command.Kind, command.PayloadJson })
            .ToListAsync(ct);

        return commands.Any(command =>
            TryReadJsonGuid(command.PayloadJson, "taskId") == taskId
            || (command.Kind == WorkstationCommandKind.RunPipelineSession
                && TryReadJsonGuid(command.PayloadJson, "sessionId") is { } sessionId
                && sessionIds.Contains(sessionId))
            || (command.Kind == WorkstationCommandKind.RunReviewCheck
                && TryReadJsonGuid(command.PayloadJson, "reviewRunId") is { } reviewRunId
                && reviewRunIds.Contains(reviewRunId)));
    }

    public static Task<bool> HasActivePipelineCommandsForProjectAsync(
        IBeaconDb db,
        Guid projectId,
        CancellationToken ct) =>
        db.WorkstationCommands.AnyAsync(command => command.ProjectId == projectId
            && (command.Kind == WorkstationCommandKind.RunPipelineSession
                || command.Kind == WorkstationCommandKind.RunReviewCheck)
            && (command.Status == WorkstationCommandStatus.Pending
                || command.Status == WorkstationCommandStatus.Running), ct);

    public static async Task<bool> HasRunningPipelineCommandForTaskAsync(
        IBeaconDb db,
        Guid projectId,
        Guid taskId,
        CancellationToken ct)
    {
        var sessionIds = (await db.PipelineSessions
            .Where(session => session.ProjectId == projectId && session.TaskId == taskId)
            .Select(session => session.Id)
            .ToListAsync(ct)).ToHashSet();
        if (sessionIds.Count == 0)
            return false;

        var runningPayloads = await db.WorkstationCommands
            .Where(command => command.ProjectId == projectId
                && command.Kind == WorkstationCommandKind.RunPipelineSession
                && command.Status == WorkstationCommandStatus.Running)
            .Select(command => command.PayloadJson)
            .ToListAsync(ct);
        return runningPayloads.Any(payload =>
            TryReadPipelineSessionId(payload) is { } sessionId
            && sessionIds.Contains(sessionId));
    }

    public static async Task<bool> HasRunningReviewCheckCommandAsync(
        IBeaconDb db,
        Guid projectId,
        Guid taskId,
        CancellationToken ct)
    {
        var reviewRunIds = (await db.ReviewRuns
            .Where(run => run.ProjectId == projectId && run.TaskId == taskId)
            .Select(run => run.Id)
            .ToListAsync(ct)).ToHashSet();

        var payloads = await db.WorkstationCommands
            .Where(command => command.ProjectId == projectId
                && command.Kind == WorkstationCommandKind.RunReviewCheck
                && command.Status == WorkstationCommandStatus.Running)
            .Select(command => command.PayloadJson)
            .ToListAsync(ct);
        return payloads.Any(payload =>
            TryReadJsonGuid(payload, "taskId") == taskId
            || (TryReadJsonGuid(payload, "reviewRunId") is { } reviewRunId
                && reviewRunIds.Contains(reviewRunId)));
    }

    public static async Task<int> CancelReviewCheckCommandsAsync(
        IBeaconDb db,
        Guid projectId,
        Guid taskId,
        CancellationToken ct)
    {
        var reviewRunIds = (await db.ReviewRuns.IgnoreQueryFilters()
            .Where(run => run.ProjectId == projectId
                && run.TaskId == taskId
                && run.Status == ReviewRunStatus.Started)
            .Select(run => run.Id)
            .ToListAsync(ct)).ToHashSet();

        var candidates = await db.WorkstationCommands.IgnoreQueryFilters()
            .Where(command => command.ProjectId == projectId
                && command.Kind == WorkstationCommandKind.RunReviewCheck
                && (command.Status == WorkstationCommandStatus.Pending
                    || command.Status == WorkstationCommandStatus.Running))
            .Select(command => new { command.Id, command.PayloadJson, command.Status })
            .ToListAsync(ct);

        var matching = candidates
            .Select(candidate => new
            {
                candidate.Id,
                candidate.Status,
                PayloadTaskId = TryReadJsonGuid(candidate.PayloadJson, "taskId"),
                ReviewRunId = TryReadJsonGuid(candidate.PayloadJson, "reviewRunId")
            })
            .Where(candidate => candidate.PayloadTaskId == taskId
                || (candidate.ReviewRunId is { } runId && reviewRunIds.Contains(runId)))
            .ToArray();
        if (matching.Length == 0)
            return 0;

        var now = DateTime.UtcNow;
        var changed = 0;
        var cancelledReviewRunIds = new HashSet<Guid>();

        foreach (var candidate in matching.Where(candidate =>
            candidate.Status == WorkstationCommandStatus.Pending))
        {
            var cancelled = await db.WorkstationCommands
                .Where(command => command.Id == candidate.Id
                    && command.ProjectId == projectId
                    && command.Status == WorkstationCommandStatus.Pending)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(command => command.Status, WorkstationCommandStatus.Cancelled)
                    .SetProperty(command => command.PendingSince, (DateTime?)null)
                    .SetProperty(command => command.CompletedAt, now)
                    .SetProperty(command => command.LeaseExpiresAt, (DateTime?)null), ct);
            if (cancelled == 1)
            {
                changed++;
                if (candidate.ReviewRunId is { } runId && reviewRunIds.Contains(runId))
                    cancelledReviewRunIds.Add(runId);
            }
        }

        // A Pending review check never started, so finish its ReviewRun now. Use a
        // guarded update so a concurrent successful completion cannot be overwritten.
        foreach (var runId in cancelledReviewRunIds)
        {
            await db.ReviewRuns.IgnoreQueryFilters()
                .Where(run => run.Id == runId
                    && run.ProjectId == projectId
                    && run.Status == ReviewRunStatus.Started)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(run => run.Status, ReviewRunStatus.Failed)
                    .SetProperty(run => run.Findings, "Pipeline was cancelled before the review check started.")
                    .SetProperty(run => run.CompletedAt, now), ct);
        }

        // Re-read after the guarded Pending updates. A command may have been claimed
        // between the initial snapshot and the update; those rows now need the same
        // unconfirmed-stop diagnostic as commands that were already Running.
        var candidateIds = matching.Select(candidate => candidate.Id).ToArray();
        var runningCommandIds = await db.WorkstationCommands
            .Where(command => command.ProjectId == projectId
                && candidateIds.Contains(command.Id)
                && command.Kind == WorkstationCommandKind.RunReviewCheck
                && command.Status == WorkstationCommandStatus.Running)
            .Select(command => command.Id)
            .ToArrayAsync(ct);
        if (runningCommandIds.Length > 0)
        {
            // RunReviewCheck does not yet participate in the daemon stop/ack control lane.
            // Keep a live process visibly Running; terminal cancellation would falsely imply
            // that the workstation stopped it and would strand the ReviewRun without completion.
            changed += await db.WorkstationCommands
                .Where(command => command.ProjectId == projectId
                    && runningCommandIds.Contains(command.Id)
                    && command.Status == WorkstationCommandStatus.Running)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(command => command.Error,
                        "Pipeline cancellation requested; this review check does not support stop acknowledgement. Local execution remains unconfirmed until completion or recovery."), ct);
        }

        return changed;
    }

    private static Guid? TryReadJsonGuid(string payloadJson, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(propertyName, out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var parsed)
                    ? parsed
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Guid? TryReadPipelineSessionId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("sessionId", out var sessionId)
                && sessionId.ValueKind == JsonValueKind.String
                && Guid.TryParse(sessionId.GetString(), out var parsed)
                    ? parsed
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static int MaxReopenCycles()
    {
        var raw = Environment.GetEnvironmentVariable("BEACON_MAX_REOPEN_CYCLES");
        return int.TryParse(raw, out var value) && value > 0 ? value : 3;
    }

    public static async Task<bool> IsPrivilegedAsync(IBeaconDb db, string actorId, CancellationToken ct)
    {
        var workerToken = Environment.GetEnvironmentVariable("BEACON_WORKER_TOKEN");
        if (!string.IsNullOrEmpty(workerToken) && FixedTimeEquals(actorId, workerToken))
            return true;
        if (!Guid.TryParse(actorId, out var userId))
            return false;
        return await db.Users.AnyAsync(u => u.Id == userId && u.IsAdmin, ct);
    }

    public static bool FixedTimeEquals(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        if (aBytes.Length != bBytes.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }
    private sealed record ModelBackendSummary(Guid Id, string Name, int ContextSize);

}

