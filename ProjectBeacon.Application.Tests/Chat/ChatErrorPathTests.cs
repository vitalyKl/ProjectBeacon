namespace ProjectBeacon.Application.Tests;

using Application.Common;
using Application.Chat;
using Application.Devices;
using Application.Persistence;
using Domain.Entities.Chat;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Error paths must not report success before completion: failed enqueue or device
/// completion leaves no persisted prompt, streaming state, or orphan session row.
/// </summary>
public sealed class ChatErrorPathTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public ChatErrorPathTests()
    {
        (_connection, _db, var unscoped) = HandlerSqlite.Open();
        unscoped.Dispose();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    /// <summary>Seeds a project with a device that has not heartbeated (offline).</summary>
    private async Task<(Guid ProjectId, Guid DeviceId, Guid UserId)> SeedProjectDeviceAsync()
    {
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("dev", $"dev-{Guid.NewGuid():N}@beacon.local", "hash");
            var org = Org.Create("Org");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync();
            var project = Project.Create("P", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
            var device = DaemonDevice.Create("offline", user.Id,
                "fp-" + Guid.NewGuid().ToString("N"), "hash", "bcd_" + Guid.NewGuid().ToString("N"));
            _db.DaemonDevices.Add(device);
            await _db.SaveChangesAsync();
            return (project.Id, device.Id, user.Id);
        }
    }

    private static BeaconDbFactory ScopedFactory(SqliteConnection connection, Guid projectId)
    {
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        return HandlerSqlite.Factory(connection, tenant);
    }

    [Fact]
    public async Task SendChatPrompt_EnqueueFailure_PersistsNothing()
    {
        var (projectId, deviceId, userId) = await SeedProjectDeviceAsync();
        using (TenantScope.EnterUnscoped())
        {
            var session = ChatSession.Create(projectId, deviceId, "Chat", @"A:\work");
            session.SetExternalSessionId("oc_test");
            _db.ChatSessions.Add(session);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var factory = ScopedFactory(_connection, projectId);
            var sent = await new SendChatPromptHandler(factory, new ChatEventSignal())
                .HandleAsync(new SendChatPromptCommand(new SendChatPromptRequest(session.Id, userId, "hello", null)), TestContext.Current.CancellationToken);

            Assert.False(sent.Success);
            Assert.Equal("Device is not connected.", sent.Error);
            Assert.Equal(0, await _db.ChatParts.CountAsync(p => p.SessionId == session.Id, TestContext.Current.CancellationToken));
            var status = await _db.ChatSessions.AsNoTracking()
                .Where(s => s.Id == session.Id)
                .Select(s => s.Status)
                .FirstAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ChatSessionStatus.Idle, status);
        }
    }

    [Fact]
    public async Task AbortChat_EnqueueFailure_KeepsPreviousStatus()
    {
        var (projectId, deviceId, userId) = await SeedProjectDeviceAsync();
        using (TenantScope.EnterUnscoped())
        {
            var session = ChatSession.Create(projectId, deviceId, "Chat", @"A:\work");
            session.SetExternalSessionId("oc_test");
            session.SetStreaming();
            _db.ChatSessions.Add(session);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var factory = ScopedFactory(_connection, projectId);
            var aborted = await new AbortChatHandler(factory, new EnqueueCommandHandler(factory), new ChatEventSignal())
                .HandleAsync(new AbortChatCommand(new AbortChatRequest(session.Id, userId)), TestContext.Current.CancellationToken);

            Assert.False(aborted.Success);
            Assert.Equal("Device is not connected.", aborted.Error);
            var status = await _db.ChatSessions.AsNoTracking()
                .Where(s => s.Id == session.Id)
                .Select(s => s.Status)
                .FirstAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ChatSessionStatus.Streaming, status);
        }
    }

    /// <summary>
    /// Uses a file database with two connections so the test's completion of the
    /// ensure-session command genuinely races the handler's polling loop.
    /// </summary>

    [Fact]
    public async Task CreateChatSession_UsesTheCallingUsersRuntime_WhenAnotherMembersRuntimeWasAttachedFirst()
    {
        var path = Path.Combine(Path.GetTempPath(), $"beacon-chat-owner-{Guid.NewGuid():N}.db");
        try
        {
            using var testConnection = new SqliteConnection($"Data Source={path}");
            await testConnection.OpenAsync(TestContext.Current.CancellationToken);
            using var testDb = new BeaconDbContext(new DbContextOptionsBuilder<BeaconDbContext>()
                .UseSqlite(testConnection).Options);
            using (TenantScope.EnterUnscoped())
            {
                testDb.Database.EnsureCreated();

                var owner = User.Create("other-owner", $"other-owner-{Guid.NewGuid():N}@beacon.local", "hash");
                var caller = User.Create("chat-caller", $"chat-caller-{Guid.NewGuid():N}@beacon.local", "hash");
                var org = Org.Create("Chat runtime owners");
                testDb.Users.AddRange(owner, caller);
                testDb.Orgs.Add(org);
                await testDb.SaveChangesAsync(TestContext.Current.CancellationToken);

                var project = Project.Create("Shared project", null, org.Id);
                var boundTask = TaskItem.Create("Chat-bound task", project.Id);
                testDb.Projects.Add(project);
                testDb.Tasks.Add(boundTask);
                testDb.ProjectMembers.AddRange(
                    ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner),
                    ProjectMember.Create(project.Id, caller.Id, MemberRole.Member));

                var otherDevice = DaemonDevice.Create(
                    "Other member workstation", owner.Id,
                    "fp-" + Guid.NewGuid().ToString("N"), "hash-" + Guid.NewGuid().ToString("N"), "bcd_" + Guid.NewGuid().ToString("N"));
                var callerDevice = DaemonDevice.Create(
                    "Caller workstation", caller.Id,
                    "fp-" + Guid.NewGuid().ToString("N"), "hash-" + Guid.NewGuid().ToString("N"), "bcd_" + Guid.NewGuid().ToString("N"));
                otherDevice.Heartbeat("{}", "{}");
                callerDevice.Heartbeat("{}", "{}");
                testDb.DaemonDevices.AddRange(otherDevice, callerDevice);
                testDb.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, otherDevice.Id, @"/workspace/other"));
                await testDb.SaveChangesAsync(TestContext.Current.CancellationToken);

                // Make the other member's runtime unambiguously older; the handler must skip it.
                await Task.Delay(20, TestContext.Current.CancellationToken);
                testDb.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, callerDevice.Id, @"/workspace/caller"));
                await testDb.SaveChangesAsync(TestContext.Current.CancellationToken);

                var projectId = project.Id;
                var callerId = caller.Id;
                var callerDeviceId = callerDevice.Id;
                var taskId = boundTask.Id;
                var otherDeviceId = otherDevice.Id;
                var handlerConnection = new SqliteConnection($"Data Source={path}");
                await handlerConnection.OpenAsync(TestContext.Current.CancellationToken);
                try
                {
                    var factory = ScopedFactory(handlerConnection, projectId);
                    var createTask = Task.Run(() => new CreateChatSessionHandler(
                            factory,
                            new EnqueueCommandHandler(factory),
                            new GetCommandHandler(factory))
                        .HandleAsync(new CreateChatSessionCommand(
                            new CreateChatSessionRequest(callerId, "Caller chat", taskId)),
                            TestContext.Current.CancellationToken));

                    Guid commandId = Guid.Empty;
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (commandId == Guid.Empty && !createTask.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        commandId = await testDb.WorkstationCommands
                            .Where(command => command.Kind == WorkstationCommandKind.ChatEnsureSession)
                            .Select(command => (Guid?)command.Id)
                            .FirstOrDefaultAsync(TestContext.Current.CancellationToken) ?? Guid.Empty;
                        if (commandId == Guid.Empty)
                            await Task.Delay(50, TestContext.Current.CancellationToken);
                    }

                    Assert.NotEqual(Guid.Empty, commandId);
                    var queued = await testDb.WorkstationCommands.AsNoTracking()
                        .SingleAsync(command => command.Id == commandId, TestContext.Current.CancellationToken);
                    Assert.Equal(callerDeviceId, queued.DeviceId);
                    Assert.NotEqual(otherDeviceId, queued.DeviceId);

                    // Complete the command so the handler can persist the created session.
                    using var completionConnection = new SqliteConnection($"Data Source={path}");
                    await completionConnection.OpenAsync(TestContext.Current.CancellationToken);
                    var completed = await new CompleteCommandHandler(
                            ScopedFactory(completionConnection, projectId))
                        .HandleAsync(new CompleteCommandCommand(new CompleteCommandRequest(
                            commandId,
                            callerDeviceId,
                            true,
                            """{"sessionId":"oc_caller_owned"}""",
                            null)),
                            TestContext.Current.CancellationToken);
                    Assert.True(completed.Success, completed.Error);

                    var created = await createTask;
                    Assert.True(created.Success, created.Error);
                    Assert.Equal(callerDeviceId, created.Value!.DeviceId);
                    Assert.Equal("oc_caller_owned", created.Value.ExternalSessionId);
                    Assert.Equal(taskId, created.Value.TaskId);
                    Assert.Equal(taskId, await testDb.ChatSessions.AsNoTracking()
                        .Where(session => session.Id == created.Value.Id)
                        .Select(session => session.TaskId)
                        .SingleAsync(TestContext.Current.CancellationToken));
                    Assert.Equal(0, await testDb.WorkstationCommands
                        .CountAsync(command => command.DeviceId == otherDeviceId
                            && command.Kind == WorkstationCommandKind.ChatEnsureSession,
                            TestContext.Current.CancellationToken));
                }
                finally
                {
                    await handlerConnection.DisposeAsync();
                }
            }
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task CreateChatSession_RejectsWhenProjectHasOnlyAnotherMembersRuntime()
    {
        var (projectId, deviceId, _) = await SeedProjectDeviceAsync();
        var caller = User.Create("chat-no-runtime", $"chat-no-runtime-{Guid.NewGuid():N}@beacon.local", "hash");
        using (TenantScope.EnterUnscoped())
        {
            _db.ProjectRuntimes.Add(ProjectRuntime.Create(projectId, deviceId, @"/workspace/other"));
            _db.Users.Add(caller);
            _db.ProjectMembers.Add(ProjectMember.Create(projectId, caller.Id, MemberRole.Member));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var created = await new CreateChatSessionHandler(
                factory, new EnqueueCommandHandler(factory), new GetCommandHandler(factory))
            .HandleAsync(new CreateChatSessionCommand(
                new CreateChatSessionRequest(caller.Id, "No private workstation")),
                TestContext.Current.CancellationToken);

        Assert.False(created.Success);
        Assert.Equal(CreateChatSessionHandler.OwnedWorkstationRequired, created.Error);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await _db.ChatSessions.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateChatSession_RejectsTaskFromAnotherProjectBeforeQueueing()
    {
        var (projectId, _, callerId) = await SeedProjectDeviceAsync();
        Guid foreignTaskId;
        using (TenantScope.EnterUnscoped())
        {
            var org = Org.Create("Foreign task org");
            await _db.Orgs.AddAsync(org, TestContext.Current.CancellationToken);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var otherProject = Project.Create("Other project", null, org.Id);
            var foreignTask = TaskItem.Create("Foreign task", otherProject.Id);
            _db.Projects.Add(otherProject);
            _db.Tasks.Add(foreignTask);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            foreignTaskId = foreignTask.Id;
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var created = await new CreateChatSessionHandler(
                factory, new EnqueueCommandHandler(factory), new GetCommandHandler(factory))
            .HandleAsync(new CreateChatSessionCommand(
                new CreateChatSessionRequest(callerId, "Must not bind foreign task", foreignTaskId)),
                TestContext.Current.CancellationToken);

        Assert.False(created.Success);
        Assert.Equal(ErrorKind.NotFound, created.Kind);
        Assert.Contains("Task not found in the current project", created.Error, StringComparison.OrdinalIgnoreCase);
        await using var verify = factory.CreateDbContext();
        Assert.Empty(await verify.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await verify.ChatSessions.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateChatSession_DevSessionFailure_LeavesNoRow()
    {
        var path = Path.Combine(Path.GetTempPath(), $"beacon-chat-{Guid.NewGuid():N}.db");
        try
        {
            var testConnection = new SqliteConnection($"Data Source={path}");
            testConnection.Open();
            var testDb = new BeaconDbContext(new DbContextOptionsBuilder<BeaconDbContext>()
                .UseSqlite(testConnection).Options);
            using (TenantScope.EnterUnscoped())
            {
                testDb.Database.EnsureCreated();

                var user = User.Create("dev", $"dev-{Guid.NewGuid():N}@beacon.local", "hash");
                var org = Org.Create("Org");
                testDb.Users.Add(user);
                testDb.Orgs.Add(org);
                await testDb.SaveChangesAsync(TestContext.Current.CancellationToken);
                var project = Project.Create("P", null, org.Id);
                testDb.Projects.Add(project);
                testDb.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
                var device = DaemonDevice.Create("online", user.Id,
                    "fp-" + Guid.NewGuid().ToString("N"), "hash", "bcd_" + Guid.NewGuid().ToString("N"));
                testDb.DaemonDevices.Add(device);
                await testDb.SaveChangesAsync(TestContext.Current.CancellationToken);
                var (projectId, deviceId, userId) = (project.Id, device.Id, user.Id);

                var handlerConnection = new SqliteConnection($"Data Source={path}");
                handlerConnection.Open();
                var factory = ScopedFactory(handlerConnection, projectId);
                try
                {
                    var beat = await new HeartbeatDeviceHandler(factory)
                        .HandleAsync(new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}")), TestContext.Current.CancellationToken);
                    Assert.True(beat.Success, beat.Error);
                    var attach = await new AttachRuntimeHandler(factory)
                        .HandleAsync(new AttachRuntimeCommand(new AttachRuntimeRequest(projectId, deviceId, userId, @"A:\work", TestActorFactory.MemberFor(projectId, userId))), TestContext.Current.CancellationToken);
                    Assert.True(attach.Success, attach.Error);

                    using (TenantScope.EnterUnscoped())
                    {
                        var createTask = Task.Run(() => new CreateChatSessionHandler(factory, new EnqueueCommandHandler(factory), new GetCommandHandler(factory))
                            .HandleAsync(new CreateChatSessionCommand(new CreateChatSessionRequest(userId, "Chat"))));

                        // Wait for the ensure-session command to be enqueued, then fail it on the device.
                        Guid commandId = Guid.Empty;
                        var deadline = DateTime.UtcNow.AddSeconds(20);
                        while (commandId == Guid.Empty && DateTime.UtcNow < deadline)
                        {
                            commandId = await testDb.WorkstationCommands
                                .Where(c => c.DeviceId == deviceId && c.Kind == WorkstationCommandKind.ChatEnsureSession)
                                .Select(c => (Guid?)c.Id)
                                .FirstOrDefaultAsync(TestContext.Current.CancellationToken) ?? Guid.Empty;
                            if (commandId == Guid.Empty)
                                await Task.Delay(100, cancellationToken: TestContext.Current.CancellationToken);
                        }
                        Assert.NotEqual(Guid.Empty, commandId);

                        // A second concurrent context on the same connection re-registers EF's SQLite user functions and
                        // hits SQLITE_BUSY against the handler's active statement, so it completes on its own connection.
                        using var completionConnection = new SqliteConnection($"Data Source={path}");
                        completionConnection.Open();
                        var failed = await new CompleteCommandHandler(ScopedFactory(completionConnection, projectId)).HandleAsync(
                            new CompleteCommandCommand(new CompleteCommandRequest(commandId, deviceId, false, null, "boom")), TestContext.Current.CancellationToken);
                        Assert.True(failed.Success, failed.Error);

                        var created = await createTask;
                        Assert.False(created.Success);
                        Assert.Equal("boom", created.Error);
                        Assert.Equal(0, await testDb.ChatSessions.CountAsync(TestContext.Current.CancellationToken));
                    }
                }
                finally
                {
                    handlerConnection.Dispose();
                }
            }
            testDb.Dispose();
            testConnection.Dispose();
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }
}
