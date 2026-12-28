namespace ProjectBeacon.Application.Chat;

using Application.Agents;
using Application.Common;
using Application.Devices;
using Application.Identity;
using Domain.Entities.Chat;
using Domain.Entities.Devices;
using Domain.Entities.Projects;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Opens a chat on the current project's online device. Fails without a project folder, a client, or an OpenCode session id.
/// </summary>
public class CreateChatSessionHandler : ICommandHandler<CreateChatSessionCommand, Result<ChatSessionDto>>
{
    public const string ProjectFolderRequired = "Attach a project folder on the dashboard first.";
    public const string ClientRequired = "Start beacon client to chat.";
    public const string OwnedWorkstationRequired =
        "Attach a workstation that you own to this project before starting Chat. Chat uses the workstation owner's private provider connection.";

    private readonly IBeaconDbFactory _dbFactory;
    private readonly EnqueueCommandHandler _enqueue;
    private readonly GetCommandHandler _getCommand;

    public CreateChatSessionHandler(
        IBeaconDbFactory dbFactory,
        EnqueueCommandHandler enqueue,
        GetCommandHandler getCommand)
    {
        _dbFactory = dbFactory;
        _enqueue = enqueue;
        _getCommand = getCommand;
    }

    public async Task<Result<ChatSessionDto>> HandleAsync(CreateChatSessionCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        if (!db.FilterProjectId.HasValue || db.FilterProjectId == Guid.Empty)
            return Result.Failure<ChatSessionDto>("Project scope is not resolved.");
        var projectId = db.FilterProjectId.Value;
        if (command.Request.TaskId is { } requestedTaskId
            && !await db.Tasks.AnyAsync(task => task.Id == requestedTaskId && task.ProjectId == projectId, ct))
            return Result.Failure<ChatSessionDto>("Task not found in the current project.", ErrorKind.NotFound);

        var member = await db.ProjectMembers.IgnoreQueryFilters()
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == command.Request.UserId, ct);
        if (!member)
            return Result.Failure<ChatSessionDto>("Project not found.");

        // Interactive Chat uses the device owner's provider credentials. A project may
        // have runtimes attached by several members, but a member must never create a chat
        // session on another member's device. Select only a non-revoked runtime owned by
        // this caller, preferring the oldest attached online runtime for determinism.
        var ownedRuntimes = await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(runtime => runtime.ProjectId == projectId)
            .Join(
                db.DaemonDevices,
                runtime => runtime.DeviceId,
                device => device.Id,
                (runtime, device) => new { Runtime = runtime, Device = device })
            .Where(candidate => candidate.Device.UserId == command.Request.UserId
                && candidate.Device.RevokedAt == null)
            .OrderBy(candidate => candidate.Runtime.CreatedAt)
            .ToListAsync(ct);

        if (ownedRuntimes.Count == 0)
        {
            var projectHasRuntime = await db.ProjectRuntimes.IgnoreQueryFilters()
                .AnyAsync(runtime => runtime.ProjectId == projectId, ct);
            return Result.Failure<ChatSessionDto>(
                projectHasRuntime ? OwnedWorkstationRequired : ProjectFolderRequired);
        }

        var selected = ownedRuntimes.FirstOrDefault(candidate =>
            candidate.Device.IsOnline(DateTime.UtcNow));
        if (selected is null)
            return Result.Failure<ChatSessionDto>(ClientRequired);

        var runtime = selected.Runtime;
        var device = selected.Device;

        var resolved = await ProjectRuntimeResolver.ResolveAsync(db, projectId, device.Id, ct);
        if (!resolved.Success)
            return Result.Failure<ChatSessionDto>(resolved.Error ?? ProjectFolderRequired);

        var title = string.IsNullOrWhiteSpace(command.Request.Title) ? "Chat" : command.Request.Title.Trim();
        var queued = await _enqueue.HandleAsync(new EnqueueCommandCommand(new EnqueueCommandRequest(
            device.Id, command.Request.UserId, WorkstationCommandKind.ChatEnsureSession,
            JsonSerializer.Serialize(new { title }), projectId)), ct);
        if (!queued.Success || queued.Value is null)
            return Result.Failure<ChatSessionDto>(queued.Error ?? "Could not reach the device.");

        var finished = await WaitAsync(queued.Value.Id, command.Request.UserId, ct);
        if (finished is null || finished.Status != WorkstationCommandStatus.Succeeded || string.IsNullOrEmpty(finished.ResultJson))
            return Result.Failure<ChatSessionDto>(finished?.Error ?? "OpenCode did not create a session.");

        var externalId = ReadSessionId(finished.ResultJson);
        if (string.IsNullOrWhiteSpace(externalId))
            return Result.Failure<ChatSessionDto>("OpenCode session id missing.");

