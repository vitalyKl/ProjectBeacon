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

}
