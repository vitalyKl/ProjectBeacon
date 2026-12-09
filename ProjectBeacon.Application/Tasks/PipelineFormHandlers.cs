namespace ProjectBeacon.Application.Tasks;

using System.Text.Json;
using Application.Common;
using Application.Authorization;
using Application.Devices;
using Application.Persistence;
using Domain.Enums;
using Domain.Common;
using Microsoft.EntityFrameworkCore;

public sealed record ReplyPipelineFormRequest(
    Guid TaskId,
    Guid SessionId,
    string FormId,
    string AnswerJson);

public sealed record ReplyPipelineFormCommand(ReplyPipelineFormRequest Request, ActorContext Actor)
    : ICommand<Result<PipelineSessionDto>>;

/// <summary>
/// Answers an interactive form raised by a task pipeline agent. The session and form are
/// resolved from the task-scoped activity snapshot, while delivery goes through the device's
/// existing control-command lane.
/// </summary>
public sealed class ReplyPipelineFormHandler : ICommandHandler<ReplyPipelineFormCommand, Result<PipelineSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly EnqueueCommandHandler _enqueue;

    public ReplyPipelineFormHandler(IBeaconDbFactory dbFactory, EnqueueCommandHandler enqueue)
    {
        _dbFactory = dbFactory;
        _enqueue = enqueue;
    }

    public async Task<Result<PipelineSessionDto>> HandleAsync(
        ReplyPipelineFormCommand command,
        CancellationToken ct = default)
    {
        var request = command.Request;
        if (!command.Actor.IsHuman || command.Actor.UserId is not { } userId)
            return Result.Failure<PipelineSessionDto>("Forbidden.", ErrorKind.Forbidden);

        var formId = request.FormId?.Trim() ?? string.Empty;
        if (request.TaskId == Guid.Empty || request.SessionId == Guid.Empty || formId.Length == 0)
            return Result.Failure<PipelineSessionDto>("Task, session, and form identifiers are required.");

        JsonElement answer;
        try
        {
            using var answerDocument = JsonDocument.Parse(request.AnswerJson);
            if (answerDocument.RootElement.ValueKind != JsonValueKind.Object)
                return Result.Failure<PipelineSessionDto>("Answer must be a JSON object.");
            answer = answerDocument.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Result.Failure<PipelineSessionDto>("Answer must be a JSON object.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var session = await db.PipelineSessions
            .FirstOrDefaultAsync(s => s.Id == request.SessionId && s.TaskId == request.TaskId, ct);
        if (session is null)
            return Result.Failure<PipelineSessionDto>("Pipeline session not found.");
        if (session.Status != SessionStatus.WaitingForUser)
            return Result.Failure<PipelineSessionDto>("This pipeline session is not waiting for an answer.", ErrorKind.Conflict);

        var member = await db.ProjectMembers.IgnoreQueryFilters()
            .AnyAsync(m => m.ProjectId == session.ProjectId && m.UserId == userId, ct);
        if (!member)
            return Result.Failure<PipelineSessionDto>("Task not found.");

        PipelineActivityV1 activity;
        try
        {
            activity = PipelineActivityV1.Parse(session.ActivityJson);
        }
        catch (JsonException)
        {
            return Result.Failure<PipelineSessionDto>("Pipeline activity data is corrupted.");
        }

        var externalSessionId = activity.ExternalSessionId;
        if (string.IsNullOrWhiteSpace(externalSessionId)
            || !Guid.TryParse(activity.DeviceId, out var deviceId))
            return Result.Failure<PipelineSessionDto>("The workstation session is not available.");

        var form = activity.Forms.FirstOrDefault(item =>
            string.Equals(item.Id, formId, StringComparison.Ordinal));
        if (form is null)
            return Result.Failure<PipelineSessionDto>("Question not found.");
        if (form.Answer is not null)
            return Result.Failure<PipelineSessionDto>("Question already answered.", ErrorKind.Conflict);

        var device = await db.DaemonDevices.IgnoreQueryFilters()
            .FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == userId && d.RevokedAt == null, ct);
        if (device is null)
            return Result.Failure<PipelineSessionDto>("Workstation not found.");

        var queued = await _enqueue.HandleAsync(new EnqueueCommandCommand(new EnqueueCommandRequest(
            deviceId,
            userId,
            WorkstationCommandKind.ChatReplyForm,
            JsonSerializer.Serialize(new { externalSessionId, formId, answerJson = answer.GetRawText() }),
            session.ProjectId)), ct);
        if (!queued.Success)
            return Result.Failure<PipelineSessionDto>(queued.Error ?? "Could not deliver the answer to the workstation.");

        var updatedActivity = activity with
        {
            Forms = activity.Forms
                .Select(existing => string.Equals(existing.Id, formId, StringComparison.Ordinal)
                    ? existing with { Answer = answer }
                    : existing)
                .ToArray(),
            State = "running",
            Activity = "Answer sent; agent is continuing",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        session.UpdateActivity(updatedActivity.ToJson(), waitingForUser: false);
        await db.SaveChangesAsync(ct);
        return Result.Ok(PipelineMappers.ToDto(session));
    }
}

public sealed record WaitingPipelineTaskDto(Guid TaskId, string TaskTitle, Guid SessionId, DateTime? LaunchedAt);

public sealed record ListWaitingPipelineTasksRequest(Guid UserId);

public sealed record ListWaitingPipelineTasksCommand(
    ListWaitingPipelineTasksRequest Request,
    ActorContext Actor)
    : ICommand<Result<IReadOnlyList<WaitingPipelineTaskDto>>>;

/// <summary>Lists task pipeline sessions that currently need an answer from the signed-in user.</summary>
public sealed class ListWaitingPipelineTasksHandler
    : ICommandHandler<ListWaitingPipelineTasksCommand, Result<IReadOnlyList<WaitingPipelineTaskDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListWaitingPipelineTasksHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IReadOnlyList<WaitingPipelineTaskDto>>> HandleAsync(
        ListWaitingPipelineTasksCommand command,
        CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is not { } userId)
            return Result.Failure<IReadOnlyList<WaitingPipelineTaskDto>>("Forbidden.", ErrorKind.Forbidden);

        if (command.Request.UserId == Guid.Empty || command.Request.UserId != userId)
            return Result.Failure<IReadOnlyList<WaitingPipelineTaskDto>>("Forbidden.", ErrorKind.Forbidden);

        await using var db = _dbFactory.CreateDbContext();
        // Keep the ordinary Project query filter in this join. Pipeline/task/member rows
        // are read with explicit identifiers for this user's waiting list, but a soft-deleted
        // or lifecycle-hidden Project must never be surfaced through the ChatDock summary.
        // Task.PipelineDeviceId is the server-owned immutable workstation pin, so the exact
        // device-owner check can be applied in SQL without an additional unscoped device read.
        var candidates = await (
            from session in db.PipelineSessions.IgnoreQueryFilters()
            join member in db.ProjectMembers.IgnoreQueryFilters()
                on session.ProjectId equals member.ProjectId
            join task in db.Tasks.IgnoreQueryFilters()
                on session.TaskId equals task.Id
            join project in db.Projects
                on session.ProjectId equals project.Id
            join device in db.DaemonDevices
                on task.PipelineDeviceId equals (Guid?)device.Id
            where member.UserId == userId
                && device.UserId == userId
                && device.RevokedAt == null
                && session.Status == SessionStatus.WaitingForUser
            orderby session.LaunchedAt descending
            select new
            {
                Task = new WaitingPipelineTaskDto(task.Id, task.Title, session.Id, session.LaunchedAt),
                PinnedDeviceId = device.Id,
                session.ActivityJson
            })
            .Take(100)
            .ToListAsync(ct);

        // A WaitingForUser session is not necessarily actionable by every Project Member.
        // ReplyPipelineFormHandler requires direct Project membership plus ownership of the
        // exact, non-revoked task-pinned device. Keep the ChatDock badge aligned with that rule.
        var rows = new List<WaitingPipelineTaskDto>(20);
        foreach (var candidate in candidates)
        {
            if (!PipelineActivityV1.TryParse(candidate.ActivityJson, out var activity)
                || activity is null
                || string.IsNullOrWhiteSpace(activity.ExternalSessionId)
                || !Guid.TryParse(activity.DeviceId, out var activityDeviceId)
                || activityDeviceId != candidate.PinnedDeviceId
                || !activity.Forms.Any(form =>
                    !string.IsNullOrWhiteSpace(form.Id) && form.Answer is null))
                continue;

            rows.Add(candidate.Task);
            if (rows.Count == 20)
                break;
        }

        return Result.Ok((IReadOnlyList<WaitingPipelineTaskDto>)rows);
    }
}
