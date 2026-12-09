namespace ProjectBeacon.Application.Tests;

using Application.Common;
using Application.Authorization;
using Application.Tasks;
using Domain.Common;
using Domain.Enums;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Microsoft.EntityFrameworkCore;

public sealed class PipelineFormDeviceQueryTests
{
    [Fact]
    public async Task ActiveDevicePredicate_TranslatesUsingMappedRevokedAtColumn()
    {
        var (connection, db, unscoped) = HandlerSqlite.Open();
        using (connection)
        using (db)
        using (unscoped)
        {
            var user = User.Create("form-query-user", "form-query-user@example.test", "test-hash");
            var active = DaemonDevice.Create("active", user.Id, "active-fingerprint", "active-token-hash", "active");
            var revoked = DaemonDevice.Create("revoked", user.Id, "revoked-fingerprint", "revoked-token-hash", "revoked");
            revoked.Revoke();

            db.Users.Add(user);
            db.DaemonDevices.AddRange(active, revoked);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var matches = await db.DaemonDevices.IgnoreQueryFilters()
                .Where(device => device.Id == active.Id
                    && device.UserId == user.Id
                    && device.RevokedAt == null)
                .Select(device => device.Id)
                .ToListAsync(TestContext.Current.CancellationToken);

            Assert.Single(matches);
            Assert.Equal(active.Id, matches[0]);
        }
    }

    [Fact]
    public async Task ListWaitingPipelineTasks_ReturnsOnlyUnansweredFormsOnOwnedNonRevokedDevices()
    {
        var (connection, db, unscoped) = HandlerSqlite.Open();
        using (connection)
        using (db)
        using (unscoped)
        {
            var user = User.Create("form-owner", "form-owner@example.test", "test-hash");
            var collaborator = User.Create("form-collaborator", "form-collaborator@example.test", "test-hash");
            var org = Org.Create("Form recipient org");
            var project = Project.Create("Form recipient project", null, org.Id);

            var ownedDevice = DaemonDevice.Create(
                "owned", user.Id, "owned-fingerprint", "owned-token-hash", "owned");
            var collaboratorDevice = DaemonDevice.Create(
                "collaborator", collaborator.Id, "collaborator-fingerprint", "collaborator-token-hash", "collab");
            var revokedDevice = DaemonDevice.Create(
                "revoked", user.Id, "revoked-fingerprint", "revoked-token-hash", "revoked");
            revokedDevice.Revoke();

            var ownedTask = TaskItem.Create("Owned device question", project.Id);
            ownedTask.PinPipelineDevice(ownedDevice.Id);
            var collaboratorTask = TaskItem.Create("Collaborator device question", project.Id);
            collaboratorTask.PinPipelineDevice(collaboratorDevice.Id);
            var revokedTask = TaskItem.Create("Revoked device question", project.Id);
            revokedTask.PinPipelineDevice(revokedDevice.Id);
            var emptyTask = TaskItem.Create("No unanswered form", project.Id);
            emptyTask.PinPipelineDevice(ownedDevice.Id);

            static PipelineSession WaitingSession(
                TaskItem task,
                Project project,
                Guid deviceId,
                string externalSessionId,
                bool includeUnansweredForm)
            {
                var session = PipelineSession.Create(
                    task.Id, project.Id, PipelineRole.Actor, "Waiting for a human response.");
                session.Launch(externalSessionId);
                var forms = includeUnansweredForm
                    ? new[] { new PipelineActivityFormV1 { Id = "question" } }
                    : [];
                session.UpdateActivity(new PipelineActivityV1
                {
                    DeviceId = deviceId.ToString("D"),
                    ExternalSessionId = externalSessionId,
                    Forms = forms
                }.ToJson(), waitingForUser: true);
                return session;
            }

            var ownedSession = WaitingSession(
                ownedTask, project, ownedDevice.Id, "external-owned", includeUnansweredForm: true);
            var collaboratorSession = WaitingSession(
                collaboratorTask, project, collaboratorDevice.Id, "external-collaborator", includeUnansweredForm: true);
            var revokedSession = WaitingSession(
                revokedTask, project, revokedDevice.Id, "external-revoked", includeUnansweredForm: true);
            var emptySession = WaitingSession(
                emptyTask, project, ownedDevice.Id, "external-empty", includeUnansweredForm: false);

            db.Orgs.Add(org);
            db.Users.AddRange(user, collaborator);
            db.Projects.Add(project);
            db.ProjectMembers.AddRange(
                ProjectMember.Create(project.Id, user.Id, MemberRole.Owner),
                ProjectMember.Create(project.Id, collaborator.Id, MemberRole.Member));
            db.DaemonDevices.AddRange(ownedDevice, collaboratorDevice, revokedDevice);
            db.Tasks.AddRange(ownedTask, collaboratorTask, revokedTask, emptyTask);
            db.PipelineSessions.AddRange(ownedSession, collaboratorSession, revokedSession, emptySession);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var actor = new ActorContext(
                ActorType.Human, user.Id, false, null, null,
                project.Id, org.Id, ApiTokenCapability.None);
            var handler = new ListWaitingPipelineTasksHandler(HandlerSqlite.Factory(connection));

            var result = await handler.HandleAsync(new ListWaitingPipelineTasksCommand(
                new ListWaitingPipelineTasksRequest(user.Id), actor),
                TestContext.Current.CancellationToken);

            Assert.True(result.Success, result.Error);
            var waiting = Assert.Single(result.Value!);
            Assert.Equal(ownedTask.Id, waiting.TaskId);
            Assert.Equal(ownedSession.Id, waiting.SessionId);
        }
    }

    [Fact]
    public async Task ReplyPipelineForm_RejectsApiTokenEvenWhenItCarriesAUserId()
    {
        var actor = new ActorContext(
            ActorType.ApiToken, Guid.NewGuid(), false, Guid.NewGuid(), null,
            null, null, ApiTokenCapability.TaskRead);
        var handler = new ReplyPipelineFormHandler(null!, null!);

        var result = await handler.HandleAsync(new ReplyPipelineFormCommand(
            new ReplyPipelineFormRequest(
                Guid.NewGuid(), Guid.NewGuid(), "question", "{}"),
            actor), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Fact]
    public async Task ListWaitingPipelineTasks_RejectsAnotherMembersUserId()
    {
        var actorUserId = Guid.NewGuid();
        var requestedUserId = Guid.NewGuid();
        var actor = new ActorContext(
            ActorType.Human, actorUserId, false, null, null,
            null, null, ApiTokenCapability.None);
        var handler = new ListWaitingPipelineTasksHandler(null!);

        var result = await handler.HandleAsync(new ListWaitingPipelineTasksCommand(
            new ListWaitingPipelineTasksRequest(requestedUserId), actor),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Fact]
    public async Task ListWaitingPipelineTasks_RejectsApiTokenWithCreatorUserId()
    {
        var userId = Guid.NewGuid();
        var actor = new ActorContext(
            ActorType.ApiToken, userId, false, Guid.NewGuid(), null,
            null, null, ApiTokenCapability.TaskRead);
        var handler = new ListWaitingPipelineTasksHandler(null!);

        var result = await handler.HandleAsync(new ListWaitingPipelineTasksCommand(
            new ListWaitingPipelineTasksRequest(userId), actor),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

}