        // Use the LocalRoot resolved atomically with command enqueue, not the earlier display
        // read. AttachRuntime may have changed the path between the UI lookup and queue insertion.
        var queuedLocalRoot = queued.Value.LocalRoot;
        if (string.IsNullOrWhiteSpace(queuedLocalRoot))
            return Result.Failure<ChatSessionDto>(CommandSandbox.RuntimeRequired);

        // Persist only after the device created the session, so failed attempts leave no orphan row.
        var session = ChatSession.Create(projectId, device.Id, title, queuedLocalRoot, command.Request.TaskId);
        session.SetExternalSessionId(externalId);
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return Result.Ok(Map(session));
    }

    private async Task<WorkstationCommandDto?> WaitAsync(Guid commandId, Guid userId, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            var got = await _getCommand.HandleAsync(new GetCommandCommand(new GetCommandRequest(commandId, userId)), ct);
            if (!got.Success)
                return null;
            if (got.Value!.Status is WorkstationCommandStatus.Succeeded or WorkstationCommandStatus.Failed or WorkstationCommandStatus.Cancelled)
                return got.Value;
            await Task.Delay(500, ct);
        }
        return null;
    }

    private static string? ReadSessionId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("sessionId", out var id) ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ChatSessionDto Map(ChatSession session, string? projectName = null) =>
        new(session.Id, session.ProjectId, projectName, session.DeviceId, session.ExternalSessionId, session.Title,
            session.Status, session.CreatedAt, session.UpdatedAt,
            session.UsagePromptTokens, session.UsageCompletionTokens, session.UsageAssistantMessages, session.UsageTotalCost, session.UsageContextLimit, session.UsageGenerationSeconds, session.AgentMode,
            session.TaskId, session.SelectedModelBackendId);
}
/// <summary>
/// Restricts human Chat operations to sessions created on a workstation owned by the caller.
/// Project membership does not grant access to another member's private provider conversation.
/// </summary>
internal static class ChatSessionAccess
{
    public static IQueryable<ChatSession> ForUser(IBeaconDb db, Guid userId) =>
        db.ChatSessions
            .Where(session => session.ArchivedAt == null)
            .Join(
                db.DaemonDevices,
                session => session.DeviceId,
                device => device.Id,
                (session, device) => new { Session = session, device.UserId })
            .Where(candidate => candidate.UserId == userId)
            .Select(candidate => candidate.Session);

    public static Task<ChatSession?> FindForUserAsync(
        IBeaconDb db,
        Guid sessionId,
        Guid userId,
        CancellationToken ct) =>
        ForUser(db, userId).FirstOrDefaultAsync(session => session.Id == sessionId, ct);
}

/// <summary>
/// Lists the caller's chat sessions in the current project. Archived sessions are hidden.
/// </summary>
public class ListChatSessionsHandler : ICommandHandler<ListChatSessionsCommand, Result<IList<ChatSessionDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListChatSessionsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<ChatSessionDto>>> HandleAsync(ListChatSessionsCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var sessions = await ChatSessionAccess.ForUser(db, command.Request.UserId)
            .OrderByDescending(session => session.UpdatedAt ?? session.CreatedAt)
            .ToListAsync(ct);
        var name = sessions.Count > 0
            ? await db.Projects
                .Where(p => p.Id == sessions[0].ProjectId)
                .Select(p => p.Name)
                .FirstOrDefaultAsync(ct)
            : null;
        return Result.Ok((IList<ChatSessionDto>)sessions.Select(s => CreateChatSessionHandler.Map(s, name)).ToList());
    }
}
/// <summary>
/// Loads one chat session the user can see. Archived sessions are hidden.
/// </summary>
public class GetChatSessionHandler : ICommandHandler<GetChatSessionCommand, Result<ChatSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public GetChatSessionHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public virtual async Task<Result<ChatSessionDto>> HandleAsync(GetChatSessionCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var session = await ChatSessionAccess.FindForUserAsync(
            db, command.Request.SessionId, command.Request.UserId, ct);
        if (session is null)
            return Result.Failure<ChatSessionDto>("Chat session not found.");
        var name = await db.Projects
            .Where(p => p.Id == session.ProjectId)
            .Select(p => p.Name)
            .FirstOrDefaultAsync(ct);
        return Result.Ok(CreateChatSessionHandler.Map(session, name));
    }
}
/// <summary>
/// Lists parts of a chat session. Fails when the session is missing or archived.
/// </summary>
public class ListChatPartsHandler : ICommandHandler<ListChatPartsCommand, Result<IList<ChatPartDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListChatPartsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<ChatPartDto>>> HandleAsync(ListChatPartsCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var session = await ChatSessionAccess.FindForUserAsync(
            db, command.Request.SessionId, command.Request.UserId, ct);
        if (session is null)
            return Result.Failure<IList<ChatPartDto>>("Chat session not found.");
        var parts = await db.ChatParts
            .Where(p => p.SessionId == command.Request.SessionId)
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.Id)
            .ToListAsync(ct);
        return Result.Ok((IList<ChatPartDto>)parts.Select(MapPart).ToList());
    }

    internal static ChatPartDto MapPart(ChatPart p) =>
        new(p.Id, p.SessionId, p.Role, p.Kind, p.Body, p.ExternalId, p.SortOrder, p.CreatedAt,
            p.Tool, p.ToolStatus, p.ToolInput, p.ToolResult, p.DurationMs, p.Complete);
}
/// <summary>
/// Queues a prompt on the device. The message is required and the OpenCode session must already
/// exist. The user part, the streaming flag, and the command row commit in one transaction, so a
/// failed insert leaves neither the part nor the flag.
/// </summary>
public class SendChatPromptHandler : ICommandHandler<SendChatPromptCommand, Result<ChatSessionDto>>
{
    private const int MaxSortOrderAttempts = 5;

