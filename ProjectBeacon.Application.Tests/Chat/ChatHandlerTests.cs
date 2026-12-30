namespace ProjectBeacon.Application.Tests;

using Application.Persistence;
using Application.Common;
using Application.Chat;
using Application.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Devices;
using Domain.Entities.Chat;
using Domain.Entities.Agents;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

public sealed class ChatHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public ChatHandlerTests()
    {
        (_connection, _db, var unscoped) = HandlerSqlite.Open();
        unscoped.Dispose();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task AppendPart_AndList_RoundTrip()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var appended = await new AppendChatPartHandler(factory, new ChatEventSignal()).HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "text", "hello", "p1")), TestContext.Current.CancellationToken);
        Assert.True(appended.Success, appended.Error);

        var dup = await new AppendChatPartHandler(factory, new ChatEventSignal()).HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "text", "hello", "p1")), TestContext.Current.CancellationToken);
        Assert.Equal(appended.Value!.Id, dup.Value!.Id);

        var listed = await new ListChatPartsHandler(factory).HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(sessionId, userId)), TestContext.Current.CancellationToken);
        Assert.Single(listed.Value!);
        Assert.Equal("hello", listed.Value![0].Body);
    }

    [Fact]
    public async Task MarkIdle_FromDevice()
    {
        var (projectId, _, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        await using var db = factory.CreateDbContext();
        var row = await db.ChatSessions.FirstAsync(s => s.Id == sessionId, TestContext.Current.CancellationToken);
        row.SetStreaming();
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var idle = await new MarkChatIdleHandler(factory, new ChatEventSignal()).HandleAsync(
            new MarkChatIdleCommand(new MarkChatIdleRequest(sessionId, deviceId)), TestContext.Current.CancellationToken);
        Assert.True(idle.Success, idle.Error);
        Assert.Equal(ChatSessionStatus.Idle, idle.Value!.Status);
    }

    [Fact]
    public async Task AppendToolPart_RoundTrip_AndCapsFields()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;

        var appended = await new AppendChatPartHandler(factory, new ChatEventSignal()).HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "tool",
                "", "p2", new string('t', 50), "completed", "{\"query\":1}", "found 3", -5)), ct);
        Assert.True(appended.Success, appended.Error);
        Assert.Equal(new string('t', 40), appended.Value!.Tool);
        Assert.Equal("completed", appended.Value!.ToolStatus);
        Assert.Equal("{\"query\":1}", appended.Value!.ToolInput);
        Assert.Equal("found 3", appended.Value!.ToolResult);
        Assert.Null(appended.Value!.DurationMs);

        var listed = await new ListChatPartsHandler(factory).HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(sessionId, userId)), ct);
        Assert.True(listed.Success, listed.Error);
        Assert.Equal(new string('t', 40), listed.Value![0].Tool);
        Assert.Equal("found 3", listed.Value![0].ToolResult);
        Assert.Equal(0, listed.Value![0].SortOrder);
    }

    [Fact]
    public async Task RenameChatSession_RenamesAndReturnsProjectName()
    {
        var (projectId, userId, orgId, _, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, orgId, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;

        var renamed = await new RenameChatSessionHandler(factory).HandleAsync(
            new RenameChatSessionCommand(new RenameChatSessionRequest(sessionId, userId, "  Renamed Chat  ")), ct);
        Assert.True(renamed.Success, renamed.Error);
        Assert.Equal("Renamed Chat", renamed.Value!.Title);
        Assert.Equal("P", renamed.Value!.ProjectName);

        var blank = await new RenameChatSessionHandler(factory).HandleAsync(
            new RenameChatSessionCommand(new RenameChatSessionRequest(sessionId, userId, "   ")), ct);
        Assert.False(blank.Success);
        Assert.Equal("Title is required.", blank.Error);
    }

    [Fact]
    public async Task ListChatSessions_IncludesProjectName()
    {
        var (projectId, userId, orgId, _, _) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, orgId, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var listed = await new ListChatSessionsHandler(factory).HandleAsync(
            new ListChatSessionsCommand(new ListChatSessionsRequest(userId)), TestContext.Current.CancellationToken);
        Assert.True(listed.Success, listed.Error);
        Assert.Single(listed.Value!);
        Assert.Equal("P", listed.Value![0].ProjectName);
    }

    [Fact]
    public async Task ChatSessions_AreIsolatedToTheOwningWorkstationUser()
    {
        var (projectId, ownerId, _, ownerDeviceId, ownerSessionId) = await SeedSessionAsync();
        Guid otherUserId;
        Guid otherSessionId;
        Guid otherArchiveSessionId;
        using (TenantScope.EnterUnscoped())
        {
            var otherUser = User.Create(
                "other-chat-member",
                $"other-chat-member-{Guid.NewGuid():N}@beacon.local",
                "hash");
            _db.Users.Add(otherUser);
            _db.ProjectMembers.Add(ProjectMember.Create(projectId, otherUser.Id, MemberRole.Member));
            var otherDevice = DaemonDevice.Create(
                "other-member-workstation",
                otherUser.Id,
                "fp-" + Guid.NewGuid().ToString("N"),
                "hash-" + Guid.NewGuid().ToString("N"),
                "bcd_" + Guid.NewGuid().ToString("N"));
            _db.DaemonDevices.Add(otherDevice);

            var privateSession = ChatSession.Create(projectId, otherDevice.Id, "Private conversation", @"/workspace/private");
            privateSession.SetExternalSessionId("oc_private");
            privateSession.SetStreaming();
            var privateArchiveSession = ChatSession.Create(projectId, otherDevice.Id, "Private archive", @"/workspace/private");
            _db.ChatSessions.AddRange(privateSession, privateArchiveSession);
            _db.ChatParts.Add(ChatPart.Create(
                privateSession.Id, projectId, "assistant", "text", "private transcript", 0));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            otherUserId = otherUser.Id;
            otherSessionId = privateSession.Id;
            otherArchiveSessionId = privateArchiveSession.Id;
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;

        var ownerSessions = await new ListChatSessionsHandler(factory).HandleAsync(
            new ListChatSessionsCommand(new ListChatSessionsRequest(ownerId)), ct);
        var otherSessions = await new ListChatSessionsHandler(factory).HandleAsync(
            new ListChatSessionsCommand(new ListChatSessionsRequest(otherUserId)), ct);
        Assert.True(ownerSessions.Success, ownerSessions.Error);
        Assert.True(otherSessions.Success, otherSessions.Error);
        Assert.Equal(ownerSessionId, Assert.Single(ownerSessions.Value!).Id);
        Assert.Equal(2, otherSessions.Value!.Count);
        Assert.DoesNotContain(otherSessions.Value, session => session.Id == ownerSessionId);

        var get = await new GetChatSessionHandler(factory).HandleAsync(
            new GetChatSessionCommand(new GetChatSessionRequest(otherSessionId, ownerId)), ct);
        Assert.False(get.Success);
        Assert.Equal("Chat session not found.", get.Error);

        var parts = await new ListChatPartsHandler(factory).HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(otherSessionId, ownerId)), ct);
        Assert.False(parts.Success);
        Assert.Equal("Chat session not found.", parts.Error);

        var renamed = await new RenameChatSessionHandler(factory).HandleAsync(
            new RenameChatSessionCommand(new RenameChatSessionRequest(otherSessionId, ownerId, "Stolen title")), ct);
        Assert.False(renamed.Success);
        Assert.Equal("Chat session not found.", renamed.Error);

        var aborted = await new AbortChatHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal())
            .HandleAsync(new AbortChatCommand(new AbortChatRequest(otherSessionId, ownerId)), ct);
        Assert.False(aborted.Success);
        Assert.Equal("Chat session not found.", aborted.Error);

        var switched = await new SwitchChatAgentHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal())
            .HandleAsync(new SwitchChatAgentCommand(new SwitchChatAgentRequest(otherSessionId, ownerId, "plan")), ct);
        Assert.False(switched.Success);
        Assert.Equal("Chat session not found.", switched.Error);

        var replied = await new ReplyChatFormHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal())
            .HandleAsync(new ReplyChatFormCommand(new ReplyChatFormRequest(
                otherSessionId, ownerId, "f1", """{"choice":"yes"}""")), ct);
        Assert.False(replied.Success);
        Assert.Equal("Chat session not found.", replied.Error);

        var archived = await new ArchiveChatSessionHandler(
                factory,
                new AbortChatHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal()),
                new ChatEventSignal())
            .HandleAsync(new ArchiveChatSessionCommand(new ArchiveChatSessionRequest(
                otherArchiveSessionId, ownerId)), ct);
        Assert.False(archived.Success);
        Assert.Equal("Chat session not found.", archived.Error);

        await using var verify = factory.CreateDbContext();
        var preserved = await verify.ChatSessions.AsNoTracking()
            .Where(session => session.Id == otherSessionId || session.Id == otherArchiveSessionId)
            .ToListAsync(ct);
        Assert.Equal(2, preserved.Count);
        Assert.Equal("Private conversation", preserved.Single(session => session.Id == otherSessionId).Title);
        Assert.Equal(ChatSessionStatus.Streaming, preserved.Single(session => session.Id == otherSessionId).Status);
        Assert.Null(preserved.Single(session => session.Id == otherArchiveSessionId).ArchivedAt);
        Assert.Equal("private transcript", (await verify.ChatParts.AsNoTracking()
            .SingleAsync(part => part.SessionId == otherSessionId, ct)).Body);
        Assert.Empty(await verify.WorkstationCommands.ToListAsync(ct));
    }

    [Fact]
    public async Task ArchiveChatSession_HidesFromLists()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        var archive = new ArchiveChatSessionHandler(factory, new AbortChatHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal()), new ChatEventSignal());

        var archived = await archive.HandleAsync(
            new ArchiveChatSessionCommand(new ArchiveChatSessionRequest(sessionId, userId)), ct);
        Assert.True(archived.Success, archived.Error);
        Assert.Equal(ChatSessionStatus.Idle, archived.Value!.Status);

        var listed = await new ListChatSessionsHandler(factory).HandleAsync(
            new ListChatSessionsCommand(new ListChatSessionsRequest(userId)), ct);
        Assert.Empty(listed.Value!);

        var got = await new GetChatSessionHandler(factory).HandleAsync(
            new GetChatSessionCommand(new GetChatSessionRequest(sessionId, userId)), ct);
        Assert.False(got.Success);
        Assert.Equal("Chat session not found.", got.Error);

        var parts = await new ListChatPartsHandler(factory).HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(sessionId, userId)), ct);
        Assert.False(parts.Success);
        Assert.Equal("Chat session not found.", parts.Error);
    }

    [Fact]
    public async Task ArchiveChatSession_AbortsStreamingFirst_AndBlocksWhenDeviceOffline()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        await using var db = factory.CreateDbContext();
        var row = await db.ChatSessions.FirstAsync(s => s.Id == sessionId, ct);
        row.SetStreaming();
        await db.SaveChangesAsync(ct);

        var archive = new ArchiveChatSessionHandler(factory, new AbortChatHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal()), new ChatEventSignal());
        var blocked = await archive.HandleAsync(
            new ArchiveChatSessionCommand(new ArchiveChatSessionRequest(sessionId, userId)), ct);
        Assert.False(blocked.Success);
        Assert.Equal("Device is not connected.", blocked.Error);

        var listed = await new ListChatSessionsHandler(factory).HandleAsync(
            new ListChatSessionsCommand(new ListChatSessionsRequest(userId)), ct);
        Assert.Single(listed.Value!);
    }
    [Fact]
    public async Task SwitchChatAgent_EnqueuesCommandWithPayload()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSendableAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var switched = await new SwitchChatAgentHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal())
            .HandleAsync(new SwitchChatAgentCommand(new SwitchChatAgentRequest(sessionId, userId, "  plan ")), ct);
        Assert.True(switched.Success, switched.Error);

        await using var check = factory.CreateDbContext();
        var command = await check.WorkstationCommands
            .Where(c => c.ProjectId == projectId && c.Kind == WorkstationCommandKind.ChatSwitchAgent).SingleAsync(ct);
        using var payload = JsonDocument.Parse(command.PayloadJson);
        Assert.Equal("oc_test", payload.RootElement.GetProperty("externalSessionId").GetString());
        Assert.Equal(sessionId, payload.RootElement.GetProperty("chatSessionId").GetGuid());
        Assert.Equal(projectId, payload.RootElement.GetProperty("projectId").GetGuid());
        Assert.Equal("plan", payload.RootElement.GetProperty("agent").GetString());
        Assert.Equal("plan", switched.Value!.AgentMode);
        var stored = await check.ChatSessions.SingleAsync(session => session.Id == sessionId, ct);
        Assert.Equal("plan", stored.AgentMode);
    }

    [Fact]
    public async Task SwitchChatAgent_RejectsEmptyAgentAndUnknownSession()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var handler = new SwitchChatAgentHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal());

        var blank = await handler.HandleAsync(
            new SwitchChatAgentCommand(new SwitchChatAgentRequest(sessionId, userId, "   ")), ct);
        Assert.False(blank.Success);
        Assert.Equal("Agent must be 'build' or 'plan'.", blank.Error);

        var unknown = await handler.HandleAsync(
            new SwitchChatAgentCommand(new SwitchChatAgentRequest(Guid.NewGuid(), userId, "plan")), ct);
        Assert.False(unknown.Success);
        Assert.Equal("Chat session not found.", unknown.Error);
    }

    [Fact]
    public async Task SwitchChatAgent_RejectsWhilePromptIsStreaming()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSendableAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);
        await using (var db = factory.CreateDbContext())
        {
            var session = await db.ChatSessions.SingleAsync(item => item.Id == sessionId, ct);
            session.SetStreaming();
            await db.SaveChangesAsync(ct);
        }

        var handler = new SwitchChatAgentHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal());
        var switched = await handler.HandleAsync(
            new SwitchChatAgentCommand(new SwitchChatAgentRequest(sessionId, userId, "plan")), ct);

        Assert.False(switched.Success);
        Assert.Equal("Wait for the current response to finish before switching agent mode.", switched.Error);
        await using var check = factory.CreateDbContext();
        Assert.Empty(await check.WorkstationCommands
            .Where(command => command.ProjectId == projectId && command.Kind == WorkstationCommandKind.ChatSwitchAgent)
            .ToListAsync(ct));
    }

    [Fact]
    public async Task ChatSessionInteractionLock_SerializesConcurrentOperationsForTheSameSession()
    {
        var (_, _, _, _, sessionId) = await SeedSessionAsync();
        var factory = HandlerSqlite.Factory(_connection);
        var ct = TestContext.Current.CancellationToken;
        var firstLock = await ChatSessionInteractionLock.AcquireAsync(factory, sessionId, ct);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAcquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTask = Task.Run(async () =>
        {
            secondStarted.TrySetResult(true);
            await using var secondLock = await ChatSessionInteractionLock.AcquireAsync(factory, sessionId, ct);
            secondAcquired.TrySetResult(true);
        }, ct);

        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        Assert.False(secondAcquired.Task.IsCompleted);

        await firstLock.DisposeAsync();
        await secondAcquired.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await secondTask;
    }

    [Fact]
    public async Task ReplyChatForm_RecordsAnswerAndEnqueues()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSendableAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var questionBody = JsonSerializer.Serialize(new
        {
            id = "f1",
            title = "Pick",
            metadata = "{}",
            fields = new object[] { new { key = "choice", type = "string" } }
        });
        var question = await new AppendChatPartHandler(factory, new ChatEventSignal()).HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "question",
                questionBody, "form:f1", Complete: true)), ct);
        Assert.True(question.Success, question.Error);

        await using (var stateDb = factory.CreateDbContext())
        {
            var activeSession = await stateDb.ChatSessions.SingleAsync(item => item.Id == sessionId, ct);
            activeSession.SetStreaming();
            await stateDb.SaveChangesAsync(ct);
        }

        var answer = JsonSerializer.Serialize(new { choice = "b" });
        var handler = new ReplyChatFormHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal());
        var replied = await handler.HandleAsync(
            new ReplyChatFormCommand(new ReplyChatFormRequest(sessionId, userId, "f1", answer)), ct);
        Assert.True(replied.Success, replied.Error);

        await using var check = factory.CreateDbContext();
        var part = await check.ChatParts.SingleAsync(pp => pp.Id == question.Value!.Id, ct);
        using var body = JsonDocument.Parse(part.Body);
        Assert.Equal("b", body.RootElement.GetProperty("answer").GetProperty("choice").GetString());

        var command = await check.WorkstationCommands
            .Where(c => c.ProjectId == projectId && c.Kind == WorkstationCommandKind.ChatReplyForm).SingleAsync(ct);
        using var payload = JsonDocument.Parse(command.PayloadJson);
        Assert.Equal("oc_test", payload.RootElement.GetProperty("externalSessionId").GetString());
        Assert.Equal("f1", payload.RootElement.GetProperty("formId").GetString());
        Assert.Equal(answer, payload.RootElement.GetProperty("answerJson").GetString());

        var again = await handler.HandleAsync(
            new ReplyChatFormCommand(new ReplyChatFormRequest(sessionId, userId, "f1",
                JsonSerializer.Serialize(new { choice = "a" }))), ct);
        Assert.False(again.Success);
        Assert.Equal("Question already answered.", again.Error);

        var aborted = await new AbortChatHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal())
            .HandleAsync(new AbortChatCommand(new AbortChatRequest(sessionId, userId)), ct);
        Assert.True(aborted.Success, aborted.Error);

        var queuedKinds = await check.WorkstationCommands
            .Where(item => item.ProjectId == projectId)
            .OrderBy(item => item.CreatedAt)
            .Select(item => item.Kind)
            .ToListAsync(ct);
        Assert.Equal(
            new[] { WorkstationCommandKind.ChatReplyForm, WorkstationCommandKind.ChatAbort },
            queuedKinds);
    }

    [Fact]
    public async Task AbortBeforeFormReply_RejectsLateAnswerAndOnlyQueuesAbort()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSendableAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var questionBody = JsonSerializer.Serialize(new
        {
            id = "f-abort-race",
            title = "Choose",
            fields = new[] { new { key = "choice", type = "string" } }
        });
        var question = await new AppendChatPartHandler(factory, new ChatEventSignal()).HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(
                sessionId, deviceId, "assistant", "question", questionBody, "form:f-abort-race", Complete: true)), ct);
        Assert.True(question.Success, question.Error);

        await using (var stateDb = factory.CreateDbContext())
        {
            var activeSession = await stateDb.ChatSessions.SingleAsync(item => item.Id == sessionId, ct);
            activeSession.SetStreaming();
            await stateDb.SaveChangesAsync(ct);
        }

        var enqueue = new EnqueueCommandHandler(factory);
        var aborted = await new AbortChatHandler(factory, enqueue, new ChatEventSignal())
            .HandleAsync(new AbortChatCommand(new AbortChatRequest(sessionId, userId)), ct);
        Assert.True(aborted.Success, aborted.Error);

        var lateReply = await new ReplyChatFormHandler(factory, enqueue, new ChatEventSignal())
            .HandleAsync(new ReplyChatFormCommand(new ReplyChatFormRequest(
                sessionId, userId, "f-abort-race", JsonSerializer.Serialize(new { choice = "continue" }))), ct);
        Assert.False(lateReply.Success);
        Assert.Equal(ErrorKind.Conflict, lateReply.Kind);
        Assert.Contains("no longer waiting for input", lateReply.Error, StringComparison.OrdinalIgnoreCase);

        await using var check = factory.CreateDbContext();
        var persisted = await check.ChatParts.SingleAsync(part => part.Id == question.Value!.Id, ct);
        using var body = JsonDocument.Parse(persisted.Body);
        Assert.False(body.RootElement.TryGetProperty("answer", out _));
        var commands = await check.WorkstationCommands
            .Where(item => item.ProjectId == projectId)
            .OrderBy(item => item.CreatedAt)
            .ToListAsync(ct);
        Assert.Equal(new[] { WorkstationCommandKind.ChatAbort }, commands.Select(item => item.Kind));
        Assert.Equal(ChatSessionStatus.Aborted,
            (await check.ChatSessions.AsNoTracking().SingleAsync(item => item.Id == sessionId, ct)).Status);
    }

    [Fact]
    public async Task ReplyChatForm_DoesNotPersistAnswerWhenTheDeviceIsOffline()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var questionBody = JsonSerializer.Serialize(new
        {
            id = "f-offline",
            title = "Command approval",
            fields = new[] { new { key = "decision", type = "string" } }
        });
        var question = await new AppendChatPartHandler(factory, new ChatEventSignal()).HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "question",
                questionBody, "form:f-offline", Complete: true)), ct);
        Assert.True(question.Success, question.Error);

        await using (var stateDb = factory.CreateDbContext())
        {
            var activeSession = await stateDb.ChatSessions.SingleAsync(item => item.Id == sessionId, ct);
            activeSession.SetStreaming();
            await stateDb.SaveChangesAsync(ct);
        }

        var handler = new ReplyChatFormHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal());
        var replied = await handler.HandleAsync(
            new ReplyChatFormCommand(new ReplyChatFormRequest(
                sessionId, userId, "f-offline", JsonSerializer.Serialize(new { decision = "always" }))), ct);

        Assert.False(replied.Success);
        Assert.Equal("Device is not connected.", replied.Error);

        await using var check = factory.CreateDbContext();
        var persisted = await check.ChatParts.SingleAsync(part => part.Id == question.Value!.Id, ct);
        using var body = JsonDocument.Parse(persisted.Body);
        Assert.False(body.RootElement.TryGetProperty("answer", out _));
    }

    [Fact]
    public async Task ReplyChatForm_RejectsLateAnswerWhenSessionIsNoLongerStreaming()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var questionBody = JsonSerializer.Serialize(new
        {
            id = "f-late",
            title = "The turn has already ended",
            fields = new[] { new { key = "choice", type = "string" } }
        });
        var question = await new AppendChatPartHandler(factory, new ChatEventSignal()).HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "question",
                questionBody, "form:f-late", Complete: true)), ct);
        Assert.True(question.Success, question.Error);
        // The form was already surfaced, but the chat turn ended before the user answered.
        await using (var stateDb = factory.CreateDbContext())
        {
            var completedSession = await stateDb.ChatSessions.SingleAsync(item => item.Id == sessionId, ct);
            completedSession.SetIdle();
            await stateDb.SaveChangesAsync(ct);
        }

        var handler = new ReplyChatFormHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal());
        var replied = await handler.HandleAsync(
            new ReplyChatFormCommand(new ReplyChatFormRequest(
                sessionId, userId, "f-late", JsonSerializer.Serialize(new { choice = "late" }))), ct);

        Assert.False(replied.Success);
        Assert.Equal(ErrorKind.Conflict, replied.Kind);
        Assert.Contains("no longer waiting for input", replied.Error, StringComparison.OrdinalIgnoreCase);

        await using var check = factory.CreateDbContext();
        var persisted = await check.ChatParts.SingleAsync(part => part.Id == question.Value!.Id, ct);
        using var body = JsonDocument.Parse(persisted.Body);
        Assert.False(body.RootElement.TryGetProperty("answer", out _));
        Assert.Empty(await check.WorkstationCommands
            .Where(command => command.ProjectId == projectId && command.Kind == WorkstationCommandKind.ChatReplyForm)
            .ToListAsync(ct));
    }

    [Fact]
    public async Task ReplyChatForm_ValidatesAnswerJson()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var handler = new ReplyChatFormHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal());

        var bad = await handler.HandleAsync(
            new ReplyChatFormCommand(new ReplyChatFormRequest(sessionId, userId, "f1", "not-json")), ct);
        Assert.False(bad.Success);
        Assert.Equal("Answer must be a JSON object.", bad.Error);

        var array = await handler.HandleAsync(
            new ReplyChatFormCommand(new ReplyChatFormRequest(sessionId, userId, "f1", "[1]")), ct);
        Assert.False(array.Success);
        Assert.Equal("Answer must be a JSON object.", array.Error);

        var missing = await handler.HandleAsync(
            new ReplyChatFormCommand(new ReplyChatFormRequest(sessionId, userId, "nope", "{}")), ct);
        Assert.False(missing.Success);
        Assert.Equal("Question not found.", missing.Error);
    }

    private async Task<(Guid ProjectId, Guid UserId, Guid OrgId, Guid DeviceId, Guid SessionId)> SeedSessionAsync()
    {
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("dev", "dev@beacon.local", "hash");
            var org = Org.Create("Org");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync();
            var project = Project.Create("P", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
            await _db.SaveChangesAsync();
            var created = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp", user.Id)));
            var deviceId = created.Value!.Id;
            var session = ChatSession.Create(project.Id, deviceId, "Chat", @"A:\work");
            session.SetExternalSessionId("oc_test");
            _db.ChatSessions.Add(session);
            await _db.SaveChangesAsync();
            return (project.Id, user.Id, org.Id, deviceId, session.Id);
        }
    }

    /// <summary>Seeds a session whose device is online and has an attached runtime, so the send handler can enqueue.</summary>
    private async Task<(Guid ProjectId, Guid UserId, Guid OrgId, Guid DeviceId, Guid SessionId)> SeedSendableAsync()
    {
        var (projectId, userId, orgId, deviceId, sessionId) = await SeedSessionAsync();
        using (TenantScope.EnterUnscoped())
        {
            var factory = HandlerSqlite.Factory(_connection);
            var beat = await new HeartbeatDeviceHandler(factory)
                .HandleAsync(new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}")), TestContext.Current.CancellationToken);
            Assert.True(beat.Success, beat.Error);
            var attach = await new AttachRuntimeHandler(factory)
                .HandleAsync(new AttachRuntimeCommand(new AttachRuntimeRequest(projectId, deviceId, userId, @"A:\work", TestActorFactory.MemberFor(projectId, userId))), TestContext.Current.CancellationToken);
            Assert.True(attach.Success, attach.Error);
        }
        return (projectId, userId, orgId, deviceId, sessionId);
    }

    [Fact]
    public async Task ArchiveChatSession_SignalsChange()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        var signal = new ChatEventSignal();
        var archive = new ArchiveChatSessionHandler(factory, new AbortChatHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal()), signal);

        var wait = signal.WaitAsync(sessionId, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var archived = await archive.HandleAsync(
            new ArchiveChatSessionCommand(new ArchiveChatSessionRequest(sessionId, userId)), ct);
        Assert.True(archived.Success, archived.Error);

        var changed = await wait;
        Assert.True(changed);
    }

    [Fact]
    public async Task ArchiveChatSession_ForgetsSignalEntry()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        var signal = new ChatEventSignal();
        signal.Signal(sessionId);
        Assert.Equal(1, signal.ActiveSessions);
        var archive = new ArchiveChatSessionHandler(factory, new AbortChatHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal()), signal);

        var archived = await archive.HandleAsync(
            new ArchiveChatSessionCommand(new ArchiveChatSessionRequest(sessionId, userId)), ct);
        Assert.True(archived.Success, archived.Error);
        Assert.Equal(0, signal.ActiveSessions);
    }

    [Fact]
    public async Task SendChatPrompt_UsesPersistedTaskBindingAndRejectsAttemptToSwitchTasks()
    {
        var (projectId, userId, _, deviceId, _) = await SeedSendableAsync();
        var ct = TestContext.Current.CancellationToken;
        Guid taskId;
        Guid sessionId;
        using (TenantScope.EnterUnscoped())
        {
            var task = TaskItem.Create("Bound task", projectId);
            _db.Tasks.Add(task);
            var session = ChatSession.Create(projectId, deviceId, "Task discussion", @"A:\work", task.Id);
            session.SetExternalSessionId("oc_task_bound");
            _db.ChatSessions.Add(session);
            await _db.SaveChangesAsync(ct);
            taskId = task.Id;
            sessionId = session.Id;
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var handler = new SendChatPromptHandler(factory, new ChatEventSignal());

        var switched = await handler.HandleAsync(new SendChatPromptCommand(
            new SendChatPromptRequest(sessionId, userId, "try another task", null, TaskId: Guid.NewGuid())), ct);
        Assert.False(switched.Success);
        Assert.Equal(ErrorKind.Conflict, switched.Kind);

        // A client which omits TaskId cannot clear or override the persisted session binding.
        var sent = await handler.HandleAsync(new SendChatPromptCommand(
            new SendChatPromptRequest(sessionId, userId, "continue this task", null)), ct);
        Assert.True(sent.Success, sent.Error);
        Assert.Equal(taskId, sent.Value!.TaskId);

        await using var check = factory.CreateDbContext();
        var command = await check.WorkstationCommands
            .Where(item => item.ProjectId == projectId && item.Kind == WorkstationCommandKind.ChatPrompt)
            .SingleAsync(ct);
        using var payload = JsonDocument.Parse(command.PayloadJson);
        Assert.Equal(taskId.ToString("D"), payload.RootElement.GetProperty("taskId").GetString());
    }

    [Fact]
    public async Task SendChatPrompt_KeepsHistoricalTaskBindingAndRejectsDeletedTask()
    {
        var (projectId, userId, _, deviceId, _) = await SeedSendableAsync();
        var ct = TestContext.Current.CancellationToken;
        Guid taskId;
        Guid sessionId;
        using (TenantScope.EnterUnscoped())
        {
            var task = TaskItem.Create("Deleted bound task", projectId);
            _db.Tasks.Add(task);
            var session = ChatSession.Create(projectId, deviceId, "Task discussion", @"A:\work", task.Id);
            session.SetExternalSessionId("oc_deleted_bound_task");
            _db.ChatSessions.Add(session);
            await _db.SaveChangesAsync(ct);
            taskId = task.Id;
            sessionId = session.Id;

            _db.Tasks.Remove(task);
            await _db.SaveChangesAsync(ct);
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
            .HandleAsync(new SendChatPromptCommand(
                new SendChatPromptRequest(sessionId, userId, "continue after task deletion", null)), ct);

        Assert.False(sent.Success);
        Assert.Equal(ErrorKind.NotFound, sent.Kind);
        Assert.Contains("task bound to this chat is no longer available", sent.Error, StringComparison.OrdinalIgnoreCase);

        await using var check = factory.CreateDbContext();
        var persistedTaskId = await check.ChatSessions
            .Where(session => session.Id == sessionId)
            .Select(session => session.TaskId)
            .SingleAsync(ct);
        Assert.Equal(taskId, persistedTaskId);
        Assert.Empty(await check.WorkstationCommands
            .Where(command => command.ProjectId == projectId && command.Kind == WorkstationCommandKind.ChatPrompt)
            .ToListAsync(ct));
    }

    [Fact]
    public async Task SendChatPrompt_RejectsSessionWhenRuntimeRootHasChanged()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSendableAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;

        await using (var db = factory.CreateDbContext())
        {
            var runtime = await db.ProjectRuntimes.SingleAsync(
                item => item.ProjectId == projectId && item.DeviceId == deviceId, ct);
            runtime.SetLocalRoot(@"B:\new-checkout");
            await db.SaveChangesAsync(ct);
        }

        var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
            .HandleAsync(new SendChatPromptCommand(new SendChatPromptRequest(sessionId, userId, "hello", null)), ct);

        Assert.False(sent.Success);
        Assert.Equal(ErrorKind.Conflict, sent.Kind);
        Assert.Contains("different project directory", sent.Error, StringComparison.OrdinalIgnoreCase);

        await using var check = factory.CreateDbContext();
        Assert.Empty(await check.ChatParts.Where(part => part.SessionId == sessionId).ToListAsync(ct));
        Assert.Empty(await check.WorkstationCommands
            .Where(command => command.ProjectId == projectId && command.Kind == WorkstationCommandKind.ChatPrompt)
            .ToListAsync(ct));
        var status = await check.ChatSessions.AsNoTracking()
            .Where(session => session.Id == sessionId)
            .Select(session => session.Status)
            .SingleAsync(ct);
        Assert.Equal(ChatSessionStatus.Idle, status);
    }

    [Fact]
    public async Task SendChatPrompt_RejectsUserWhoseProjectMembershipWasRevoked()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSendableAsync();
        var ct = TestContext.Current.CancellationToken;

        // Leave the user-owned runtime/session in place to isolate the membership check.
        // A revocation racing with prompt submission is serialized by the project row lock.
        using (TenantScope.EnterUnscoped())
        {
            var membership = await _db.ProjectMembers.SingleAsync(
                item => item.ProjectId == projectId && item.UserId == userId, ct);
            _db.ProjectMembers.Remove(membership);
            await _db.SaveChangesAsync(ct);
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
            .HandleAsync(new SendChatPromptCommand(
                new SendChatPromptRequest(sessionId, userId, "must not run", null)), ct);

        Assert.False(sent.Success);
        Assert.Equal("Project not found.", sent.Error);

        await using var verify = factory.CreateDbContext();
        Assert.Empty(await verify.ChatParts
            .Where(part => part.SessionId == sessionId)
            .ToListAsync(ct));
        Assert.Empty(await verify.WorkstationCommands
            .Where(command => command.ProjectId == projectId
                && command.Kind == WorkstationCommandKind.ChatPrompt)
            .ToListAsync(ct));
        var status = await verify.ChatSessions.AsNoTracking()
            .Where(session => session.Id == sessionId)
            .Select(session => session.Status)
            .SingleAsync(ct);
        Assert.Equal(ChatSessionStatus.Idle, status);
    }

    [Fact]
    public async Task SendChatPrompt_PersistsPartCommandAndStreaming()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSendableAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
            .HandleAsync(new SendChatPromptCommand(new SendChatPromptRequest(sessionId, userId, "hello", null)), ct);
        Assert.True(sent.Success, sent.Error);
        Assert.Equal(ChatSessionStatus.Streaming, sent.Value!.Status);

        await using var check = factory.CreateDbContext();
        var parts = await check.ChatParts.Where(p => p.SessionId == sessionId).ToListAsync(ct);
        Assert.Single(parts);
        Assert.Equal("user", parts[0].Role);
        Assert.Equal("hello", parts[0].Body);
        var command = await check.WorkstationCommands
            .Where(c => c.ProjectId == projectId && c.Kind == WorkstationCommandKind.ChatPrompt).SingleAsync(ct);
        Assert.Contains("hello", command.PayloadJson);
        using var payload = JsonDocument.Parse(command.PayloadJson);
        Assert.Equal(projectId, payload.RootElement.GetProperty("projectId").GetGuid());
    }

    [Fact]
    public async Task SendChatPrompt_RegistryModel_PersistsSelectionOnSession()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSendableAsync();
        Guid backendId;
        using (TenantScope.EnterUnscoped())
        {
            var backend = LocalModelBackend.Create("qwen", ModelBackendType.LlamaCpp, "llama-server -m q.gguf", 4096, 30, userId);
            _db.LocalModelBackends.Add(backend);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            backendId = backend.Id;
        }
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
            .HandleAsync(new SendChatPromptCommand(new SendChatPromptRequest(sessionId, userId, "hello", "beacon-local/llama.cpp/qwen")), ct);
        Assert.True(sent.Success, sent.Error);
        Assert.Equal(backendId, sent.Value!.SelectedModelBackendId);

        await using var check = factory.CreateDbContext();
        var session = await check.ChatSessions.AsNoTracking()
            .Where(s => s.Id == sessionId).Select(s => s.SelectedModelBackendId).SingleAsync(ct);
        Assert.Equal(backendId, session);
        var command = await check.WorkstationCommands
            .Where(c => c.ProjectId == projectId && c.Kind == WorkstationCommandKind.ChatPrompt).SingleAsync(ct);
        using var payload = JsonDocument.Parse(command.PayloadJson);
        Assert.Equal("beacon-local/llama.cpp/qwen", payload.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task SendChatPrompt_SavedSelection_UsedWhenNoRequestedModel()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSendableAsync();
        Guid backendId;
        using (TenantScope.EnterUnscoped())
        {
            var backend = LocalModelBackend.Create("qwen", ModelBackendType.LlamaCpp, "llama-server -m q.gguf", 4096, 30, userId);
            _db.LocalModelBackends.Add(backend);
            var session = await _db.ChatSessions.SingleAsync(s => s.Id == sessionId, TestContext.Current.CancellationToken);
            session.SetSelectedModelBackend(backend.Id);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            backendId = backend.Id;
        }
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
            .HandleAsync(new SendChatPromptCommand(new SendChatPromptRequest(sessionId, userId, "hello", null)), ct);
        Assert.True(sent.Success, sent.Error);
        Assert.Equal(backendId, sent.Value!.SelectedModelBackendId);

        await using var check = factory.CreateDbContext();
        var command = await check.WorkstationCommands
            .Where(c => c.ProjectId == projectId && c.Kind == WorkstationCommandKind.ChatPrompt).SingleAsync(ct);
        using var payload = JsonDocument.Parse(command.PayloadJson);
        Assert.Equal("beacon-local/llama.cpp/qwen", payload.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task SendChatPrompt_DanglingSavedSelection_FailsWithoutSideEffects()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSendableAsync();
        using (TenantScope.EnterUnscoped())
        {
            var session = await _db.ChatSessions.SingleAsync(s => s.Id == sessionId, TestContext.Current.CancellationToken);
            session.SetSelectedModelBackend(Guid.NewGuid());
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
            .HandleAsync(new SendChatPromptCommand(new SendChatPromptRequest(sessionId, userId, "hello", null)), ct);

        Assert.False(sent.Success);
        Assert.Equal(ErrorKind.NotFound, sent.Kind);
        Assert.Contains("no longer available", sent.Error, StringComparison.OrdinalIgnoreCase);

        await using var check = factory.CreateDbContext();
        Assert.Empty(await check.ChatParts.Where(part => part.SessionId == sessionId).ToListAsync(ct));
        Assert.Empty(await check.WorkstationCommands
            .Where(command => command.ProjectId == projectId && command.Kind == WorkstationCommandKind.ChatPrompt)
            .ToListAsync(ct));
        var status = await check.ChatSessions.AsNoTracking()
            .Where(session => session.Id == sessionId)
            .Select(session => session.Status)
            .SingleAsync(ct);
        Assert.Equal(ChatSessionStatus.Idle, status);
    }

    [Fact]
    public async Task SendChatPrompt_RejectsSessionPinnedToPreviousRuntimeDirectory()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSendableAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;

        await using (var db = factory.CreateDbContext())
        {
            var runtime = await db.ProjectRuntimes.SingleAsync(
                item => item.ProjectId == projectId && item.DeviceId == deviceId, ct);
            runtime.SetLocalRoot(@"B:\new-checkout");
            await db.SaveChangesAsync(ct);
        }

        var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
            .HandleAsync(new SendChatPromptCommand(new SendChatPromptRequest(sessionId, userId, "hello", null)), ct);

        Assert.False(sent.Success);
        Assert.Equal(ErrorKind.Conflict, sent.Kind);
        Assert.Contains("different project directory", sent.Error, StringComparison.OrdinalIgnoreCase);

        await using var check = factory.CreateDbContext();
        Assert.Empty(await check.ChatParts.Where(part => part.SessionId == sessionId).ToListAsync(ct));
        Assert.Empty(await check.WorkstationCommands
            .Where(command => command.ProjectId == projectId && command.Kind == WorkstationCommandKind.ChatPrompt)
            .ToListAsync(ct));
        var status = await check.ChatSessions.AsNoTracking()
            .Where(session => session.Id == sessionId)
            .Select(session => session.Status)
            .SingleAsync(ct);
        Assert.Equal(ChatSessionStatus.Idle, status);
    }

    [Fact]
    public async Task SendChatPrompt_InsertFails_LeavesNoPartAndNoStreaming()
    {
        var (projectId, userId, _, _, sessionId) = await SeedSendableAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var ct = TestContext.Current.CancellationToken;

        // A database trigger fails every command insert: the part and the streaming flag
        // must roll back with it in the same transaction.
        await _db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER chat_prompt_guard BEFORE INSERT ON WorkstationCommands " +
            "BEGIN INSERT INTO chat_test_blocker (x) VALUES (1); END;", ct);
        try
        {
            var factory = HandlerSqlite.Factory(_connection, tenant);
            var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
                .HandleAsync(new SendChatPromptCommand(new SendChatPromptRequest(sessionId, userId, "hello", null)), ct);
            Assert.False(sent.Success);

            await using var check = factory.CreateDbContext();
            Assert.Equal(0, await check.ChatParts.CountAsync(p => p.SessionId == sessionId, ct));
            Assert.Equal(0, await check.WorkstationCommands.CountAsync(c => c.ProjectId == projectId, ct));
            var status = await check.ChatSessions.AsNoTracking()
                .Where(s => s.Id == sessionId).Select(s => s.Status).FirstAsync(ct);
            Assert.Equal(ChatSessionStatus.Idle, status);
        }
        finally
        {
            await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER chat_prompt_guard;", ct);
        }
    }

    [Fact]
    public async Task AppendPart_FinalOverwritesStreamedSnapshot()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        var append = new AppendChatPartHandler(factory, new ChatEventSignal());

        var streamed = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "text", "Hel", "m1:text:0")), ct);
        Assert.True(streamed.Success, streamed.Error);
        Assert.False(streamed.Value!.Complete);

        var final = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "text", "Hello", "m1:text:0", Complete: true)), ct);
        Assert.True(final.Success, final.Error);
        Assert.Equal(streamed.Value!.Id, final.Value!.Id);
        Assert.True(final.Value!.Complete);
        Assert.Equal("Hello", final.Value!.Body);

        var listed = await new ListChatPartsHandler(factory).HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(sessionId, userId)), ct);
        Assert.True(listed.Success, listed.Error);
        Assert.Single(listed.Value!);
        Assert.Equal("Hello", listed.Value![0].Body);
    }

    [Fact]
    public async Task AppendPart_FinalToolSnapshotUpdatesStructuredFieldsAndIgnoresLateStream()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        var append = new AppendChatPartHandler(factory, new ChatEventSignal());

        var streamed = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(
                sessionId, deviceId, "assistant", "tool", "read_file: loading", "m1:tool:0")), ct);
        Assert.True(streamed.Success, streamed.Error);
        Assert.False(streamed.Value!.Complete);
        Assert.Null(streamed.Value.Tool);

        var final = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(
                sessionId,
                deviceId,
                "assistant",
                "tool",
                "read_file: README content",
                "m1:tool:0",
                Tool: "read_file",
                ToolStatus: "completed",
                ToolInput: """{"path":"README.md"}""",
                ToolResult: "README content",
                DurationMs: 24,
                Complete: true)), ct);
        Assert.True(final.Success, final.Error);
        Assert.Equal(streamed.Value.Id, final.Value!.Id);
        Assert.True(final.Value.Complete);
        Assert.Equal("read_file", final.Value.Tool);
        Assert.Equal("completed", final.Value.ToolStatus);
        Assert.Equal("""{"path":"README.md"}""", final.Value.ToolInput);
        Assert.Equal("README content", final.Value.ToolResult);
        Assert.Equal(24, final.Value.DurationMs);

        var late = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(
                sessionId, deviceId, "assistant", "tool", "read_file: stale snapshot", "m1:tool:0")), ct);
        Assert.True(late.Success, late.Error);
        Assert.Equal(final.Value.Id, late.Value!.Id);
        Assert.True(late.Value.Complete);
        Assert.Equal("read_file", late.Value.Tool);
        Assert.Equal("completed", late.Value.ToolStatus);
        Assert.Equal("""{"path":"README.md"}""", late.Value.ToolInput);
        Assert.Equal("README content", late.Value.ToolResult);
        Assert.Equal(24, late.Value.DurationMs);

        var listed = await new ListChatPartsHandler(factory).HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(sessionId, userId)), ct);
        Assert.True(listed.Success, listed.Error);
        var part = Assert.Single(listed.Value!);
        Assert.Equal(final.Value.Id, part.Id);
        Assert.Equal("read_file", part.Tool);
        Assert.Equal("README content", part.ToolResult);
        Assert.True(part.Complete);
    }

    [Fact]
    public async Task AppendPart_LateStreamedSnapshotDoesNotClobberFinalPart()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        var append = new AppendChatPartHandler(factory, new ChatEventSignal());

        var final = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "text", "Hello", "m1:text:0", Complete: true)), ct);
        Assert.True(final.Success, final.Error);

        var late = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "text", "Hell", "m1:text:0")), ct);
        Assert.True(late.Success, late.Error);
        Assert.Equal(final.Value!.Id, late.Value!.Id);
        Assert.True(late.Value!.Complete);
        Assert.Equal("Hello", late.Value!.Body);

        var listed = await new ListChatPartsHandler(factory).HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(sessionId, userId)), ct);
        Assert.True(listed.Success, listed.Error);
        Assert.Single(listed.Value!);
        Assert.Equal("Hello", listed.Value![0].Body);
    }

    [Fact]
    public async Task AppendPart_OutOfOrderPartialSnapshotCannotRollBackStreamingText()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        var append = new AppendChatPartHandler(factory, new ChatEventSignal());

        var newest = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "text", "Hello world", "m1:text:0")), ct);
        Assert.True(newest.Success, newest.Error);

        var delayed = await append.HandleAsync(
            new AppendChatPartCommand(new AppendChatPartRequest(sessionId, deviceId, "assistant", "text", "Hello", "m1:text:0")), ct);
        Assert.True(delayed.Success, delayed.Error);
        Assert.Equal("Hello world", delayed.Value!.Body);
        Assert.False(delayed.Value.Complete);

        var listed = await new ListChatPartsHandler(factory).HandleAsync(
            new ListChatPartsCommand(new ListChatPartsRequest(sessionId, userId)), ct);
        Assert.True(listed.Success, listed.Error);
        Assert.Equal("Hello world", Assert.Single(listed.Value!).Body);
    }

    [Fact]
    public async Task ReportUsage_StoresTotalsAndContextLimit()
    {
        var (projectId, userId, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;

        var reported = await new ReportChatUsageHandler(factory, new ChatEventSignal()).HandleAsync(
            new ReportChatUsageCommand(new ReportChatUsageRequest(sessionId, deviceId, 1200, 350, 4, 0.0123, 262144, 12.5)), ct);
        Assert.True(reported.Success, reported.Error);
        Assert.Equal(1200, reported.Value!.PromptTokens);
        Assert.Equal(350, reported.Value!.CompletionTokens);
        Assert.Equal(4, reported.Value!.AssistantMessages);
        Assert.Equal(0.0123, reported.Value!.TotalCost);
        Assert.Equal(262144, reported.Value!.ContextLimit);
        Assert.Equal(12.5, reported.Value!.GenerationSeconds);

        var fetched = await new GetChatSessionHandler(factory).HandleAsync(
            new GetChatSessionCommand(new GetChatSessionRequest(sessionId, userId)), ct);
        Assert.True(fetched.Success, fetched.Error);
        Assert.Equal(1200, fetched.Value!.PromptTokens);
        Assert.Equal(262144, fetched.Value!.ContextLimit);
        Assert.Equal(12.5, fetched.Value!.GenerationSeconds);
    }


    [Fact]
    public async Task DeviceCallbacks_RejectProjectInTrashWithoutMutation()
    {
        var (projectId, _, _, deviceId, sessionId) = await SeedSessionAsync();
        var ct = TestContext.Current.CancellationToken;

        // A late callback must not mutate project data after the project lifecycle
        // transition, even when the device still owns the historical chat session.
        using (TenantScope.EnterUnscoped())
        {
            var session = await _db.ChatSessions.SingleAsync(item => item.Id == sessionId, ct);
            session.SetStreaming();
            var project = await _db.Projects.IgnoreQueryFilters()
                .SingleAsync(item => item.Id == projectId, ct);
            project.SoftDelete(DateTime.UtcNow);
            await _db.SaveChangesAsync(ct);
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var append = await new AppendChatPartHandler(factory, new ChatEventSignal())
            .HandleAsync(new AppendChatPartCommand(new AppendChatPartRequest(
                sessionId, deviceId, "assistant", "text", "late callback", "trash-part")), ct);
        var idle = await new MarkChatIdleHandler(factory, new ChatEventSignal())
            .HandleAsync(new MarkChatIdleCommand(new MarkChatIdleRequest(sessionId, deviceId)), ct);
        var usage = await new ReportChatUsageHandler(factory, new ChatEventSignal())
            .HandleAsync(new ReportChatUsageCommand(new ReportChatUsageRequest(
                sessionId, deviceId, 1200, 350, 4, 0.0123, 262144, 12.5)), ct);

        Assert.False(append.Success);
        Assert.False(idle.Success);
        Assert.False(usage.Success);

        using (TenantScope.EnterUnscoped())
        {
            var persisted = await _db.ChatSessions.AsNoTracking()
                .SingleAsync(item => item.Id == sessionId, ct);
            Assert.Equal(ChatSessionStatus.Streaming, persisted.Status);
            Assert.Null(persisted.UsagePromptTokens);
            Assert.Null(persisted.UsageCompletionTokens);
            Assert.Null(persisted.UsageAssistantMessages);
            Assert.Null(persisted.UsageTotalCost);
            Assert.Null(persisted.UsageContextLimit);
            Assert.Null(persisted.UsageGenerationSeconds);
            Assert.Empty(await _db.ChatParts.AsNoTracking()
                .Where(part => part.SessionId == sessionId)
                .ToListAsync(ct));
        }
    }

    [Fact]
    public async Task DeviceCallbacks_RejectSuspendedOrganizationWithoutMutation()
    {
        var (projectId, _, orgId, deviceId, sessionId) = await SeedSessionAsync();
        var ct = TestContext.Current.CancellationToken;

        using (TenantScope.EnterUnscoped())
        {
            var session = await _db.ChatSessions.SingleAsync(item => item.Id == sessionId, ct);
            session.SetStreaming();
            var org = await _db.Orgs.IgnoreQueryFilters()
                .SingleAsync(item => item.Id == orgId, ct);
            org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
            await _db.SaveChangesAsync(ct);
        }

        // Do not set LifecycleEnforced on this test tenant: the callback lock itself
        // must read the persisted Organization state, not rely on an HTTP EF query filter.
        var tenant = new TenantContext();
        tenant.Assign(projectId, orgId, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var append = await new AppendChatPartHandler(factory, new ChatEventSignal())
            .HandleAsync(new AppendChatPartCommand(new AppendChatPartRequest(
                sessionId, deviceId, "assistant", "text", "late suspended callback", "suspended-part")), ct);
        var idle = await new MarkChatIdleHandler(factory, new ChatEventSignal())
            .HandleAsync(new MarkChatIdleCommand(new MarkChatIdleRequest(sessionId, deviceId)), ct);
        var usage = await new ReportChatUsageHandler(factory, new ChatEventSignal())
            .HandleAsync(new ReportChatUsageCommand(new ReportChatUsageRequest(
                sessionId, deviceId, 1200, 350, 4, 0.0123, 262144, 12.5)), ct);

        Assert.False(append.Success);
        Assert.Equal("Chat session not found.", append.Error);
        Assert.False(idle.Success);
        Assert.Equal("Chat session not found.", idle.Error);
        Assert.False(usage.Success);
        Assert.Equal("Chat session not found.", usage.Error);

        using (TenantScope.EnterUnscoped())
        {
            var persisted = await _db.ChatSessions.AsNoTracking()
                .SingleAsync(item => item.Id == sessionId, ct);
            Assert.Equal(ChatSessionStatus.Streaming, persisted.Status);
            Assert.Null(persisted.UsagePromptTokens);
            Assert.Null(persisted.UsageCompletionTokens);
            Assert.Null(persisted.UsageAssistantMessages);
            Assert.Null(persisted.UsageTotalCost);
            Assert.Null(persisted.UsageContextLimit);
            Assert.Null(persisted.UsageGenerationSeconds);
            Assert.Empty(await _db.ChatParts.AsNoTracking()
                .Where(part => part.SessionId == sessionId)
                .ToListAsync(ct));
        }
    }

    [Fact]
    public async Task DeviceCallbacks_RejectWrongDeviceForAppendIdleAndUsageWithoutMutation()
    {
        var (projectId, _, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;
        var wrongDeviceId = Guid.NewGuid();

        await using (var seed = factory.CreateDbContext())
        {
            var session = await seed.ChatSessions.SingleAsync(
                item => item.Id == sessionId, ct);
            session.SetStreaming();
            await seed.SaveChangesAsync(ct);
        }

        var append = await new AppendChatPartHandler(factory, new ChatEventSignal())
            .HandleAsync(new AppendChatPartCommand(new AppendChatPartRequest(
                sessionId, wrongDeviceId, "assistant", "text", "foreign callback", "foreign-part")), ct);
        var idle = await new MarkChatIdleHandler(factory, new ChatEventSignal())
            .HandleAsync(new MarkChatIdleCommand(new MarkChatIdleRequest(
                sessionId, wrongDeviceId)), ct);
        var usage = await new ReportChatUsageHandler(factory, new ChatEventSignal())
            .HandleAsync(new ReportChatUsageCommand(new ReportChatUsageRequest(
                sessionId, wrongDeviceId, 1200, 350, 4, 0.0123, 262144, 12.5)), ct);

        Assert.False(append.Success);
        Assert.Equal("Chat session not found.", append.Error);
        Assert.False(idle.Success);
        Assert.Equal("Chat session not found.", idle.Error);
        Assert.False(usage.Success);
        Assert.Equal("Chat session not found.", usage.Error);

        await using var verify = factory.CreateDbContext();
        var persisted = await verify.ChatSessions.AsNoTracking()
            .SingleAsync(item => item.Id == sessionId, ct);
        Assert.Equal(deviceId, persisted.DeviceId);
        Assert.Equal(ChatSessionStatus.Streaming, persisted.Status);
        Assert.Null(persisted.UsagePromptTokens);
        Assert.Null(persisted.UsageCompletionTokens);
        Assert.Null(persisted.UsageAssistantMessages);
        Assert.Null(persisted.UsageTotalCost);
        Assert.Null(persisted.UsageContextLimit);
        Assert.Null(persisted.UsageGenerationSeconds);
        Assert.Empty(await verify.ChatParts.AsNoTracking()
            .Where(part => part.SessionId == sessionId)
            .ToListAsync(ct));
    }

    [Fact]
    public async Task ReportUsage_WrongDevice_Fails()
    {
        var (projectId, _, _, deviceId, sessionId) = await SeedSessionAsync();
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);

        var result = await new ReportChatUsageHandler(factory, new ChatEventSignal()).HandleAsync(
            new ReportChatUsageCommand(new ReportChatUsageRequest(sessionId, Guid.NewGuid(), 1, 1, 1, 0, null)), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
    }
}
