namespace ProjectBeacon.Application.Tests;

using Application.Common;
using Application.Authorization;
using Application.Persistence;
using Application.Devices;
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
    public async Task ReplyPipelineForm_RequiresTheSessionDeviceToRemainAttachedAsProjectRuntime()
    {
        var (connection, db, unscoped) = HandlerSqlite.Open();
        using (connection)
        using (db)
        using (unscoped)
        {
            var caller = User.Create("form-reply-owner", "form-reply-owner@example.test", "hash");
            var org = Org.Create("Pipeline form replies");
            db.Users.Add(caller);
            db.Orgs.Add(org);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var project = Project.Create("Pipeline form project", null, org.Id);
            db.Projects.Add(project);
            db.ProjectMembers.Add(ProjectMember.Create(project.Id, caller.Id, MemberRole.Owner));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var attachedDevice = DaemonDevice.Create(
                "attached workstation", caller.Id, "attached-fingerprint", "attached-token-hash", "attached");
            var detachedDevice = DaemonDevice.Create(
                "detached workstation", caller.Id, "detached-fingerprint", "detached-token-hash", "detached");
            attachedDevice.Heartbeat("{}", "{}");
            detachedDevice.Heartbeat("{}", "{}");

            var attachedTask = TaskItem.Create("Attached runtime form", project.Id);
            var detachedTask = TaskItem.Create("Detached runtime form", project.Id);
            var attachedSession = CreateWaitingSession(
                attachedTask, attachedDevice.Id, "attached-form-session", unansweredForm: true);
            var detachedSession = CreateWaitingSession(
                detachedTask, detachedDevice.Id, "detached-form-session", unansweredForm: true);

            db.DaemonDevices.AddRange(attachedDevice, detachedDevice);
            db.Tasks.AddRange(attachedTask, detachedTask);
            db.PipelineSessions.AddRange(attachedSession, detachedSession);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, attachedDevice.Id, "/workspace/attached"));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var tenant = new TenantContext();
            tenant.Assign(project.Id, null, false);
            var factory = HandlerSqlite.Factory(connection, tenant);
            var handler = new ReplyPipelineFormHandler(factory, new EnqueueCommandHandler(factory));
            var actor = new ActorContext(
                ActorType.Human, caller.Id, false, null, null,
                project.Id, org.Id, ApiTokenCapability.None);

            var detachedReply = await handler.HandleAsync(
                new ReplyPipelineFormCommand(
                    new ReplyPipelineFormRequest(
                        detachedTask.Id, detachedSession.Id, "approval-question", """{"approved":true}"""),
                    actor),
                TestContext.Current.CancellationToken);

            Assert.False(detachedReply.Success);
            Assert.Contains("Project runtime is required", detachedReply.Error, StringComparison.OrdinalIgnoreCase);

            var attachedReply = await handler.HandleAsync(
                new ReplyPipelineFormCommand(
                    new ReplyPipelineFormRequest(
                        attachedTask.Id, attachedSession.Id, "approval-question", """{"approved":true}"""),
                    actor),
                TestContext.Current.CancellationToken);
            Assert.True(attachedReply.Success, attachedReply.Error);

            var queued = await db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .Where(command => command.Kind == WorkstationCommandKind.ChatReplyForm)
                .ToListAsync(TestContext.Current.CancellationToken);
            var command = Assert.Single(queued);
            Assert.Equal(attachedDevice.Id, command.DeviceId);
            Assert.Equal(project.Id, command.ProjectId);
            Assert.Equal(WorkstationCommandStatus.Pending, command.Status);

            var persistedDetachedSession = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(session => session.Id == detachedSession.Id, TestContext.Current.CancellationToken);
            Assert.Equal(SessionStatus.WaitingForUser, persistedDetachedSession.Status);
            var detachedActivity = Domain.Common.PipelineActivityV1.Parse(persistedDetachedSession.ActivityJson);
            Assert.Null(Assert.Single(detachedActivity.Forms).Answer);
        }
    }

    [Fact]
    public async Task ListWaitingPipelineTasks_OnlyReturnsFormsForTheUsersOwnActiveProjectRuntime()
    {
        var (connection, db, unscoped) = HandlerSqlite.Open();
        using (connection)
        using (db)
        using (unscoped)
        {
            var caller = User.Create("form-owner", "form-owner@example.test", "hash");
            var other = User.Create("form-other", "form-other@example.test", "hash");
            var org = Org.Create("Pipeline form recipients");
            db.Users.AddRange(caller, other);
            db.Orgs.Add(org);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var project = Project.Create("Shared project", null, org.Id);
            var deletedProject = Project.Create("Deleted project", null, org.Id);
            deletedProject.SoftDelete(DateTime.UtcNow);
            db.Projects.AddRange(project, deletedProject);
            db.ProjectMembers.AddRange(
                ProjectMember.Create(deletedProject.Id, caller.Id, MemberRole.Owner),
                ProjectMember.Create(project.Id, caller.Id, MemberRole.Owner),
                ProjectMember.Create(project.Id, other.Id, MemberRole.Member));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var callerDevice = DaemonDevice.Create(
                "caller workstation", caller.Id, "caller-fingerprint", "caller-token-hash", "caller");
            var otherDevice = DaemonDevice.Create(
                "other workstation", other.Id, "other-fingerprint", "other-token-hash", "other");
            var revokedDevice = DaemonDevice.Create(
                "revoked workstation", caller.Id, "revoked-fingerprint", "revoked-token-hash", "revoked");
            revokedDevice.Revoke();
            var unattachedDevice = DaemonDevice.Create(
                "unattached workstation", caller.Id, "unattached-fingerprint", "unattached-token-hash", "unattached");
            var deletedProjectDevice = DaemonDevice.Create(
                "deleted-project workstation", caller.Id, "deleted-project-fingerprint", "deleted-project-token-hash", "deleted-project");
            db.DaemonDevices.AddRange(callerDevice, otherDevice, revokedDevice, unattachedDevice, deletedProjectDevice);

            var answerableTask = TaskItem.Create("Answerable form", project.Id);
            var otherOwnerTask = TaskItem.Create("Other owner's form", project.Id);
            var revokedTask = TaskItem.Create("Revoked workstation form", project.Id);
            var unattachedTask = TaskItem.Create("Unattached workstation form", project.Id);
            var noQuestionTask = TaskItem.Create("No unanswered question", project.Id);
            var deletedProjectTask = TaskItem.Create("Deleted project form", deletedProject.Id);
            db.Tasks.AddRange(answerableTask, otherOwnerTask, revokedTask, unattachedTask, noQuestionTask, deletedProjectTask);

            db.PipelineSessions.AddRange(
                CreateWaitingSession(answerableTask, callerDevice.Id, "caller-session", unansweredForm: true),
                CreateWaitingSession(otherOwnerTask, otherDevice.Id, "other-session", unansweredForm: true),
                CreateWaitingSession(revokedTask, revokedDevice.Id, "revoked-session", unansweredForm: true),
                CreateWaitingSession(unattachedTask, unattachedDevice.Id, "unattached-session", unansweredForm: true),
                CreateWaitingSession(noQuestionTask, callerDevice.Id, "no-question-session", unansweredForm: false),
                CreateWaitingSession(deletedProjectTask, deletedProjectDevice.Id, "deleted-project-session", unansweredForm: true));

            db.ProjectRuntimes.AddRange(
                ProjectRuntime.Create(project.Id, callerDevice.Id, "/workspace/caller"),
                ProjectRuntime.Create(project.Id, otherDevice.Id, "/workspace/other"),
                ProjectRuntime.Create(project.Id, revokedDevice.Id, "/workspace/revoked"),
                ProjectRuntime.Create(deletedProject.Id, deletedProjectDevice.Id, "/workspace/deleted"));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var actor = new ActorContext(
                ActorType.Human, caller.Id, false, null, null,
                project.Id, org.Id, ApiTokenCapability.None);
            var handler = new ListWaitingPipelineTasksHandler(HandlerSqlite.Factory(connection));
            var result = await handler.HandleAsync(
                new ListWaitingPipelineTasksCommand(new ListWaitingPipelineTasksRequest(caller.Id), actor),
                TestContext.Current.CancellationToken);

            Assert.True(result.Success, result.Error);
            var waiting = Assert.Single(result.Value!);
            Assert.Equal(answerableTask.Id, waiting.TaskId);
            Assert.Equal(answerableTask.Title, waiting.TaskTitle);
        }
    }

    [Fact]
    public async Task InheritedOrgAdminCanListAndReplyToOwnPipelineFormButOrgMemberCannot()
    {
        var (connection, db, unscoped) = HandlerSqlite.Open();
        using (connection)
        using (db)
        using (unscoped)
        {
            var owner = User.Create("pipeline-form-owner", "pipeline-form-owner@example.test", "hash");
            var orgAdmin = User.Create("pipeline-form-org-admin", "pipeline-form-org-admin@example.test", "hash");
            var orgMember = User.Create("pipeline-form-org-member", "pipeline-form-org-member@example.test", "hash");
            var org = Org.Create("Inherited pipeline form access");
            db.Users.AddRange(owner, orgAdmin, orgMember);
            db.Orgs.Add(org);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var project = Project.Create("Pipeline form project", null, org.Id);
            db.Projects.Add(project);
            db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
            db.OrgMembers.AddRange(
                OrgMember.Create(org.Id, orgAdmin.Id, MemberRole.Admin),
                OrgMember.Create(org.Id, orgMember.Id, MemberRole.Member));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var adminDevice = DaemonDevice.Create(
                "org admin workstation", orgAdmin.Id, "org-admin-fingerprint", "org-admin-token-hash", "org-admin");
            var memberDevice = DaemonDevice.Create(
                "org member workstation", orgMember.Id, "org-member-fingerprint", "org-member-token-hash", "org-member");
            adminDevice.Heartbeat("{}", "{}");
            memberDevice.Heartbeat("{}", "{}");

            var adminTask = TaskItem.Create("Org admin waiting task", project.Id);
            var memberTask = TaskItem.Create("Org member waiting task", project.Id);
            var adminSession = CreateWaitingSession(adminTask, adminDevice.Id, "org-admin-form-session", unansweredForm: true);
            var memberSession = CreateWaitingSession(memberTask, memberDevice.Id, "org-member-form-session", unansweredForm: true);

            db.DaemonDevices.AddRange(adminDevice, memberDevice);
            db.Tasks.AddRange(adminTask, memberTask);
            db.PipelineSessions.AddRange(adminSession, memberSession);
            db.ProjectRuntimes.AddRange(
                ProjectRuntime.Create(project.Id, adminDevice.Id, "/workspace/org-admin"),
                ProjectRuntime.Create(project.Id, memberDevice.Id, "/workspace/org-member"));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var tenant = new TenantContext();
            tenant.Assign(project.Id, org.Id, unscoped: false);
            var factory = HandlerSqlite.Factory(connection, tenant);
            var adminActor = new ActorContext(
                ActorType.Human, orgAdmin.Id, false, null, null,
                project.Id, org.Id, ApiTokenCapability.None);
            var memberActor = new ActorContext(
                ActorType.Human, orgMember.Id, false, null, null,
                project.Id, org.Id, ApiTokenCapability.None);

            Assert.False(await db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
                item => item.ProjectId == project.Id && item.UserId == orgAdmin.Id,
                TestContext.Current.CancellationToken));

            var adminWaiting = await new ListWaitingPipelineTasksHandler(factory).HandleAsync(
                new ListWaitingPipelineTasksCommand(new ListWaitingPipelineTasksRequest(orgAdmin.Id), adminActor),
                TestContext.Current.CancellationToken);
            Assert.True(adminWaiting.Success, adminWaiting.Error);
            var adminTaskInList = Assert.Single(adminWaiting.Value!);
            Assert.Equal(adminTask.Id, adminTaskInList.TaskId);

            var memberWaiting = await new ListWaitingPipelineTasksHandler(factory).HandleAsync(
                new ListWaitingPipelineTasksCommand(new ListWaitingPipelineTasksRequest(orgMember.Id), memberActor),
                TestContext.Current.CancellationToken);
            Assert.True(memberWaiting.Success, memberWaiting.Error);
            Assert.Empty(memberWaiting.Value!);

            var replyHandler = new ReplyPipelineFormHandler(factory, new EnqueueCommandHandler(factory));
            var adminReply = await replyHandler.HandleAsync(
                new ReplyPipelineFormCommand(
                    new ReplyPipelineFormRequest(adminTask.Id, adminSession.Id, "approval-question", """{"approved":true}"""),
                    adminActor),
                TestContext.Current.CancellationToken);
            Assert.True(adminReply.Success, adminReply.Error);

            var memberReply = await replyHandler.HandleAsync(
                new ReplyPipelineFormCommand(
                    new ReplyPipelineFormRequest(memberTask.Id, memberSession.Id, "approval-question", """{"approved":true}"""),
                    memberActor),
                TestContext.Current.CancellationToken);
            Assert.False(memberReply.Success);
            Assert.Equal(ErrorKind.NotFound, memberReply.Kind);

            var queued = await db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .Where(command => command.Kind == WorkstationCommandKind.ChatReplyForm)
                .ToListAsync(TestContext.Current.CancellationToken);
            var command = Assert.Single(queued);
            Assert.Equal(adminDevice.Id, command.DeviceId);
            Assert.Equal(project.Id, command.ProjectId);
        }
    }

    [Fact]
    public async Task InheritedOrgAdminCanListAndReplyToOwnPipelineFormButOrgMemberCannot()
    {
        var (connection, db, unscoped) = HandlerSqlite.Open();
        using (connection)
        using (db)
        using (unscoped)
        {
            var owner = User.Create("pipeline-form-owner", "pipeline-form-owner@example.test", "hash");
            var orgAdmin = User.Create("pipeline-form-org-admin", "pipeline-form-org-admin@example.test", "hash");
            var orgMember = User.Create("pipeline-form-org-member", "pipeline-form-org-member@example.test", "hash");
            var org = Org.Create("Inherited pipeline form access");
            db.Users.AddRange(owner, orgAdmin, orgMember);
            db.Orgs.Add(org);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var project = Project.Create("Pipeline form project", null, org.Id);
            db.Projects.Add(project);
            db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
            db.OrgMembers.AddRange(
                OrgMember.Create(org.Id, orgAdmin.Id, MemberRole.Admin),
                OrgMember.Create(org.Id, orgMember.Id, MemberRole.Member));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var adminDevice = DaemonDevice.Create(
                "org admin workstation", orgAdmin.Id, "org-admin-fingerprint", "org-admin-token-hash", "org-admin");
            var memberDevice = DaemonDevice.Create(
                "org member workstation", orgMember.Id, "org-member-fingerprint", "org-member-token-hash", "org-member");
            adminDevice.Heartbeat("{}", "{}");
            memberDevice.Heartbeat("{}", "{}");

            var adminTask = TaskItem.Create("Org admin waiting task", project.Id);
            var memberTask = TaskItem.Create("Org member waiting task", project.Id);
            var adminSession = CreateWaitingSession(adminTask, adminDevice.Id, "org-admin-form-session", unansweredForm: true);
            var memberSession = CreateWaitingSession(memberTask, memberDevice.Id, "org-member-form-session", unansweredForm: true);

            db.DaemonDevices.AddRange(adminDevice, memberDevice);
            db.Tasks.AddRange(adminTask, memberTask);
            db.PipelineSessions.AddRange(adminSession, memberSession);
            db.ProjectRuntimes.AddRange(
                ProjectRuntime.Create(project.Id, adminDevice.Id, "/workspace/org-admin"),
                ProjectRuntime.Create(project.Id, memberDevice.Id, "/workspace/org-member"));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var tenant = new TenantContext();
            tenant.Assign(project.Id, org.Id, unscoped: false);
            var factory = HandlerSqlite.Factory(connection, tenant);
            var adminActor = new ActorContext(
                ActorType.Human, orgAdmin.Id, false, null, null,
                project.Id, org.Id, ApiTokenCapability.None);
            var memberActor = new ActorContext(
                ActorType.Human, orgMember.Id, false, null, null,
                project.Id, org.Id, ApiTokenCapability.None);

            Assert.False(await db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
                item => item.ProjectId == project.Id && item.UserId == orgAdmin.Id,
                TestContext.Current.CancellationToken));

            var adminWaiting = await new ListWaitingPipelineTasksHandler(factory).HandleAsync(
                new ListWaitingPipelineTasksCommand(new ListWaitingPipelineTasksRequest(orgAdmin.Id), adminActor),
                TestContext.Current.CancellationToken);
            Assert.True(adminWaiting.Success, adminWaiting.Error);
            var adminTaskInList = Assert.Single(adminWaiting.Value!);
            Assert.Equal(adminTask.Id, adminTaskInList.TaskId);

            var memberWaiting = await new ListWaitingPipelineTasksHandler(factory).HandleAsync(
                new ListWaitingPipelineTasksCommand(new ListWaitingPipelineTasksRequest(orgMember.Id), memberActor),
                TestContext.Current.CancellationToken);
            Assert.True(memberWaiting.Success, memberWaiting.Error);
            Assert.Empty(memberWaiting.Value!);

            var replyHandler = new ReplyPipelineFormHandler(factory, new EnqueueCommandHandler(factory));
            var adminReply = await replyHandler.HandleAsync(
                new ReplyPipelineFormCommand(
                    new ReplyPipelineFormRequest(adminTask.Id, adminSession.Id, "approval-question", """{"approved":true}"""),
                    adminActor),
                TestContext.Current.CancellationToken);
            Assert.True(adminReply.Success, adminReply.Error);

            var memberReply = await replyHandler.HandleAsync(
                new ReplyPipelineFormCommand(
                    new ReplyPipelineFormRequest(memberTask.Id, memberSession.Id, "approval-question", """{"approved":true}"""),
                    memberActor),
                TestContext.Current.CancellationToken);
            Assert.False(memberReply.Success);
            Assert.Equal(ErrorKind.NotFound, memberReply.Kind);

            var queued = await db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .Where(command => command.Kind == WorkstationCommandKind.ChatReplyForm)
                .ToListAsync(TestContext.Current.CancellationToken);
            var command = Assert.Single(queued);
            Assert.Equal(adminDevice.Id, command.DeviceId);
            Assert.Equal(project.Id, command.ProjectId);
        }
    }

    private static PipelineSession CreateWaitingSession(
        TaskItem task, Guid deviceId, string externalSessionId, bool unansweredForm)
    {
        var session = PipelineSession.Create(
            task.Id, task.ProjectId, PipelineRole.Actor, "Waiting for a human answer.");
        session.Launch(externalSessionId);
        session.UpdateActivity(new Domain.Common.PipelineActivityV1
        {
            State = "waitingForUser",
            DeviceId = deviceId.ToString("D"),
            ExternalSessionId = externalSessionId,
            Forms = unansweredForm
                ? [new Domain.Common.PipelineActivityFormV1 { Id = "approval-question", Title = "Confirm" }]
                : []
        }.ToJson(), waitingForUser: true);
        return session;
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
