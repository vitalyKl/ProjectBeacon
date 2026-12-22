namespace ProjectBeacon.Application.Tasks;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Domain.Entities.Agents;
using Domain.Entities.Devices;
using Domain.Entities.Evals;
using Domain.Common;
using Application.Common;
using Application.Devices;
using Domain.Entities.Tasks;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;

internal static partial class PipelineSupport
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

}
