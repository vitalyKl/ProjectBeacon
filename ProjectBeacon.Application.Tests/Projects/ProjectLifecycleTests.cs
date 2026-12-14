namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Devices;
using Application.Entitlements;
using Application.Identity;
using Application.Persistence;
using Application.Projects;
using Application.Tasks;
using System.Text.Json;
using Domain.Entities.Chat;
using Domain.Entities.Context;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class ProjectLifecycleTests : IDisposable
{
    private readonly BeaconDbContext _db;
    private readonly SqliteConnection _connection;
    private readonly IDisposable _unscoped;
    private readonly AuthorizationService _auth = new();

    public ProjectLifecycleTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Rename_RejectsBlank_AndUpdatesName()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var handler = new UpdateProjectHandler(HandlerSqlite.Factory(_connection), _auth);

        var blank = await handler.HandleAsync(new UpdateProjectCommand(
            new UpdateProjectRequest(projectId, "  ", "desc"), actor), TestContext.Current.CancellationToken);
        Assert.False(blank.Success);

        var renamed = await handler.HandleAsync(new UpdateProjectCommand(
            new UpdateProjectRequest(projectId, " North ", "notes", ExpectedRevision: 1), actor), TestContext.Current.CancellationToken);
        Assert.True(renamed.Success, renamed.Error);
        Assert.Equal("North", renamed.Value!.Name);
        Assert.Equal("notes", renamed.Value.Description);
        Assert.Equal(2, renamed.Value.Revision);
        Assert.Equal(2, await _db.ContentVersions.CountAsync(
            v => v.TargetKind == ContentTargetKind.ProjectDescription && v.TargetId == projectId,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateProject_EnforcesConfiguredOrganizationProjectLimit()
    {
        var evaluator = new ProjectLimitEvaluator(limit: 1);
        var (actor, firstProjectId) = await CreateOwnedProject(evaluator);
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == firstProjectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var handler = new CreateProjectHandler(
            HandlerSqlite.Factory(_connection),
            _auth,
            new TenantContext(),
            entitlements: evaluator);

        var second = await handler.HandleAsync(
            new CreateProjectCommand(new CreateProjectRequest("Second", null, orgId), actor),
            TestContext.Current.CancellationToken);

        Assert.False(second.Success);
        Assert.Equal("entitlement_limit_exceeded", second.ErrorCode);
        Assert.Equal(ErrorKind.Conflict, second.Kind);
        Assert.Equal(1L, evaluator.LastRequirement?.CurrentUsage);
        Assert.Equal(1L, await _db.Projects.IgnoreQueryFilters()
            .LongCountAsync(project => project.OrgId == orgId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateProject_DeletedProjectDoesNotConsumeConfiguredProjectCapacity()
    {
        var evaluator = new ProjectLimitEvaluator(limit: 1);
        var (actor, retainedProjectId) = await CreateOwnedProject(evaluator);
        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(project => project.Id == retainedProjectId, TestContext.Current.CancellationToken);
        retained.SoftDelete(DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var orgId = retained.OrgId;
        var handler = new CreateProjectHandler(
            HandlerSqlite.Factory(_connection),
            _auth,
            new TenantContext(),
            entitlements: evaluator);

        var created = await handler.HandleAsync(
            new CreateProjectCommand(new CreateProjectRequest("Replacement active project", null, orgId), actor),
            TestContext.Current.CancellationToken);

        Assert.True(created.Success, created.Error);
        Assert.Equal(0L, evaluator.LastRequirement?.CurrentUsage);
        Assert.Equal(2L, await _db.Projects.IgnoreQueryFilters()
            .LongCountAsync(project => project.OrgId == orgId, TestContext.Current.CancellationToken));
        Assert.Equal(1L, await _db.Projects.IgnoreQueryFilters()
            .LongCountAsync(project => project.OrgId == orgId && project.DeletedAtUtc == null,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateProject_QuotaServiceFailure_FailsClosed()
    {
        var (actor, firstProjectId) = await CreateOwnedProject();
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == firstProjectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var evaluator = new ProjectLimitEvaluator(limit: 1, fail: true);
        var handler = new CreateProjectHandler(
            HandlerSqlite.Factory(_connection),
            _auth,
            new TenantContext(),
            entitlements: evaluator);

        var second = await handler.HandleAsync(
            new CreateProjectCommand(new CreateProjectRequest("Must not be created", null, orgId), actor),
            TestContext.Current.CancellationToken);

        Assert.False(second.Success);
        Assert.Equal(ErrorKind.Unavailable, second.Kind);
        Assert.Equal(1L, await _db.Projects.IgnoreQueryFilters()
            .LongCountAsync(project => project.OrgId == orgId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateProject_RejectsSuspendedOrganization()
    {
        var (actor, firstProjectId) = await CreateOwnedProject();
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == firstProjectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var org = await _db.Orgs.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == orgId, TestContext.Current.CancellationToken);
        org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new CreateProjectHandler(
            HandlerSqlite.Factory(_connection),
            _auth,
            new TenantContext(),
            entitlements: new ProjectLimitEvaluator(limit: 10));
        var result = await handler.HandleAsync(
            new CreateProjectCommand(new CreateProjectRequest("Must not exist", null, orgId), actor),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Equal(1L, await _db.Projects.IgnoreQueryFilters()
            .LongCountAsync(project => project.OrgId == orgId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetCurrentProject_ReturnsPersistedContentRevision()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var updated = await new UpdateProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(
                new UpdateProjectCommand(
                    new UpdateProjectRequest(projectId, null, "Revision two", ExpectedRevision: 1),
                    actor),
                TestContext.Current.CancellationToken);
        Assert.True(updated.Success, updated.Error);
        Assert.Equal(2, updated.Value!.Revision);

        var current = await new GetCurrentProjectHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(actor, TestContext.Current.CancellationToken);

        Assert.True(current.Success, current.Error);
        Assert.Equal(projectId, current.Value!.Id);
        Assert.Equal(2, current.Value.Revision);
        Assert.Equal("Revision two", current.Value.Description);
    }

    [Theory]
    [InlineData(WorkstationCommandKind.RunPipelineSession, false)]
    [InlineData(WorkstationCommandKind.RunPipelineSession, true)]
    [InlineData(WorkstationCommandKind.RunReviewCheck, false)]
    [InlineData(WorkstationCommandKind.RunReviewCheck, true)]
    public async Task Delete_IsBlockedWhilePipelineWorkstationCommandIsPendingOrRunning(
        WorkstationCommandKind kind, bool running)
    {
        var (actor, projectId) = await CreateOwnedProject();
        var device = DaemonDevice.Create(
            "pipeline-delete-workstation",
            actor.UserId!.Value,
            "fp-" + Guid.NewGuid().ToString("N"),
            "hash",
            "bcd_" + Guid.NewGuid().ToString("N"));
        device.Heartbeat("{}", """{"agentRuntime":"native"}""");
        _db.DaemonDevices.Add(device);
        _db.ProjectRuntimes.Add(ProjectRuntime.Create(projectId, device.Id, Path.GetTempPath()));

        var command = WorkstationCommand.Create(
            device.Id,
            kind,
            JsonSerializer.Serialize(new
            {
                projectId,
                taskId = Guid.NewGuid(),
                sessionId = Guid.NewGuid()
            }),
            projectId,
            actor.UserId);
        if (running)
            command.Claim(TimeSpan.FromMinutes(5), "project-delete-test");
        _db.WorkstationCommands.Add(command);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Contains("pending or running workstation commands", deleted.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(await _db.Projects.IgnoreQueryFilters().AnyAsync(
            project => project.Id == projectId,
            TestContext.Current.CancellationToken));
        Assert.Equal(running ? WorkstationCommandStatus.Running : WorkstationCommandStatus.Pending,
            (await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == command.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Delete_IsBlockedWhilePipelineSessionIsReadyActiveOrWaitingForUser()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var task = TaskItem.Create("Pipeline task", projectId);
        var session = PipelineSession.Create(
            task.Id, projectId, PipelineRole.Actor, "pipeline prompt");
        session.Launch();
        _db.AddRange(task, session);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Contains("pipeline session", deleted.Error, StringComparison.OrdinalIgnoreCase);
        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(project => project.Id == projectId, TestContext.Current.CancellationToken);
        Assert.Null(retained.DeletedAtUtc);
    }

    [Fact]
    public async Task Delete_IsBlockedWhileChatSessionIsStreamingWithoutQueuedCommand()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var device = DaemonDevice.Create(
            "streaming-chat-workstation",
            actor.UserId!.Value,
            "chat-fp-" + Guid.NewGuid().ToString("N"),
            "chat-device-hash",
            "chat-device-prefix");
        var chat = ChatSession.Create(projectId, device.Id, "Streaming chat", Path.GetTempPath());
        chat.SetStreaming();
        _db.AddRange(device, chat);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Contains("chat session", deleted.Error, StringComparison.OrdinalIgnoreCase);
        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(project => project.Id == projectId, TestContext.Current.CancellationToken);
        Assert.Null(retained.DeletedAtUtc);
    }

    [Fact]
    public async Task Delete_SoftDeletesAndRetainsBeaconData_RevokesTokensAndExpiresInvites()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var project = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == projectId, TestContext.Current.CancellationToken);
        var task = TaskItem.Create("Retained task", projectId, TaskPriority.Medium, TaskType.Task);
        var release = Release.Create("1.0", null, projectId, "1.0.0", "main", 1);
        var milestone = Milestone.Create("Retained milestone", null, projectId, 1);
        milestone.AssignRelease(release.Id);
        var apiToken = ApiToken.Create(
            "Retained token", "hash-" + Guid.NewGuid().ToString("N"),
            "bcn_test", projectId, ApiTokenCapability.TaskRead, null, actor.UserId);
        var invite = ProjectInvite.Create(
            projectId, "invitee@example.test", MemberRole.Member,
            actor.UserId!.Value, "invite-" + Guid.NewGuid().ToString("N"));
        _db.AddRange(task, release, milestone, apiToken, invite);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);

        Assert.True(deleted.Success, deleted.Error);
        _db.ChangeTracker.Clear();

        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == projectId, TestContext.Current.CancellationToken);
        Assert.NotNull(retained.DeletedAtUtc);
        Assert.NotNull(retained.PurgeAtUtc);
        Assert.Equal(TimeSpan.FromDays(Project.RecoveryWindowDays),
            retained.PurgeAtUtc!.Value - retained.DeletedAtUtc!.Value);

        Assert.True(await _db.Tasks.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken));
        Assert.True(await _db.Releases.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == release.Id, TestContext.Current.CancellationToken));
        Assert.True(await _db.Milestones.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == milestone.Id, TestContext.Current.CancellationToken));
        Assert.True((await _db.ApiTokens.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == apiToken.Id, TestContext.Current.CancellationToken)).IsRevoked);
        Assert.Equal(InviteStatus.Expired, (await _db.ProjectInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == invite.Id, TestContext.Current.CancellationToken)).Status);

        var tenant = new TenantContext();
        tenant.Assign(projectId, project.OrgId, unscoped: false);
        // HandlerSqlite.Open keeps an ambient unscoped fixture alive. Override that
        // ambient scope so this new context actually exercises the tenant query filters.
        using (TenantScope.EnterProjectScope(projectId))
        {
            await using var scoped = HandlerSqlite.Factory(_connection, tenant).CreateDbContext();
            Assert.False(await scoped.Projects.AnyAsync(item => item.Id == projectId, TestContext.Current.CancellationToken));
            Assert.False(await scoped.Tasks.AnyAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken));
            Assert.False(await scoped.Releases.AnyAsync(item => item.Id == release.Id, TestContext.Current.CancellationToken));
            Assert.False(await scoped.ApiTokens.AnyAsync(item => item.Id == apiToken.Id, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task GlobalTrash_IsLimitedToOrganizationsOwnedByCaller_AndSystemAdminCanSeeAll()
    {
        var (ownerActor, ownedProjectId) = await CreateOwnedProject();
        var ownedProject = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(project => project.Id == ownedProjectId, TestContext.Current.CancellationToken);
        ownedProject.SoftDelete(DateTime.UtcNow);

        var secondOrg = Org.Create("Second owned workspace");
        var secondProject = Project.Create("Second deleted project", null, secondOrg.Id);
        secondProject.SoftDelete(DateTime.UtcNow);
        _db.Orgs.Add(secondOrg);
        _db.Projects.Add(secondProject);
        _db.OrgMembers.Add(OrgMember.Create(
            secondOrg.Id, ownerActor.UserId!.Value, MemberRole.Owner));

        var otherOrg = Org.Create("Not owned workspace");
        var otherProject = Project.Create("Foreign deleted project", null, otherOrg.Id);
        otherProject.SoftDelete(DateTime.UtcNow);
        _db.Orgs.Add(otherOrg);
        _db.Projects.Add(otherProject);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListDeletedProjectsHandler(HandlerSqlite.Factory(_connection), _auth);
        var ownerTrash = await handler.HandleAsync(
            new ListDeletedProjectsCommand(null, ownerActor),
            TestContext.Current.CancellationToken);

        Assert.True(ownerTrash.Success, ownerTrash.Error);
        Assert.Equal(2, ownerTrash.Value!.Count);
        Assert.Contains(ownerTrash.Value, project => project.Id == ownedProjectId);
        Assert.Contains(ownerTrash.Value, project => project.Id == secondProject.Id);
        Assert.DoesNotContain(ownerTrash.Value, project => project.Id == otherProject.Id);
        Assert.Equal(
            "Second owned workspace",
            ownerTrash.Value.Single(project => project.Id == secondProject.Id).OrganizationName);

        var admin = User.Create("platform-admin", "platform-admin@example.test", "hash", isAdmin: true);
        _db.Users.Add(admin);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var adminActor = new ActorContext(
            ActorType.Human, admin.Id, true, null, null, null, null, ApiTokenCapability.None);
        var adminTrash = await handler.HandleAsync(
            new ListDeletedProjectsCommand(null, adminActor),
            TestContext.Current.CancellationToken);

        Assert.True(adminTrash.Success, adminTrash.Error);
        Assert.Equal(3, adminTrash.Value!.Count);
        Assert.Contains(adminTrash.Value, project => project.Id == otherProject.Id);
    }

    [Fact]
    public async Task SoftDeletedProject_IsExcludedFromActiveProjectReadModels()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var factory = HandlerSqlite.Factory(_connection);
        var deleted = await new DeleteProjectHandler(factory, _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);
        Assert.True(deleted.Success, deleted.Error);

        var current = await new GetCurrentProjectHandler(factory, _auth)
            .HandleAsync(actor, TestContext.Current.CancellationToken);
        Assert.True(current.Success, current.Error);
        Assert.Null(current.Value);

        var userId = actor.UserId!.Value;
        var projects = await new ListMyProjectsHandler(factory)
            .HandleAsync(userId, isAdmin: false, TestContext.Current.CancellationToken);
        Assert.True(projects.Success, projects.Error);
        Assert.Empty(projects.Value!.Projects);

        var overview = await new GetProjectOverviewHandler(factory)
            .HandleAsync(userId, isAdmin: false, projectId, TestContext.Current.CancellationToken);
        Assert.True(overview.Success, overview.Error);
        Assert.Null(overview.Value);

        var pulse = await new GetProjectPulseHandler(factory)
            .HandleAsync(userId, isAdmin: false, preferredProjectId: projectId, TestContext.Current.CancellationToken);
        Assert.True(pulse.Success, pulse.Error);
        Assert.Null(pulse.Value);
    }

    [Fact]
    public async Task SuspendedOrganization_IsExcludedFromActiveProjectReadModels()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var userId = actor.UserId!.Value;
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == projectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var org = await _db.Orgs.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == orgId, TestContext.Current.CancellationToken);
        org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var factory = HandlerSqlite.Factory(_connection);
        var current = await new GetCurrentProjectHandler(factory, _auth)
            .HandleAsync(actor, TestContext.Current.CancellationToken);
        Assert.True(current.Success, current.Error);
        Assert.Null(current.Value);

        var projects = await new ListMyProjectsHandler(factory)
            .HandleAsync(userId, isAdmin: false, TestContext.Current.CancellationToken);
        Assert.True(projects.Success, projects.Error);
        Assert.Empty(projects.Value!.Projects);
        Assert.Empty(projects.Value.RecentTasks);

        var overview = await new GetProjectOverviewHandler(factory, _auth)
            .HandleAsync(userId, isAdmin: false, projectId, TestContext.Current.CancellationToken);
        Assert.True(overview.Success, overview.Error);
        Assert.Null(overview.Value);

        var pulse = await new GetProjectPulseHandler(factory)
            .HandleAsync(userId, isAdmin: false, preferredProjectId: projectId,
                TestContext.Current.CancellationToken);
        Assert.True(pulse.Success, pulse.Error);
        Assert.Null(pulse.Value);
    }

    [Fact]
    public async Task Restore_BeforeDeadline_RestoresProjectDataButNotRevokedCredentialsOrExpiredInvites()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var project = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == projectId, TestContext.Current.CancellationToken);
        var task = TaskItem.Create("Restored task", projectId, TaskPriority.Medium, TaskType.Task);
        var apiToken = ApiToken.Create(
            "Restore token", "hash-" + Guid.NewGuid().ToString("N"),
            "bcn_restore", projectId, ApiTokenCapability.TaskRead, null, actor.UserId);
        var invite = ProjectInvite.Create(
            projectId, "restore-invitee@example.test", MemberRole.Member,
            actor.UserId!.Value, "restore-invite-" + Guid.NewGuid().ToString("N"));
        _db.AddRange(task, apiToken, invite);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var delete = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);
        Assert.True(delete.Success, delete.Error);

        var restore = await new RestoreProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new RestoreProjectCommand(projectId, actor), TestContext.Current.CancellationToken);
        Assert.True(restore.Success, restore.Error);
        _db.ChangeTracker.Clear();

        var restored = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == projectId, TestContext.Current.CancellationToken);
        Assert.Null(restored.DeletedAtUtc);
        Assert.Null(restored.PurgeAtUtc);
        Assert.True(await _db.Tasks.AnyAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken));
        Assert.True((await _db.ApiTokens.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == apiToken.Id, TestContext.Current.CancellationToken)).IsRevoked);
        Assert.Equal(InviteStatus.Expired, (await _db.ProjectInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == invite.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Restore_WhenProjectCapacityIsFull_IsRejectedAndProjectRemainsDeleted()
    {
        var evaluator = new ProjectLimitEvaluator(limit: 1);
        var (actor, retainedProjectId) = await CreateOwnedProject();
        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(project => project.Id == retainedProjectId, TestContext.Current.CancellationToken);
        retained.SoftDelete(DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var replacement = await new CreateProjectHandler(
            HandlerSqlite.Factory(_connection), _auth, new TenantContext(), entitlements: evaluator)
            .HandleAsync(
                new CreateProjectCommand(
                    new CreateProjectRequest("Active replacement", null, retained.OrgId), actor),
                TestContext.Current.CancellationToken);
        Assert.True(replacement.Success, replacement.Error);

        var restore = await new RestoreProjectHandler(
            HandlerSqlite.Factory(_connection), _auth, entitlements: evaluator)
            .HandleAsync(new RestoreProjectCommand(retainedProjectId, actor), TestContext.Current.CancellationToken);

        Assert.False(restore.Success);
        Assert.Equal("entitlement_limit_exceeded", restore.ErrorCode);
        Assert.Equal(ErrorKind.Conflict, restore.Kind);
        Assert.Equal(1L, evaluator.LastRequirement?.CurrentUsage);
        var stillDeleted = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(project => project.Id == retainedProjectId, TestContext.Current.CancellationToken);
        Assert.NotNull(stillDeleted.DeletedAtUtc);
    }

    [Fact]
    public async Task Restore_WhenRestoredMembersWouldExceedSeatCapacity_IsRejected()
    {
        var (actor, retainedProjectId) = await CreateOwnedProject();
        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(project => project.Id == retainedProjectId, TestContext.Current.CancellationToken);
        var formerMember = User.Create("former-member", "former-member@example.test", "hash");
        _db.Users.Add(formerMember);
        _db.ProjectMembers.Add(ProjectMember.Create(retainedProjectId, formerMember.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(retainedProjectId, actor), TestContext.Current.CancellationToken);
        Assert.True(deleted.Success, deleted.Error);

        // The Organization Owner remains one active seat; the former Project Member
        // was released when the project entered Trash and would consume another seat
        // if the project were restored.
        var evaluator = new ProjectLimitEvaluator(limit: 1);
        var restore = await new RestoreProjectHandler(
            HandlerSqlite.Factory(_connection), _auth, entitlements: evaluator)
            .HandleAsync(new RestoreProjectCommand(retainedProjectId, actor), TestContext.Current.CancellationToken);

        Assert.False(restore.Success);
        Assert.Equal("entitlement_limit_exceeded", restore.ErrorCode);
        Assert.Equal(ErrorKind.Conflict, restore.Kind);
        Assert.Equal(1L, evaluator.LastRequirement?.CurrentUsage);
        _db.ChangeTracker.Clear();
        var stillDeletedAt = await _db.Projects.IgnoreQueryFilters().AsNoTracking()
            .Where(project => project.Id == retainedProjectId)
            .Select(project => project.DeletedAtUtc)
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(stillDeletedAt);
    }

    [Fact]
    public async Task Restore_AfterDeadline_IsRejectedAndProjectRemainsDeleted()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var project = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == projectId, TestContext.Current.CancellationToken);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays - 1));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var restore = await new RestoreProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new RestoreProjectCommand(projectId, actor), TestContext.Current.CancellationToken);

        Assert.False(restore.Success);
        Assert.Equal(ErrorKind.Conflict, restore.Kind);
        Assert.Contains("recovery window has expired", restore.Error, StringComparison.OrdinalIgnoreCase);
        _db.ChangeTracker.Clear();
        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == projectId, TestContext.Current.CancellationToken);
        Assert.NotNull(retained.DeletedAtUtc);
        Assert.True(retained.PurgeAtUtc <= DateTime.UtcNow);
    }

    [Fact]
    public async Task Delete_RequiresOrganizationOwnerOrSystemAdmin()
    {
        var (ownerActor, projectId) = await CreateOwnedProject();
        var project = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == projectId, TestContext.Current.CancellationToken);

        var projectAdmin = User.Create("project-admin", "project-admin@example.test", "hash");
        var orgAdmin = User.Create("org-admin", "org-admin@example.test", "hash");
        var systemAdmin = User.Create("system-admin", "system-admin@example.test", "hash", isAdmin: true);
        _db.Users.AddRange(projectAdmin, orgAdmin, systemAdmin);
        _db.ProjectMembers.Add(ProjectMember.Create(projectId, projectAdmin.Id, MemberRole.Admin));
        _db.OrgMembers.Add(OrgMember.Create(project.OrgId, orgAdmin.Id, MemberRole.Admin));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var projectAdminActor = new ActorContext(
            ActorType.Human, projectAdmin.Id, false, null, null,
            projectId, project.OrgId, ApiTokenCapability.None);
        var orgAdminActor = new ActorContext(
            ActorType.Human, orgAdmin.Id, false, null, null,
            projectId, project.OrgId, ApiTokenCapability.None);
        var systemAdminActor = new ActorContext(
            ActorType.Human, systemAdmin.Id, true, null, null,
            null, null, ApiTokenCapability.None);

        var handler = new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth);
        var projectAdminDelete = await handler.HandleAsync(
            new DeleteProjectCommand(projectId, projectAdminActor), TestContext.Current.CancellationToken);
        var orgAdminDelete = await handler.HandleAsync(
            new DeleteProjectCommand(projectId, orgAdminActor), TestContext.Current.CancellationToken);

        Assert.False(projectAdminDelete.Success);
        Assert.Equal(ErrorKind.Forbidden, projectAdminDelete.Kind);
        Assert.False(orgAdminDelete.Success);
        Assert.Equal(ErrorKind.Forbidden, orgAdminDelete.Kind);

        var systemAdminDelete = await handler.HandleAsync(
            new DeleteProjectCommand(projectId, systemAdminActor), TestContext.Current.CancellationToken);
        Assert.True(systemAdminDelete.Success, systemAdminDelete.Error);
        _db.ChangeTracker.Clear();
        Assert.NotNull(await _db.Projects.IgnoreQueryFilters().AsNoTracking()
            .Where(item => item.Id == projectId)
            .Select(item => item.DeletedAtUtc)
            .SingleAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_TaskReferencedByTaskScopedContextReturnsConflict()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var task = TaskItem.Create("Context-bound task", projectId);
        var section = ContextSection.Create(
            "task-guidance",
            "Task guidance",
            "Guidance for this task.",
            projectId,
            ContextScopeType.Task,
            taskId: task.Id,
            reviewState: ContextReviewState.Reviewed,
            updatedByType: "user",
            updatedById: actor.UserId!.Value.ToString("D"));
        _db.Tasks.Add(task);
        _db.ContextSections.Add(section);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteTaskHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(
                new DeleteTaskCommand(new DeleteTaskRequest(task.Id), actor),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Contains("referenced by project context", deleted.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(await _db.Tasks.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken));
        var preserved = await _db.ContextSections.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == section.Id, TestContext.Current.CancellationToken);
        Assert.Equal(task.Id, preserved.TaskId);
        Assert.Equal(ContextScopeType.Task, preserved.ScopeType);
    }

    [Fact]
    public async Task DeletedProject_CannotAcquireSharedProjectMutationGate()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var delete = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);
        Assert.True(delete.Success, delete.Error);

        var tenant = new TenantContext();
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(item => item.Id == projectId)
            .Select(item => item.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        tenant.Assign(projectId, orgId, unscoped: false);
        using (TenantScope.EnterProjectScope(projectId))
        {
            await using var scoped = HandlerSqlite.Factory(_connection, tenant).CreateDbContext();
            Assert.False(await ProjectRuntimeMutationGate.TryLockProjectAsync(
                scoped, projectId, TestContext.Current.CancellationToken));
        }

        // Lifecycle locks are the only intentional bypass and are exercised through an
        // explicitly unscoped context, matching Delete/Restore and the purge worker.
        var lifecycleTenant = new TenantContext();
        lifecycleTenant.Assign(null, null, unscoped: true);
        await using var lifecycleDb = HandlerSqlite.Factory(_connection, lifecycleTenant).CreateDbContext();
        Assert.True(await ProjectRuntimeMutationGate.TryLockProjectLifecycleAsync(
            lifecycleDb, projectId, TestContext.Current.CancellationToken));
    }

    private async Task<(ActorContext Actor, Guid ProjectId)> CreateOwnedProject(IEntitlementEvaluator? evaluator = null)
    {
        var user = User.Create("owner", "owner@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        var actor = new ActorContext(ActorType.Human, user.Id, false, null, null, null, null, ApiTokenCapability.None);
        var tenant = new TenantContext();
        var org = await HandlerSqlite.CreateOrgHandler(HandlerSqlite.Factory(_connection), tenant).HandleAsync(
            new CreateOrgCommand(new CreateOrgRequest("Acme", null), actor));
        var project = await new CreateProjectHandler(
            HandlerSqlite.Factory(_connection),
            _auth,
            tenant,
            entitlements: evaluator).HandleAsync(
                new CreateProjectCommand(new CreateProjectRequest("Beacon", "desc", org.Value!.Id), actor),
                TestContext.Current.CancellationToken);
        return (actor, project.Value!.Id);
    }

    private sealed class ProjectLimitEvaluator(long? limit, bool fail = false) : IEntitlementEvaluator
    {
        public EntitlementRequirement? LastRequirement { get; private set; }

        public Task<Result<EntitlementDecision>> EvaluateAsync(
            Guid orgId,
            EntitlementRequirement requirement,
            CancellationToken ct = default)
        {
            LastRequirement = requirement;
            if (fail)
                return Task.FromResult(Result.Failure<EntitlementDecision>(
                    "Entitlement store is unavailable.", ErrorKind.Unavailable));

            if (limit is null)
                return Task.FromResult(Result.Ok(new EntitlementDecision(
                    true, CurrentUsage: requirement.CurrentUsage)));

            var allowed = requirement.CurrentUsage <= limit.Value
                && requirement.RequestedUnits <= limit.Value - requirement.CurrentUsage;
            return Task.FromResult(Result.Ok(new EntitlementDecision(
                allowed,
                allowed ? null : "limit_exceeded",
                requirement.CurrentUsage,
                limit.Value)));
        }
    }
}
