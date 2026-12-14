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
    private readonly IAuthorizationService _authorization;

    public ReplyPipelineFormHandler(
        IBeaconDbFactory dbFactory,
        EnqueueCommandHandler enqueue,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _enqueue = enqueue;
        _authorization = authorization ?? new AuthorizationService();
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
        var sessionProjectId = await db.PipelineSessions.AsNoTracking()
            .Where(s => s.Id == request.SessionId && s.TaskId == request.TaskId)
            .Select(s => (Guid?)s.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (sessionProjectId is not { } projectId)
            return Result.Failure<PipelineSessionDto>("Pipeline session not found.", ErrorKind.NotFound);

        var access = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Pipeline, AuthAction.Execute,
            projectId: projectId, ct: ct);
        if (!access.Success)
            return Result.Failure<PipelineSessionDto>("Pipeline session not found.", ErrorKind.NotFound);

        var session = await db.PipelineSessions
            .FirstOrDefaultAsync(s => s.Id == request.SessionId && s.TaskId == request.TaskId, ct);
        if (session is null)
            return Result.Failure<PipelineSessionDto>("Pipeline session not found.", ErrorKind.NotFound);
        if (session.Status != SessionStatus.WaitingForUser)
            return Result.Failure<PipelineSessionDto>("This pipeline session is not waiting for an answer.", ErrorKind.Conflict);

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
    private readonly IAuthorizationService _authorization;

    public ListWaitingPipelineTasksHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<IReadOnlyList<WaitingPipelineTaskDto>>> HandleAsync(
        ListWaitingPipelineTasksCommand command,
        CancellationToken ct = default)
    {
        if (!command.Actor.IsHuman || command.Actor.UserId is not { } userId)
            return Result.Failure<IReadOnlyList<WaitingPipelineTaskDto>>("Forbidden.", ErrorKind.Forbidden);

        if (command.Request.UserId == Guid.Empty || command.Request.UserId != userId)
            return Result.Failure<IReadOnlyList<WaitingPipelineTaskDto>>("Forbidden.", ErrorKind.Forbidden);

        await using var db = _dbFactory.CreateDbContext();
        // Project membership alone is not enough to answer a Pipeline form. ReplyPipelineFormHandler
        // requires the responder to own the non-revoked workstation pinned in the activity snapshot,
        // and EnqueueCommandHandler additionally requires that exact device to remain attached to
        // this project. Resolve those bindings first, then stream ordered sessions until the 20-item
        // result is full; do not materialize every WaitingForUser activity in memory.
        var runtimeBindings = await (
            from runtime in db.ProjectRuntimes.IgnoreQueryFilters().AsNoTracking()
            join device in db.DaemonDevices.IgnoreQueryFilters().AsNoTracking()
                on runtime.DeviceId equals device.Id
            where device.UserId == userId
                && device.RevokedAt == null
            select new { runtime.ProjectId, runtime.DeviceId })
            .Distinct()
            .ToListAsync(ct);
        if (runtimeBindings.Count == 0)
            return Result.Ok((IReadOnlyList<WaitingPipelineTaskDto>)Array.Empty<WaitingPipelineTaskDto>());

        // The user must have effective Pipeline/Execute access in each project. This
        // includes inherited Org Owner/Admin access without granting Org Members access.
        var accessibleProjectIds = new HashSet<Guid>();
        foreach (var projectId in runtimeBindings.Select(binding => binding.ProjectId).Distinct())
        {
            var access = await _authorization.CanAsync(
                db, command.Actor, ResourceType.Pipeline, AuthAction.Execute,
                projectId: projectId, ct: ct);
            if (access.Success)
                accessibleProjectIds.Add(projectId);
        }

        if (accessibleProjectIds.Count == 0)
            return Result.Ok((IReadOnlyList<WaitingPipelineTaskDto>)Array.Empty<WaitingPipelineTaskDto>());

        var eligible = runtimeBindings
            .Where(binding => accessibleProjectIds.Contains(binding.ProjectId))
            .Select(binding => (binding.ProjectId, binding.DeviceId))
            .ToHashSet();
        if (eligible.Count == 0)
            return Result.Ok((IReadOnlyList<WaitingPipelineTaskDto>)Array.Empty<WaitingPipelineTaskDto>());
        var projectIds = eligible.Select(binding => binding.ProjectId).Distinct().ToArray();
        var candidates =
            from session in db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
            join project in db.Projects.IgnoreQueryFilters().AsNoTracking()
                on session.ProjectId equals project.Id
            join task in db.Tasks.IgnoreQueryFilters().AsNoTracking()
                on new { session.ProjectId, session.TaskId } equals new { task.ProjectId, TaskId = task.Id }
            where projectIds.Contains(session.ProjectId)
                && project.DeletedAtUtc == null
                && session.Status == SessionStatus.WaitingForUser
            orderby session.LaunchedAt descending, session.Id
            select new
            {
                session.ProjectId,
                session.TaskId,
                task.Title,
                session.Id,
                session.LaunchedAt,
                session.ActivityJson
            };

        var rows = new List<WaitingPipelineTaskDto>(20);
        await foreach (var candidate in candidates.AsAsyncEnumerable().WithCancellation(ct))
        {
            var deviceId = TryGetUnansweredFormDeviceId(candidate.ActivityJson);
            if (deviceId is null || !eligible.Contains((candidate.ProjectId, deviceId.Value)))
                continue;

            rows.Add(new WaitingPipelineTaskDto(
                candidate.TaskId, candidate.Title, candidate.Id, candidate.LaunchedAt));
            if (rows.Count == 20)
                break;
        }

        return Result.Ok((IReadOnlyList<WaitingPipelineTaskDto>)rows.ToArray());
    }

    private static Guid? TryGetUnansweredFormDeviceId(string? activityJson)
    {
        if (!Domain.Common.PipelineActivityV1.TryParse(activityJson, out var activity)
            || activity is null
            || string.IsNullOrWhiteSpace(activity.ExternalSessionId)
            || !Guid.TryParse(activity.DeviceId, out var deviceId)
            || !activity.Forms.Any(form => !string.IsNullOrWhiteSpace(form.Id) && form.Answer is null))
            return null;

        return deviceId;
    }

}