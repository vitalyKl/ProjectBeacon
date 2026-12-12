namespace ProjectBeacon.Application.Tests;

using Application.Chat;
using Application.Common;
using Application.Devices;
using Domain.Entities.Chat;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class ChatDeviceCallbackScopeTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public ChatDeviceCallbackScopeTests()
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
    public async Task DeviceCallbacks_RejectSiblingProjectSessionEvenWhenDeviceOwnsBothRuntimes()
    {
        Guid sessionProjectId;
        Guid requestProjectId;
        Guid deviceId;
        Guid sessionId;
        using (TenantScope.EnterUnscoped())
        {
            var owner = User.Create(
                "chat-scope-owner",
                $"chat-scope-owner-{Guid.NewGuid():N}@beacon.local",
                "hash");
            var org = Org.Create("Chat callback scope");
            _db.Users.Add(owner);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var sessionProject = Project.Create("Session project", null, org.Id);
            var requestProject = Project.Create("Request project", null, org.Id);
            _db.Projects.AddRange(sessionProject, requestProject);
            _db.ProjectMembers.AddRange(
                ProjectMember.Create(sessionProject.Id, owner.Id, MemberRole.Owner),
                ProjectMember.Create(requestProject.Id, owner.Id, MemberRole.Owner));

            var device = DaemonDevice.Create(
                "shared-chat-workstation",
                owner.Id,
                "fp-" + Guid.NewGuid().ToString("N"),
                "hash-" + Guid.NewGuid().ToString("N"),
                "bcd_" + Guid.NewGuid().ToString("N"));
            _db.DaemonDevices.Add(device);
            // The same user-owned workstation can be intentionally attached to both projects.
            _db.ProjectRuntimes.AddRange(
                ProjectRuntime.Create(sessionProject.Id, device.Id, @"/workspace/session"),
                ProjectRuntime.Create(requestProject.Id, device.Id, @"/workspace/request"));

            var session = ChatSession.Create(
                sessionProject.Id, device.Id, "Private project session", @"/workspace/session");
            session.SetExternalSessionId("oc_private_scope");
            session.SetStreaming();
            _db.ChatSessions.Add(session);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            sessionProjectId = sessionProject.Id;
            requestProjectId = requestProject.Id;
            deviceId = device.Id;
            sessionId = session.Id;
        }

        // Simulate a device callback issued in the request's already-resolved sibling
        // project scope. Device ownership alone must not override that project boundary.
        var tenant = new ProjectBeacon.Application.Persistence.TenantContext();
        tenant.Assign(requestProjectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ct = TestContext.Current.CancellationToken;

        var append = await new AppendChatPartHandler(factory, new ChatEventSignal())
            .HandleAsync(new AppendChatPartCommand(new AppendChatPartRequest(
                sessionId, deviceId, "assistant", "text", "foreign project callback", "foreign-part")), ct);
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
                .SingleAsync(session => session.Id == sessionId, ct);
            Assert.Equal(sessionProjectId, persisted.ProjectId);
            Assert.Equal(deviceId, persisted.DeviceId);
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
}