    private readonly IBeaconDbFactory _dbFactory;
    private readonly ChatEventSignal _events;

    public SendChatPromptHandler(IBeaconDbFactory dbFactory, ChatEventSignal events)
    {
        _dbFactory = dbFactory;
        _events = events;
    }

    public async Task<Result<ChatSessionDto>> HandleAsync(SendChatPromptCommand command, CancellationToken ct = default)
    {
        var text = command.Request.Text?.Trim() ?? "";
        if (text.Length == 0)
            return Result.Failure<ChatSessionDto>("Message is required.");

        for (var attempt = 0; attempt < MaxSortOrderAttempts; attempt++)
        {
            await using var db = _dbFactory.CreateDbContext();
            // The whole attempt sits inside the execution strategy: production Npgsql options
            // enable retrying, which does not support user-initiated transactions started
            // outside a strategy (the EnqueueCommandHandler pattern).
            var strategy = db.Database.CreateExecutionStrategy();
            Result<ChatSessionDto> outcome;
            try
            {
                outcome = await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    var session = await db.ChatSessions
                        .FirstOrDefaultAsync(s => s.Id == command.Request.SessionId && s.ArchivedAt == null, ct);
                    if (session is null)
                        return Result.Failure<ChatSessionDto>("Chat session not found.");
                    if (string.IsNullOrWhiteSpace(session.ExternalSessionId))
                        return Result.Failure<ChatSessionDto>("OpenCode session is not ready.");
                    var device = await db.DaemonDevices
                        .FirstOrDefaultAsync(d => d.Id == session.DeviceId, ct);
                    if (device is null || device.IsRevoked || device.UserId != command.Request.UserId)
                        return Result.Failure<ChatSessionDto>("Device not found.");
                    if (!device.IsOnline(DateTime.UtcNow))
                        return Result.Failure<ChatSessionDto>("Device is not connected.", ErrorKind.Conflict);
                    // SendChatPrompt inserts its own project command row instead of going
                    // through EnqueueCommandHandler. Take the shared project lock before
                    // authorizing membership so a concurrent removal either commits first
                    // (and is observed below) or waits until this prompt has committed.
                    if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, session.ProjectId, ct))
                        return Result.Failure<ChatSessionDto>("Project not found.", ErrorKind.NotFound);

                    var member = await db.ProjectMembers.IgnoreQueryFilters()
                        .AnyAsync(m => m.ProjectId == session.ProjectId && m.UserId == command.Request.UserId, ct);
                    if (!member)
                        return Result.Failure<ChatSessionDto>("Project not found.");

                    var resolved = await ProjectRuntimeResolver.ResolveAsync(db, session.ProjectId, session.DeviceId, ct);
                    if (!resolved.Success)
                        return Result.Failure<ChatSessionDto>(resolved.Error ?? CommandSandbox.RuntimeRequired);
                    if (!string.IsNullOrWhiteSpace(session.LocalRoot)
                        && !SameLocalRoot(session.LocalRoot, resolved.Value!.LocalRoot))
                        return Result.Failure<ChatSessionDto>(
                            "This chat session is bound to a different project directory. Create a new chat session to use the updated repository path.",
                            ErrorKind.Conflict);
                    if (command.Request.TaskId is { } requestedTaskId && requestedTaskId != session.TaskId)
                        return Result.Failure<ChatSessionDto>(
                            "This chat is not bound to the requested task. Open a task-bound chat explicitly.",
                            ErrorKind.Conflict);
                    if (session.TaskId is { } taskId
                        && !await db.Tasks.AnyAsync(t => t.Id == taskId && t.ProjectId == session.ProjectId, ct))
                        return Result.Failure<ChatSessionDto>("The task bound to this chat is no longer available.", ErrorKind.NotFound);
                    // TZ §9.3 order: explicit prompt choice (persisted when it resolves to a
                    // registry row), then the session's saved selection, then the user default.
                    // A dangling saved selection fails explicitly instead of falling back.
                    var selection = await ChatModelSelection.ResolveForSessionAsync(
                        db, command.Request.UserId, command.Request.Model, session.SelectedModelBackendId, ct);
                    if (!selection.Success)
                        return Result.Failure<ChatSessionDto>(selection.Error ?? "Model selection failed.", selection.Kind);
                    var model = selection.Value!.Model;
                    if (selection.Value.BackendId is Guid selectedBackendId)
                        session.SetSelectedModelBackend(selectedBackendId);
                    var contextLimit = await ChatModelSelection.ResolveContextLimitAsync(
                        db, command.Request.UserId, model, ct);
                    var payload = JsonSerializer.Serialize(new
                    {
                        chatSessionId = session.Id,
                        externalSessionId = session.ExternalSessionId,
                        projectId = session.ProjectId,
                        taskId = session.TaskId,
                        text,
                        model,
                        reasoningEffort = command.Request.ReasoningEffort,
                        contextLimit
                    });
                    var sanitized = CommandSandbox.SanitizeProjectPayload(payload, WorkstationCommandKind.ChatPrompt);
                    if (!sanitized.Success)
                        return Result.Failure<ChatSessionDto>(sanitized.Error ?? "Invalid payload.");
                    // The guarded status UPDATE, the part INSERT, and the command INSERT commit
                    // together, so a failed insert leaves neither the part nor the flag.
                    var streamed = await db.ChatSessions
                        .Where(s => s.Id == session.Id && s.ArchivedAt == null)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, ChatSessionStatus.Streaming)
                            .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);
                    if (streamed == 0)
                    {
                        await tx.RollbackAsync(ct);
                        return Result.Failure<ChatSessionDto>("Chat session changed while sending; retry.", ErrorKind.Conflict);
                    }
                    session.SetStreaming();
                    var next = await db.ChatParts
                        .Where(p => p.SessionId == session.Id)
                        .MaxAsync(p => (int?)p.SortOrder, ct) ?? -1;
                    db.ChatParts.Add(ChatPart.Create(session.Id, session.ProjectId, "user", "text", text, next + 1, complete: true));
                    db.WorkstationCommands.Add(WorkstationCommand.Create(
                        session.DeviceId, WorkstationCommandKind.ChatPrompt, sanitized.Value, session.ProjectId,
                        command.Request.UserId));
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    var fresh = await db.ChatSessions.AsNoTracking()
                        .FirstOrDefaultAsync(s => s.Id == session.Id, ct);
                    return Result.Ok(CreateChatSessionHandler.Map(fresh!));
                });
            }
            catch (DbUpdateException ex) when (ChatPartSql.IsUniqueViolation(ex))
            {
                // A rival claimed the same sort order; the next attempt recomputes it.
                continue;
            }
            catch (DbUpdateException)
            {
                return Result.Failure<ChatSessionDto>("Could not send the message; try again.");
            }
            if (!outcome.Success)
                return outcome;
            _events.Signal(command.Request.SessionId);
            return outcome;
        }
        return Result.Failure<ChatSessionDto>("Could not send the message; try again.");
    }

    private static bool SameLocalRoot(string left, string right)
    {
        var windowsPath = IsWindowsPath(left) || IsWindowsPath(right);
        var comparison = windowsPath || OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(left.Trim(), right.Trim(), comparison);
    }

    private static bool IsWindowsPath(string path) =>
        path.Length >= 3
        && char.IsAsciiLetter(path[0])
        && path[1] == ':'
        && path[2] is '\\' or '/';
}
/// <summary>
/// Marks the chat aborted and asks the device to stop the turn.
/// </summary>
public class AbortChatHandler : ICommandHandler<AbortChatCommand, Result<ChatSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly EnqueueCommandHandler _enqueue;
    private readonly ChatEventSignal _events;

    public AbortChatHandler(IBeaconDbFactory dbFactory, EnqueueCommandHandler enqueue, ChatEventSignal events)
    {
        _dbFactory = dbFactory;
        _enqueue = enqueue;
        _events = events;
    }

    public async Task<Result<ChatSessionDto>> HandleAsync(AbortChatCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        // ReplyChatForm uses the same distributed lock. Keep it until ChatAbort is queued
        // and the Aborted state is persisted, so the control queue cannot observe Abort
        // before a reply that already won the race.
        await using var interactionLock = await ChatSessionInteractionLock.AcquireAsync(
            _dbFactory, command.Request.SessionId, ct);
        var session = await ChatSessionAccess.FindForUserAsync(
            db, command.Request.SessionId, command.Request.UserId, ct);
        if (session is null)
            return Result.Failure<ChatSessionDto>("Chat session not found.");
        session.Abort();
        if (!string.IsNullOrWhiteSpace(session.ExternalSessionId))
        {
            var queued = await _enqueue.HandleAsync(new EnqueueCommandCommand(new EnqueueCommandRequest(
                session.DeviceId, command.Request.UserId, WorkstationCommandKind.ChatAbort,
                JsonSerializer.Serialize(new { externalSessionId = session.ExternalSessionId }), session.ProjectId)), ct);
            if (!queued.Success)
                return Result.Failure<ChatSessionDto>(queued.Error ?? "Could not reach the device.");
        }
        await db.SaveChangesAsync(ct);
        _events.Signal(session.Id);
        return Result.Ok(CreateChatSessionHandler.Map(session));
    }
}
/// <summary>
/// Switches a chat session's agent on its device (OpenCode 2.x agent switch).
/// </summary>
public class SwitchChatAgentHandler : ICommandHandler<SwitchChatAgentCommand, Result<ChatSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly EnqueueCommandHandler _enqueue;
    private readonly ChatEventSignal _events;

    public SwitchChatAgentHandler(IBeaconDbFactory dbFactory, EnqueueCommandHandler enqueue, ChatEventSignal events)
    {
        _dbFactory = dbFactory;
        _enqueue = enqueue;
        _events = events;
    }

    public async Task<Result<ChatSessionDto>> HandleAsync(SwitchChatAgentCommand command, CancellationToken ct = default)
    {
        var agent = command.Request.Agent?.Trim().ToLowerInvariant() ?? "";
        if (agent is not ("build" or "plan"))
            return Result.Failure<ChatSessionDto>("Agent must be 'build' or 'plan'.");
        await using var db = _dbFactory.CreateDbContext();
        var session = await ChatSessionAccess.FindForUserAsync(
            db, command.Request.SessionId, command.Request.UserId, ct);
        if (session is null)
            return Result.Failure<ChatSessionDto>("Chat session not found.");
        if (session.Status == ChatSessionStatus.Streaming)
            return Result.Failure<ChatSessionDto>("Wait for the current response to finish before switching agent mode.", ErrorKind.Conflict);
        if (string.IsNullOrWhiteSpace(session.ExternalSessionId))
            return Result.Failure<ChatSessionDto>("Chat session has no device session yet.");
        if (string.Equals(session.AgentMode, agent, StringComparison.Ordinal))
            return Result.Ok(CreateChatSessionHandler.Map(session));
        var queued = await _enqueue.HandleAsync(new EnqueueCommandCommand(new EnqueueCommandRequest(
            session.DeviceId, command.Request.UserId, WorkstationCommandKind.ChatSwitchAgent,
            JsonSerializer.Serialize(new { externalSessionId = session.ExternalSessionId, chatSessionId = session.Id, projectId = session.ProjectId, agent }), session.ProjectId)), ct);
        if (!queued.Success)
            return Result.Failure<ChatSessionDto>(queued.Error ?? "Could not reach the device.");
        session.SetAgentMode(agent);
        await db.SaveChangesAsync(ct);
        _events.Signal(session.Id);
        return Result.Ok(CreateChatSessionHandler.Map(session));
    }
}
/// <summary>
/// Answers a model question (form) in a chat session: records the answer on the
/// question part and forwards it to the device so the turn can continue.
/// </summary>
public class ReplyChatFormHandler : ICommandHandler<ReplyChatFormCommand, Result<ChatSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly EnqueueCommandHandler _enqueue;
    private readonly ChatEventSignal _events;

    public ReplyChatFormHandler(IBeaconDbFactory dbFactory, EnqueueCommandHandler enqueue, ChatEventSignal events)
    {
        _dbFactory = dbFactory;
        _enqueue = enqueue;
        _events = events;
    }

    public async Task<Result<ChatSessionDto>> HandleAsync(ReplyChatFormCommand command, CancellationToken ct = default)
    {
        var formId = command.Request.FormId?.Trim() ?? "";
        var answerJson = command.Request.AnswerJson?.Trim() ?? "";
        if (formId.Length == 0)
            return Result.Failure<ChatSessionDto>("Form id is required.");
        JsonNode? answer;
        try
        {
            answer = JsonNode.Parse(answerJson);
        }
        catch (JsonException)
        {
            return Result.Failure<ChatSessionDto>("Answer must be a JSON object.");
        }
        if (answer is not JsonObject)
            return Result.Failure<ChatSessionDto>("Answer must be a JSON object.");
        await using var db = _dbFactory.CreateDbContext();
        // The lock spans the unanswered-form check, one-shot claim and command enqueue.
        // Abort takes the same lock, making the winner's state and queue order consistent
        // across API instances rather than only within one process.
        await using var interactionLock = await ChatSessionInteractionLock.AcquireAsync(
            _dbFactory, command.Request.SessionId, ct);
        var session = await ChatSessionAccess.FindForUserAsync(
            db, command.Request.SessionId, command.Request.UserId, ct);
        if (session is null)
            return Result.Failure<ChatSessionDto>("Chat session not found.");
        var question = await db.ChatParts
            .FirstOrDefaultAsync(p => p.SessionId == session.Id && p.Kind == "question" && p.ExternalId == $"form:{formId}", ct);
        if (question is null)
            return Result.Failure<ChatSessionDto>("Question not found.");
        JsonNode? doc;
        try
        {
            doc = JsonNode.Parse(question.Body);
        }
        catch (JsonException)
        {
            return Result.Failure<ChatSessionDto>("Question part is corrupted.");
        }
        if (doc is not JsonObject body || body["answer"] is not null)
            return Result.Failure<ChatSessionDto>("Question already answered.");
        if (string.IsNullOrWhiteSpace(session.ExternalSessionId))
            return Result.Failure<ChatSessionDto>("Chat session has no device session yet.");
        if (session.Status != ChatSessionStatus.Streaming)
            return Result.Failure<ChatSessionDto>(
                "Chat session is no longer waiting for input.", ErrorKind.Conflict);

        // Claim this one-shot form with a compare-and-set update. Two requests can both
        // read the unanswered transcript part before either one writes it; matching the
        // original body in SQL ensures only one request can claim and enqueue the reply.
        var originalBody = question.Body;
        var originalComplete = question.Complete;
        body["answer"] = answer.DeepClone();
        var answeredBody = body.ToJsonString();
        var claimed = await db.ChatParts
            .Where(part => part.Id == question.Id && part.Body == originalBody
                && db.ChatSessions.Any(active =>
                    active.Id == session.Id && active.Status == ChatSessionStatus.Streaming))
            .ExecuteUpdateAsync(update => update
                .SetProperty(part => part.Body, answeredBody)
                .SetProperty(part => part.Complete, true), ct);
        if (claimed == 0)
        {
            var currentStatus = await db.ChatSessions.AsNoTracking()
                .Where(active => active.Id == session.Id)
                .Select(active => (ChatSessionStatus?)active.Status)
                .FirstOrDefaultAsync(ct);
            return currentStatus != ChatSessionStatus.Streaming
                ? Result.Failure<ChatSessionDto>(
                    "Chat session is no longer waiting for input.", ErrorKind.Conflict)
                : Result.Failure<ChatSessionDto>("Question already answered.", ErrorKind.Conflict);
        }

        Result<WorkstationCommandDto> queued;
        try
        {
            queued = await _enqueue.HandleAsync(new EnqueueCommandCommand(new EnqueueCommandRequest(
                session.DeviceId, command.Request.UserId, WorkstationCommandKind.ChatReplyForm,
                JsonSerializer.Serialize(new { externalSessionId = session.ExternalSessionId, formId, answerJson }), session.ProjectId)), ct);
        }
        catch
        {
            await RestoreUnqueuedAnswerAsync(db, question.Id, answeredBody, originalBody, originalComplete);
            throw;
        }

        if (!queued.Success)
        {
            await RestoreUnqueuedAnswerAsync(db, question.Id, answeredBody, originalBody, originalComplete);
            return Result.Failure<ChatSessionDto>(queued.Error ?? "Could not reach the device.");
        }

        _events.Signal(session.Id);
        return Result.Ok(CreateChatSessionHandler.Map(session));
    }

    private static async Task RestoreUnqueuedAnswerAsync(
        IBeaconDb db,
        Guid questionId,
        string answeredBody,
        string originalBody,
        bool originalComplete)
    {
        // A queue failure must leave the question answerable. Restore only if this handler
        // still owns the claimed body; never overwrite a later successful reply.
        await db.ChatParts
            .Where(part => part.Id == questionId && part.Body == answeredBody)
            .ExecuteUpdateAsync(update => update
                .SetProperty(part => part.Body, originalBody)
                .SetProperty(part => part.Complete, originalComplete),
                CancellationToken.None);
    }
}
/// <summary>
/// Renames a chat session.
/// </summary>
public class RenameChatSessionHandler : ICommandHandler<RenameChatSessionCommand, Result<ChatSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public RenameChatSessionHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<ChatSessionDto>> HandleAsync(RenameChatSessionCommand command, CancellationToken ct = default)
    {
        var title = command.Request.Title?.Trim() ?? "";
        if (title.Length == 0)
            return Result.Failure<ChatSessionDto>("Title is required.");
        if (title.Length > 200)
            return Result.Failure<ChatSessionDto>("Title is too long.");

        await using var db = _dbFactory.CreateDbContext();
        var session = await ChatSessionAccess.FindForUserAsync(
            db, command.Request.SessionId, command.Request.UserId, ct);
        if (session is null)
            return Result.Failure<ChatSessionDto>("Chat session not found.");
        session.SetTitle(title);
        await db.SaveChangesAsync(ct);
        var name = await db.Projects
            .Where(p => p.Id == session.ProjectId)
            .Select(p => p.Name)
            .FirstOrDefaultAsync(ct);
        return Result.Ok(CreateChatSessionHandler.Map(session, name));
    }
}
/// <summary>
/// Archives (soft-deletes) a chat session. A streaming session is aborted on the device first.
/// </summary>
public class ArchiveChatSessionHandler : ICommandHandler<ArchiveChatSessionCommand, Result<ChatSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly AbortChatHandler _abort;
    private readonly ChatEventSignal _events;

    public ArchiveChatSessionHandler(IBeaconDbFactory dbFactory, AbortChatHandler abort, ChatEventSignal events)
    {
        _dbFactory = dbFactory;
        _abort = abort;
        _events = events;
    }

    public async Task<Result<ChatSessionDto>> HandleAsync(ArchiveChatSessionCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var session = await ChatSessionAccess.FindForUserAsync(
            db, command.Request.SessionId, command.Request.UserId, ct);
        if (session is null)
            return Result.Failure<ChatSessionDto>("Chat session not found.");
        if (session.Status == ChatSessionStatus.Streaming)
        {
            var aborted = await _abort.HandleAsync(
                new AbortChatCommand(new AbortChatRequest(session.Id, command.Request.UserId)), ct);
            if (!aborted.Success)
                return Result.Failure<ChatSessionDto>(aborted.Error ?? "Could not reach the device.");
            // The abort handler committed in its own context; reload before archiving.
            await db.Entry(session).ReloadAsync(ct);
        }
        // Guarded UPDATE: an archive racing a send must not archive a streaming turn, and a
        // rival archive wins alone - zero affected rows is the conflict signal.
        var archived = await db.ChatSessions
            .Where(s => s.Id == session.Id && s.ArchivedAt == null && s.Status != ChatSessionStatus.Streaming)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, ChatSessionStatus.Idle)
                .SetProperty(x => x.ArchivedAt, DateTime.UtcNow)
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);
        if (archived == 0)
            return Result.Failure<ChatSessionDto>("Chat session changed while archiving; retry.", ErrorKind.Conflict);
        session.Archive();
        _events.Signal(session.Id);
        _events.Forget(session.Id);
        return Result.Ok(CreateChatSessionHandler.Map(session));
    }
}
/// <summary>
/// Device path that appends a chat part and marks the session streaming. The session must belong to that device and not be archived. A repeated external id returns the existing part.
/// </summary>
public class AppendChatPartHandler : ICommandHandler<AppendChatPartCommand, Result<ChatPartDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ChatEventSignal _events;

    private const int MaxSortOrderAttempts = 5;

    public AppendChatPartHandler(IBeaconDbFactory dbFactory, ChatEventSignal events)
    {
        _dbFactory = dbFactory;
        _events = events;
    }

    public async Task<Result<ChatPartDto>> HandleAsync(AppendChatPartCommand command, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxSortOrderAttempts; attempt++)
        {
            await using var db = _dbFactory.CreateDbContext();
            // The whole attempt sits inside the execution strategy with an explicit
            // transaction: the session row lock is held until commit, so rival appends
            // and sends serialize on it and every MAX sees all committed parts.
            var strategy = db.Database.CreateExecutionStrategy();
            Result<ChatPartDto> outcome;
            try
            {
                outcome = await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    var session = await db.ChatSessions.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(s => s.Id == command.Request.SessionId && s.ArchivedAt == null, ct);
                    if (session is null || session.DeviceId != command.Request.DeviceId)
                        return Result.Failure<ChatPartDto>("Chat session not found.");

                    // This device may be attached to several projects, but a project-bound
                    // caller/tenant must not use the device callback to write into a sibling
                    // project's chat. The unfiltered read above exists for the device-owned
                    // callback path; it does not override an already-resolved tenant ProjectId.
                    if (!db.FilterUnscoped
                        && db.FilterProjectId is { } scopedProjectId
                        && session.ProjectId != scopedProjectId)
                        return Result.Failure<ChatPartDto>("Chat session not found.");

                    // A late device callback must not mutate a project after it entered
                    // Trash or its owning Organization was suspended/closed. The active
                    // tenant lock serializes with delete/restore and other runtime mutations.
                    if (!await ProjectRuntimeMutationGate.TryLockActiveProjectAsync(db, session.ProjectId, ct))
                        return Result.Failure<ChatPartDto>("Chat session not found.");
                    ChatPart? existing = null;
                    if (!string.IsNullOrWhiteSpace(command.Request.ExternalId))
                    {
                        existing = await db.ChatParts.IgnoreQueryFilters()
                            .FirstOrDefaultAsync(p => p.SessionId == session.Id && p.ExternalId == command.Request.ExternalId, ct);
                        // A late streamed snapshot must not clobber a part the poller already finalized.
                        if (existing is not null && existing.Complete && !command.Request.Complete)
                            return Result.Ok(ListChatPartsHandler.MapPart(existing));

                        // Text and reasoning are append-only deltas. Requests can arrive out of order
                        // when a slow HTTP write races a later delta; never replace a longer persisted
                        // prefix with an older, shorter snapshot from that same stream part.
                        if (existing is not null
                            && !command.Request.Complete
                            && string.Equals(existing.Kind, command.Request.Kind, StringComparison.Ordinal)
                            && command.Request.Kind is "text" or "reasoning"
                            && existing.Body.Length > command.Request.Body.Length
                            && existing.Body.StartsWith(command.Request.Body, StringComparison.Ordinal))
                            return Result.Ok(ListChatPartsHandler.MapPart(existing));
                    }
                    var streamed = await db.ChatSessions
                        .Where(s => s.Id == session.Id && s.ArchivedAt == null)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, ChatSessionStatus.Streaming)
                            .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);
                    if (streamed == 0)
                        return Result.Failure<ChatPartDto>("Chat session not found.");
                    ChatPart part;
                    if (existing is not null)
                    {
                        existing.Update(command.Request.Kind, command.Request.Body,
                            command.Request.Tool, command.Request.ToolStatus, command.Request.ToolInput,
                            command.Request.ToolResult, command.Request.DurationMs, command.Request.Complete);
                        part = existing;
                    }
                    else
                    {
                        var next = await db.ChatParts.IgnoreQueryFilters()
                            .Where(p => p.SessionId == session.Id).MaxAsync(p => (int?)p.SortOrder, ct) ?? -1;
                        part = ChatPart.Create(session.Id, session.ProjectId, command.Request.Role, command.Request.Kind,
                            command.Request.Body, next + 1, command.Request.ExternalId,
                            command.Request.Tool, command.Request.ToolStatus, command.Request.ToolInput,
                            command.Request.ToolResult, command.Request.DurationMs, command.Request.Complete);
                        db.ChatParts.Add(part);
                    }
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return Result.Ok(ListChatPartsHandler.MapPart(part));
                });
            }
            catch (DbUpdateException ex) when (ChatPartSql.IsUniqueViolation(ex))
            {
                // A rival claimed the same sort order; the next attempt recomputes it.
                continue;
            }
            catch (DbUpdateException)
            {
                return Result.Failure<ChatPartDto>("Could not append the part; try again.");
            }
            if (!outcome.Success)
                return outcome;
            _events.Signal(command.Request.SessionId);
            return outcome;
        }
        return Result.Failure<ChatPartDto>("Could not append the part; try again.");
    }
}
/// <summary>
/// Device path that sets the chat back to idle.
/// </summary>
public class MarkChatIdleHandler : ICommandHandler<MarkChatIdleCommand, Result<ChatSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ChatEventSignal _events;

    public MarkChatIdleHandler(IBeaconDbFactory dbFactory, ChatEventSignal events)
    {
        _dbFactory = dbFactory;
        _events = events;
    }

    public async Task<Result<ChatSessionDto>> HandleAsync(MarkChatIdleCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var session = await db.ChatSessions.IgnoreQueryFilters()
                .FirstOrDefaultAsync(s => s.Id == command.Request.SessionId && s.ArchivedAt == null, ct);
            if (session is null || session.DeviceId != command.Request.DeviceId)
                return Result.Failure<ChatSessionDto>("Chat session not found.");
            if (!db.FilterUnscoped
                && db.FilterProjectId is { } scopedProjectId
                && session.ProjectId != scopedProjectId)
                return Result.Failure<ChatSessionDto>("Chat session not found.");
            // Hold the active-project row lock through commit. A late device callback must
            if (!await ProjectRuntimeMutationGate.TryLockActiveProjectAsync(db, session.ProjectId, ct))
                return Result.Failure<ChatSessionDto>("Chat session not found.");

            session.SetIdle();
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Result.Ok(CreateChatSessionHandler.Map(session));
        });
        if (result.Success)
            _events.Signal(command.Request.SessionId);
        return result;
    }
}
/// <summary>
/// Device path that records the session's token totals and context limit.
/// </summary>
public class ReportChatUsageHandler : ICommandHandler<ReportChatUsageCommand, Result<ChatSessionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ChatEventSignal _events;

    public ReportChatUsageHandler(IBeaconDbFactory dbFactory, ChatEventSignal events)
    {
        _dbFactory = dbFactory;
        _events = events;
    }

    public async Task<Result<ChatSessionDto>> HandleAsync(ReportChatUsageCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var session = await db.ChatSessions.IgnoreQueryFilters()
                .FirstOrDefaultAsync(s => s.Id == command.Request.SessionId && s.ArchivedAt == null, ct);
            if (session is null || session.DeviceId != command.Request.DeviceId)
                return Result.Failure<ChatSessionDto>("Chat session not found.");
            if (!db.FilterUnscoped
                && db.FilterProjectId is { } scopedProjectId
                && session.ProjectId != scopedProjectId)
                return Result.Failure<ChatSessionDto>("Chat session not found.");
            if (!await ProjectRuntimeMutationGate.TryLockActiveProjectAsync(db, session.ProjectId, ct))
                return Result.Failure<ChatSessionDto>("Chat session not found.");

            session.SetUsage(command.Request.PromptTokens, command.Request.CompletionTokens,
                command.Request.AssistantMessages, command.Request.TotalCost, command.Request.ContextLimit, command.Request.GenerationSeconds);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Result.Ok(CreateChatSessionHandler.Map(session));
        });
        if (result.Success)
            _events.Signal(command.Request.SessionId);
        return result;
    }
}
