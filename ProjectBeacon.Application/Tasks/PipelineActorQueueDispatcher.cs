namespace ProjectBeacon.Application.Tasks;

using Application.Persistence;
using Application.Authorization;
using Application.Common;
using Application.Security;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Advances the task's single-Actor queue. Planner turns are never kept alive while Actors run:
/// after a completed Actor the dispatcher either starts the next Actor or creates a fresh Planner
/// session when the queue is empty or an explicit checkpoint was requested.
/// </summary>
public sealed class PipelineActorQueueDispatcher
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ISessionSpawner _spawner;
    private readonly ISecretProtector? _secrets;

    public PipelineActorQueueDispatcher(
        IBeaconDbFactory dbFactory,
        ISessionSpawner spawner,
        ISecretProtector? secrets = null)
    {
        _dbFactory = dbFactory;
        _spawner = spawner;
        _secrets = secrets;
    }

    public Task DispatchNextAsync(Guid taskId, CancellationToken ct = default) =>
        DispatchAfterActorTerminalAsync(taskId, null, ct);

    /// <summary>
    /// Advances the Actor queue after a subtask is explicitly failed, including a Pending
    /// subtask that never had an Actor session.
    /// </summary>
    public Task DispatchAfterSubtaskFailureAsync(Guid taskId, Guid subtaskId, CancellationToken ct = default) =>
        DispatchAfterActorTerminalAsync(taskId, subtaskId, ct);

    /// <summary>
    /// Advances the queue after a human manually reports a subtask result. Native Actor
    /// reports are advanced by CompleteCommandHandler after the workstation command ends.
    /// </summary>
    public Task DispatchAfterSubtaskCompletionAsync(Guid taskId, Guid subtaskId, CancellationToken ct = default) =>
        DispatchAfterActorTerminalAsync(taskId, subtaskId, ct);

    public async Task DispatchNextAsync(Guid taskId, Guid? completedSessionId, CancellationToken ct = default)
    {
        if (completedSessionId is null)
        {
            await DispatchAfterActorTerminalAsync(taskId, null, ct);
            return;
        }

        await using var db = _dbFactory.CreateDbContext();
        var completed = await db.PipelineSessions.AsNoTracking()
            .Where(s => s.Id == completedSessionId && s.TaskId == taskId)
            .Select(s => new { s.Role, s.SubtaskId })
            .FirstOrDefaultAsync(ct);
        if (completed is null)
            return;

        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            return;

        // A closed session can still have a local process draining after a human verdict or
        // cancellation. Never release the FIFO queue while another command of this role runs.
        if (await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                db, task.ProjectId, taskId, completed.Role, ct))
            return;

        // A completed initial Planner may still be in Planning when it produced no subtasks.
        // Subtask creation moves the task to Executing before any Actor can be queued.
        if (completed.Role == PipelineRole.Planner)
        {
            // A previous Planner can finish after Review has reopened a subtask. In that
            // case the Review completion may have deferred Actor dispatch while this Planner
            // was still open; its terminal event is the retry signal for the same queue.
            if (task.PipelineStage is TaskPipelineStage.Executing or TaskPipelineStage.ReopenedForRevision)
            {
                var deferredCheckpointId = await db.Subtasks
                    .Where(subtask => subtask.TaskId == taskId
                        && subtask.WakePlannerAfter
                        && (subtask.Status == SubtaskStatus.Done || subtask.Status == SubtaskStatus.Failed))
                    .OrderBy(subtask => subtask.CreatedAt).ThenBy(subtask => subtask.Id)
                    .Select(subtask => (Guid?)subtask.Id)
                    .FirstOrDefaultAsync(ct);
                if (deferredCheckpointId is { } checkpointId)
                {
                    if (task.PipelineStage == TaskPipelineStage.ReopenedForRevision)
                    {
                        await using var checkpointDb = _dbFactory.CreateDbContext();
                        var entered = await PipelineSupport.EnterExecutingClaimAsync(checkpointDb, taskId, ct);
                        if (entered == 0)
                            return;
                    }

                    await WakePlannerAsync(taskId, "checkpoint", checkpointId, ct);
                    return;
                }
            }

            if (task.PipelineStage == TaskPipelineStage.ReopenedForRevision)
            {
                var pendingAfterReopen = await db.Subtasks.AnyAsync(
                    subtask => subtask.TaskId == taskId && subtask.Status == SubtaskStatus.Pending, ct);
                if (pendingAfterReopen)
                {
                    await DispatchActorAsync(taskId, ct);
                    return;
                }

                var unfinishedAfterReopen = await db.Subtasks.AnyAsync(subtask =>
                    subtask.TaskId == taskId
                    && (subtask.Status == SubtaskStatus.InProgress
                        || subtask.Status == SubtaskStatus.WaitingForUser), ct);
                if (unfinishedAfterReopen)
                    return;

                // A legacy duplicate Planner may still be open. Do not move the stage
                // forward until every Planner turn is terminal; its later completion will
                // retry this ReopenedForRevision branch.
                var anotherPlannerIsOpen = await db.PipelineSessions.AnyAsync(session =>
                    session.TaskId == taskId
                    && session.Role == PipelineRole.Planner
                    && (session.Status == SessionStatus.Ready
                        || session.Status == SessionStatus.Active
                        || session.Status == SessionStatus.WaitingForUser), ct);
                if (anotherPlannerIsOpen)
                    return;

                await using var reopenDb = _dbFactory.CreateDbContext();
                var entered = await PipelineSupport.EnterExecutingClaimAsync(reopenDb, taskId, ct);
                if (entered == 1)
                    await WakePlannerAsync(taskId, "queue-empty", null, ct);
                return;
            }

            if (task.PipelineStage == TaskPipelineStage.Planning)
            {
                await DispatchActorAsync(taskId, ct);
                await AddPlannerNoOpAttentionIfNeededAsync(taskId, completedSessionId.Value, ct);
                return;
            }

            if (task.PipelineStage == TaskPipelineStage.Executing)
            {
                // A Planner wake that finishes without creating work or starting Review
                // requires human attention; do not recursively wake Planner until the cap.
                await DispatchActorAsync(taskId, ct);
                await AddPlannerNoOpAttentionIfNeededAsync(taskId, completedSessionId.Value, ct);
                return;
            }
            return;
        }

        if (task.PipelineStage is not (TaskPipelineStage.Executing or TaskPipelineStage.ReopenedForRevision))
            return;

        if (completed.Role == PipelineRole.Review && task.PipelineStage == TaskPipelineStage.ReopenedForRevision)
        {
            var pendingAfterReview = await db.Subtasks.AnyAsync(
                s => s.TaskId == taskId && s.Status == SubtaskStatus.Pending, ct);
            if (pendingAfterReview)
            {
                await DispatchActorAsync(taskId, ct);
                return;
            }

            // A reopen can exceed MaxReopenCycles and leave no Pending subtask. If the
            // original Planner turn is still open (for example it initiated Review itself),
            // leave the task ReopenedForRevision. Its terminal event will retry this branch
            // and then wake a fresh Planner without losing the handoff.
            var openPlannerAfterReview = await db.PipelineSessions.AnyAsync(s =>
                s.TaskId == taskId
                && s.Role == PipelineRole.Planner
                && (s.Status == SessionStatus.Ready
                    || s.Status == SessionStatus.Active
                    || s.Status == SessionStatus.WaitingForUser), ct);
            if (openPlannerAfterReview)
                return;

            // Move back into Executing so the Planner can inspect the final reports and decide
            // whether to finish or create a new piece of work.
            await using var reopenDb = _dbFactory.CreateDbContext();
            var entered = await PipelineSupport.EnterExecutingClaimAsync(reopenDb, taskId, ct);
            if (entered == 1)
                await WakePlannerAsync(taskId, "queue-empty", null, ct);
            return;
        }

        if (completed.Role == PipelineRole.Actor)
            await DispatchAfterActorTerminalAsync(taskId, completed.SubtaskId, ct);
    }

    private async Task DispatchAfterActorTerminalAsync(Guid taskId, Guid? completedSubtaskId, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null || task.PipelineStage is not (TaskPipelineStage.Executing or TaskPipelineStage.ReopenedForRevision))
            return;
        if (await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                db, task.ProjectId, taskId, PipelineRole.Planner, ct)
            || await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                db, task.ProjectId, taskId, PipelineRole.Review, ct)
            || await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                db, task.ProjectId, taskId, PipelineRole.Actor, ct))
            return;

        var activeActors = await db.PipelineSessions.AsNoTracking()
            .AnyAsync(s => s.TaskId == taskId && s.Role == PipelineRole.Actor
                && (s.Status == SessionStatus.Active || s.Status == SessionStatus.WaitingForUser), ct);
        if (activeActors)
            return;

        // Do not start an Actor while a Planner turn is still open. This matters when
        // a human fails a queued subtask while the Planner is preparing another batch.
        var openPlanner = await db.PipelineSessions.AsNoTracking()
            .AnyAsync(s => s.TaskId == taskId && s.Role == PipelineRole.Planner
                && (s.Status == SessionStatus.Ready || s.Status == SessionStatus.Active
                    || s.Status == SessionStatus.WaitingForUser), ct);
        if (openPlanner)
            return;

        // Do not consume a checkpoint until the wake transaction has actually created
        // the Planner session (or recorded a terminal human-attention condition). If another
        // Planner wins the race, the one-shot signal remains available for the next turn.
        var checkpointSubtaskId = completedSubtaskId is { } candidateId
            && await db.Subtasks.AnyAsync(s => s.Id == candidateId && s.TaskId == taskId
                && s.WakePlannerAfter
                && (s.Status == SubtaskStatus.Done || s.Status == SubtaskStatus.Failed), ct)
                    ? candidateId
                    : await db.Subtasks
                        .Where(s => s.TaskId == taskId
                            && s.WakePlannerAfter
                            && (s.Status == SubtaskStatus.Done || s.Status == SubtaskStatus.Failed))
                        .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
                        .Select(s => (Guid?)s.Id)
                        .FirstOrDefaultAsync(ct);
        if (checkpointSubtaskId is not null)
        {
            await WakePlannerAsync(taskId, "checkpoint", checkpointSubtaskId, ct);
            return;
        }

        var readyActor = await db.PipelineSessions.AnyAsync(s => s.TaskId == taskId
            && s.Role == PipelineRole.Actor && s.Status == SessionStatus.Ready, ct);
        var pending = await db.Subtasks.AnyAsync(s => s.TaskId == taskId && s.Status == SubtaskStatus.Pending, ct);
        if (readyActor || pending)
        {
            await DispatchActorAsync(taskId, ct);
            return;
        }

        var unfinished = await db.Subtasks.AnyAsync(s => s.TaskId == taskId
            && (s.Status == SubtaskStatus.InProgress || s.Status == SubtaskStatus.WaitingForUser), ct);
        if (unfinished)
            return;

        await WakePlannerAsync(taskId, "queue-empty", null, ct);
    }

    private async Task DispatchActorAsync(Guid taskId, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null || task.PipelineStage is not (TaskPipelineStage.Executing or TaskPipelineStage.ReopenedForRevision))
            return;
        if (await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                db, task.ProjectId, taskId, PipelineRole.Planner, ct)
            || await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                db, task.ProjectId, taskId, PipelineRole.Review, ct)
            || await PipelineSupport.HasRunningPipelineCommandForRoleAsync(
                db, task.ProjectId, taskId, PipelineRole.Actor, ct))
            return;

        // Never start an Actor while any Planner turn is open, including a Ready
        // session that is still waiting for the workstation command queue.
        if (await PipelineSupport.HasOpenPlannerSessionAsync(db, taskId, ct))
            return;

        // Resolve the queue head before looking for reusable sessions. A Ready
        // Actor for a later subtask must never jump ahead of an earlier Pending item.
        // InProgress/WaitingForUser without an open session is a crashed predecessor:
        // stop and require recovery instead of silently dispatching the next item.
        var queueHead = await db.Subtasks.AsNoTracking()
            .Where(subtask => subtask.TaskId == taskId
                && (subtask.Status == SubtaskStatus.Pending
                    || subtask.Status == SubtaskStatus.InProgress
                    || subtask.Status == SubtaskStatus.WaitingForUser))
            .OrderBy(subtask => subtask.CreatedAt).ThenBy(subtask => subtask.Id)
            .Select(subtask => new { subtask.Id, subtask.Status })
            .FirstOrDefaultAsync(ct);
        if (queueHead is null)
            return;

        var queueHeadActor = await db.PipelineSessions.AsNoTracking()
            .Where(session => session.TaskId == taskId
                && session.Role == PipelineRole.Actor
                && session.SubtaskId == queueHead.Id
                && (session.Status == SessionStatus.Ready
                    || session.Status == SessionStatus.Active
                    || session.Status == SessionStatus.WaitingForUser))
            .OrderBy(session => session.Id)
            .FirstOrDefaultAsync(ct);

        if (queueHeadActor?.Status is SessionStatus.Active or SessionStatus.WaitingForUser)
            return;

        Guid sessionId;
        if (queueHeadActor is { Status: SessionStatus.Ready })
        {
            sessionId = queueHeadActor.Id;
        }
        else
        {
            // A claimed predecessor without an open session cannot be safely skipped.
            if (queueHead.Status != SubtaskStatus.Pending)
                return;

            // A different open Actor indicates stale/legacy queue state. Do not start
            // a new item beside it; leave the queue blocked for explicit recovery.
            if (await PipelineSupport.HasOpenActorSessionAsync(db, taskId, null, ct))
                return;

            var dispatcherActor = DispatcherActor(task.ProjectId, task.Id);
            var started = await new StartActorSessionHandler(_dbFactory, _spawner)
                .HandleAsync(new StartActorSessionCommand(
                    new StartActorSessionRequest(taskId, queueHead.Id), dispatcherActor), ct);
            if (!started.Success || started.Value is null)
                return;
            sessionId = started.Value.Id;
        }

        // If no native executor is online, the session stays Ready for the human fallback.
        var dispatcherActorForTask = DispatcherActor(task.ProjectId, task.Id);
        var launch = await new LaunchSessionHandler(_dbFactory, secrets: _secrets)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(sessionId), dispatcherActorForTask), ct);
        if (!launch.Success
            && string.Equals(
                launch.ErrorCode,
                ErrorCodes.PipelineModelRuntimeOwnerMismatch,
                StringComparison.Ordinal))
        {
            // LaunchSessionHandler fails the Actor session and subtask atomically and
            // publishes the failure report. Leave a durable queue-level explanation too.
            await RecordActorAttentionAsync(
                taskId,
                queueHead.Id,
                "The Actor subtask was failed because its model backend belongs to a different user than the workstation pinned to this task. Rebind the Actor model to a backend owned by the pinned workstation user, then retry the failed subtask.",
                ct);
        }
    }

    private async Task WakePlannerAsync(
        Guid taskId, string trigger, Guid? checkpointSubtaskId, CancellationToken ct)
    {
        Guid? plannerSessionId = null;
        await using (var db = _dbFactory.CreateDbContext())
        {
            var strategy = db.Database.CreateExecutionStrategy();
            plannerSessionId = await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
                if (task?.PipelineStage != TaskPipelineStage.Executing)
                    return null;

                // Serialize concurrent wake attempts on the task row. The stage remains
                // Executing; this compare-and-update is a lightweight claim, not a new state.
                var claimed = await db.Tasks.Where(t => t.Id == taskId
                        && t.PipelineStage == TaskPipelineStage.Executing)
                    .ExecuteUpdateAsync(update => update.SetProperty(t => t.PipelineStage, TaskPipelineStage.Executing), ct);
                if (claimed == 0)
                    return null;

                var alreadyOpen = await db.PipelineSessions.AnyAsync(s => s.TaskId == taskId
                    && s.Role == PipelineRole.Planner
                    && (s.Status == SessionStatus.Ready || s.Status == SessionStatus.Active
                        || s.Status == SessionStatus.WaitingForUser), ct);
                if (alreadyOpen)
                    return null;

                var subtasks = await db.Subtasks.Where(s => s.TaskId == taskId)
                    .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(ct);
                var pending = subtasks.Any(s => s.Status == SubtaskStatus.Pending);
                var unfinished = subtasks.Any(s => s.Status is SubtaskStatus.InProgress or SubtaskStatus.WaitingForUser);
                var checkpointWake = string.Equals(trigger, "checkpoint", StringComparison.Ordinal);
                if (unfinished || (!checkpointWake && pending))
                    return null;

                if (checkpointWake && (checkpointSubtaskId is not { } checkpointId
                    || !await db.Subtasks.AnyAsync(s => s.Id == checkpointId
                        && s.TaskId == taskId && s.WakePlannerAfter, ct)))
                    return null;

                var plannerSessions = await db.PipelineSessions
                    .CountAsync(s => s.TaskId == taskId && s.Role == PipelineRole.Planner, ct);
                var wakeCount = Math.Max(0, plannerSessions - 1);
                var wakeLimit = MaxPlannerWakeups();
                if (wakeCount >= wakeLimit)
                {
                    await RecordPlannerAttentionAsync(
                        db, task,
                        $"Planner wake-up limit ({wakeLimit}) reached. The pipeline remains in Executing and requires a human decision.", ct);
                    if (checkpointWake && checkpointSubtaskId is { } limitedCheckpointId)
                        await ConsumePlannerCheckpointAsync(db, taskId, limitedCheckpointId, ct);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return null;
                }

                var now = DateTime.UtcNow;
                var pendingProposalCount = await db.Proposals.CountAsync(proposal =>
                    proposal.ProjectId == task.ProjectId
                    && proposal.TaskId == taskId
                    && proposal.Status == ProposalStatus.Pending
                    && proposal.ExpiresAt > now, ct);
                var conflictedProposalCount = await db.Proposals.CountAsync(proposal =>
                    proposal.ProjectId == task.ProjectId
                    && proposal.TaskId == taskId
                    && proposal.Status == ProposalStatus.Conflicted, ct);
                var recentRejectedProposals = await db.Proposals.AsNoTracking()
                    .Where(proposal => proposal.ProjectId == task.ProjectId
                        && proposal.TaskId == taskId
                        && proposal.Status == ProposalStatus.Rejected)
                    .OrderByDescending(proposal => proposal.DecidedAt ?? proposal.CreatedAt)
                    .Take(5)
                    .Select(proposal => new ProposalWakeRejection(
                        proposal.TargetKind, proposal.TargetId, proposal.DecisionNote))
                    .ToListAsync(ct);
                var proposalSummary = new ProposalWakeSummary(
                    pendingProposalCount, conflictedProposalCount, recentRejectedProposals);

                var workspace = await db.TaskWorkspaceSections.AsNoTracking()
                    .Where(section => section.TaskId == taskId)
                    .OrderBy(section => section.Key)
                    .Select(section => new TaskWorkspaceSectionSummaryDto(
                        section.Id, section.Key, section.Title, section.Abstract, section.Kind,
                        section.AuthorType, section.AuthorId, section.AuthorRole, section.AuthorProfileKey,
                        section.AuthorSubtaskId, section.AuthorSessionId, section.Revision,
                        section.CreatedAt, section.UpdatedAt))
                    .Take(100)
                    .ToListAsync(ct);

                SpawnedSession spawned;
                try
                {
                    spawned = await _spawner.SpawnAsync(db, task.ProjectId, PipelineRole.Planner, task.Id, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await RecordPlannerAttentionAsync(db, task,
                        $"Planner could not be started automatically: {ex.Message}. Use Retry planner or Start review manually.", ct);
                    if (checkpointWake && checkpointSubtaskId is { } failedCheckpointId)
                        await ConsumePlannerCheckpointAsync(db, taskId, failedCheckpointId, ct);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return null;
                }

                if (spawned.ModelBackendId is null)
                {
                    await RecordPlannerAttentionAsync(db, task,
                        "Planner model is not configured. The pipeline remains in Executing and requires a human decision.", ct);
                    if (checkpointWake && checkpointSubtaskId is { } noModelCheckpointId)
                        await ConsumePlannerCheckpointAsync(db, taskId, noModelCheckpointId, ct);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return null;
                }

                var plannerInstructions = await PipelineSupport.RoleInstructionsAsync(
                    db, task.ProjectId, PipelineRole.Planner, ct);
                var prompt = SessionPrompts.PlannerWake(
                    task, subtasks, workspace, wakeCount + 1, wakeLimit, plannerInstructions, proposalSummary);
                var session = PipelineSession.Create(task.Id, task.ProjectId, PipelineRole.Planner,
                    prompt, null, spawned.ModelBackendId, spawned.LaunchSpec);
                db.PipelineSessions.Add(session);
                await db.SaveChangesAsync(ct);
                if (checkpointWake && checkpointSubtaskId is { } createdCheckpointId)
                    await ConsumePlannerCheckpointAsync(db, taskId, createdCheckpointId, ct);
                await transaction.CommitAsync(ct);
                return (Guid?)session.Id;
            });
        }

        if (plannerSessionId is { } sessionId)
        {
            await using var dispatchDb = _dbFactory.CreateDbContext();
            var task = await dispatchDb.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == taskId, ct);
            if (task is null)
                return;

            var dispatcherActor = DispatcherActor(task.ProjectId, task.Id);
            var launch = await new LaunchSessionHandler(_dbFactory, secrets: _secrets)
                .HandleAsync(new LaunchSessionCommand(
                    new LaunchSessionRequest(sessionId), dispatcherActor), ct);
            if (!launch.Success
                && string.Equals(
                    launch.ErrorCode,
                    ErrorCodes.PipelineModelRuntimeOwnerMismatch,
                    StringComparison.Ordinal))
            {
                await RecordAttentionAsync(
                    taskId,
                    "The automatic Planner wake was blocked because the Planner model backend belongs to a different user than the workstation pinned to this task. Rebind the Planner model to a backend owned by the pinned workstation user, then retry Planner.",
                    ct);
            }
        }
    }

    private async Task AddPlannerNoOpAttentionIfNeededAsync(Guid taskId, Guid plannerSessionId, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task?.PipelineStage is not (TaskPipelineStage.Planning or TaskPipelineStage.Executing))
            return;

        var session = await db.PipelineSessions.AsNoTracking()
            .Where(s => s.Id == plannerSessionId && s.Role == PipelineRole.Planner)
            .Select(s => new { s.Id })
            .FirstOrDefaultAsync(ct);
        if (session is null)
            return;

        if (await PipelineSupport.HasOpenPlannerSessionAsync(db, taskId, ct))
            return;

        var openActors = await db.PipelineSessions.AnyAsync(s => s.TaskId == taskId
            && s.Role == PipelineRole.Actor
            && (s.Status == SessionStatus.Ready || s.Status == SessionStatus.Active
                || s.Status == SessionStatus.WaitingForUser), ct);
        var pending = await db.Subtasks.AnyAsync(s => s.TaskId == taskId && s.Status == SubtaskStatus.Pending, ct);
        if (openActors || pending)
            return;

        var unfinished = await db.Subtasks.AnyAsync(s => s.TaskId == taskId
            && (s.Status == SubtaskStatus.InProgress || s.Status == SubtaskStatus.WaitingForUser), ct);
        if (!unfinished)
            await RecordAttentionAsync(taskId,
                "Planner finished without creating more subtasks or starting Review. Human input is required; use Retry planner or Start review.", ct);
    }

    private static Task<int> ConsumePlannerCheckpointAsync(
        IBeaconDb db, Guid taskId, Guid subtaskId, CancellationToken ct)
        => db.Subtasks
            .Where(s => s.Id == subtaskId && s.TaskId == taskId && s.WakePlannerAfter)
            .ExecuteUpdateAsync(update => update
                .SetProperty(s => s.WakePlannerAfter, false)
                .SetProperty(s => s.UpdatedAt, DateTime.UtcNow), ct);


    private async Task RecordActorAttentionAsync(
        Guid taskId, Guid subtaskId, string content, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            return;

        const string key = "system/actor-status";
        var existing = await db.TaskWorkspaceSections
            .FirstOrDefaultAsync(section => section.TaskId == task.Id && section.Key == key, ct);
        var now = DateTime.UtcNow;
        if (existing is null)
        {
            db.TaskWorkspaceSections.Add(TaskWorkspaceSection.Create(
                task.Id, task.ProjectId, key, "Actor queue status",
                "Automatic Actor queue progress and reasons a human decision is needed.",
                "Notes", content, "Server", null, PipelineRole.Actor.ToString(),
                authorSubtaskId: subtaskId));
        }
        else
        {
            await db.TaskWorkspaceSections.Where(section => section.Id == existing.Id)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(section => section.Content, section => section.Content + "\n\n" + content)
                    .SetProperty(section => section.Revision, section => section.Revision + 1)
                    .SetProperty(section => section.UpdatedAt, now), ct);
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task RecordAttentionAsync(Guid taskId, string content, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            return;
        await RecordPlannerAttentionAsync(db, task, content, ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task RecordPlannerAttentionAsync(
        IBeaconDb db, TaskItem task, string content, CancellationToken ct)
    {
        const string key = "system/planner-status";
        var existing = await db.TaskWorkspaceSections
            .FirstOrDefaultAsync(section => section.TaskId == task.Id && section.Key == key, ct);
        var now = DateTime.UtcNow;
        if (existing is null)
        {
            db.TaskWorkspaceSections.Add(TaskWorkspaceSection.Create(
                task.Id, task.ProjectId, key, "Planner status",
                "Automatic planner progress and reasons a human decision is needed.",
                "Notes", content, "Server", null, PipelineRole.Planner.ToString()));
            return;
        }

        await db.TaskWorkspaceSections.Where(section => section.Id == existing.Id)
            .ExecuteUpdateAsync(update => update
                .SetProperty(section => section.Content, section => section.Content + "\n\n" + content)
                .SetProperty(section => section.Revision, section => section.Revision + 1)
                .SetProperty(section => section.UpdatedAt, now), ct);
    }

    private static ActorContext DispatcherActor(Guid projectId, Guid taskId) =>
        new(
            ActorType.Worker,
            UserId: null,
            IsAdmin: false,
            TokenId: null,
            DeviceId: null,
            ProjectId: projectId,
            OrgId: null,
            Capabilities: ApiTokenCapability.None,
            PipelineTaskId: taskId);

    private static int MaxPlannerWakeups()
    {
        var raw = Environment.GetEnvironmentVariable("BEACON_MAX_PLANNER_WAKEUPS");
        return int.TryParse(raw, out var value) && value >= 0 ? Math.Min(value, 100) : 8;
    }
}