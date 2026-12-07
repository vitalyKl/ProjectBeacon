namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Entitlements;
using Application.Identity;
using Application.Persistence;
using Application.Projects;
using Application.Tasks;
using Domain.Entities.Context;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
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

    [Fact]
    public async Task Delete_ProjectAdminWithoutOrgOwnershipIsForbidden()
    {
        var (_, projectId) = await CreateOwnedProject();
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == projectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var projectAdmin = User.Create("project-admin", "project-admin@example.test", "hash");
        _db.Users.Add(projectAdmin);
        _db.ProjectMembers.Add(ProjectMember.Create(projectId, projectAdmin.Id, MemberRole.Admin));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(
            ActorType.Human, projectAdmin.Id, false, null, null, null, orgId, ApiTokenCapability.None);
        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(
                new DeleteProjectCommand(projectId, actor),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Forbidden, deleted.Kind);
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(project => project.Id == projectId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_OrgAdminWithoutOrgOwnershipIsForbidden()
    {
        var (_, projectId) = await CreateOwnedProject();
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == projectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var orgAdmin = User.Create("org-admin", "org-admin@example.test", "hash");
        _db.Users.Add(orgAdmin);
        _db.OrgMembers.Add(OrgMember.Create(orgId, orgAdmin.Id, MemberRole.Admin));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(
            ActorType.Human, orgAdmin.Id, false, null, null, null, orgId, ApiTokenCapability.None);
        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(
                new DeleteProjectCommand(projectId, actor),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Forbidden, deleted.Kind);
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(project => project.Id == projectId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_RunningWorkstationCommandReturnsConflict()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var device = DaemonDevice.Create(
            "Owner workstation", actor.UserId!.Value, "fingerprint", "token-hash", "token-prefix");
        var command = WorkstationCommand.Create(
            device.Id, WorkstationCommandKind.GitSync, "{}", projectId, actor.UserId);
        command.Claim(TimeSpan.FromMinutes(15), "daemon-instance");
        _db.DaemonDevices.Add(device);
        _db.WorkstationCommands.Add(command);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(
                new DeleteProjectCommand(projectId, actor),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Equal(WorkstationCommandStatus.Running, (await _db.WorkstationCommands
            .SingleAsync(item => item.Id == command.Id, TestContext.Current.CancellationToken)).Status);
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(project => project.Id == projectId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_TargetProjectWithRunningCommand_UsesTargetProjectScopeWhenCircuitIsBoundElsewhere()
    {
        var (actor, activeProjectId) = await CreateOwnedProject();
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == activeProjectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var targetProject = Project.Create("Second project in same organization", null, orgId);
        var device = DaemonDevice.Create(
            "Owner workstation", actor.UserId!.Value, "fingerprint-target", "token-hash-target", "token-prefix-target");
        var command = WorkstationCommand.Create(
            device.Id, WorkstationCommandKind.GitSync, "{}", targetProject.Id, actor.UserId);
        command.Claim(TimeSpan.FromMinutes(15), "daemon-instance");
        _db.Projects.Add(targetProject);
        _db.DaemonDevices.Add(device);
        _db.WorkstationCommands.Add(command);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var staleCircuitTenant = new TenantContext();
        staleCircuitTenant.Assign(activeProjectId, orgId, unscoped: false);
        using var activeProjectScope = TenantScope.EnterProjectScope(activeProjectId);
        using var activeOrgScope = TenantScope.EnterOrgScope(orgId);

        var deleted = await new DeleteProjectHandler(
                HandlerSqlite.Factory(_connection, staleCircuitTenant), _auth)
            .HandleAsync(
                new DeleteProjectCommand(targetProject.Id, actor),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Equal(WorkstationCommandStatus.Running, (await _db.WorkstationCommands.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == command.Id, TestContext.Current.CancellationToken)).Status);
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(project => project.Id == targetProject.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_ActivePipelineSessionReturnsConflict()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var task = TaskItem.Create("Active pipeline task", projectId);
        var session = PipelineSession.Create(
            task.Id, projectId, PipelineRole.Actor, "Active pipeline context.");
        session.Launch("external-session");
        _db.Tasks.Add(task);
        _db.PipelineSessions.Add(session);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(
                new DeleteProjectCommand(projectId, actor),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Equal(SessionStatus.Active, (await _db.PipelineSessions
            .SingleAsync(item => item.Id == session.Id, TestContext.Current.CancellationToken)).Status);
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(project => project.Id == projectId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_ProjectReferencedByAnotherProjectsContextReturnsConflict()
    {
        var (actor, contextProjectId) = await CreateOwnedProject();
        var orgId = await _db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == contextProjectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var repoProject = Project.Create("Context repository", null, orgId);
        _db.Projects.Add(repoProject);

        var section = ContextSection.Create(
            "architecture",
            "Repository architecture",
            "Guidance scoped to the repository.",
            contextProjectId,
            ContextScopeType.Path,
            repoId: repoProject.Id,
            path: "src",
            reviewState: ContextReviewState.Reviewed,
            updatedByType: "user",
            updatedById: actor.UserId!.Value.ToString("D"));
        _db.ContextSections.Add(section);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(repoProject.Id, actor), TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(project => project.Id == repoProject.Id, TestContext.Current.CancellationToken));
        var preserved = await _db.ContextSections.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == section.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ContextScopeType.Path, preserved.ScopeType);
        Assert.Equal(repoProject.Id, preserved.RepoId);
        Assert.Equal("src", preserved.Path);
    }

    [Fact]
    public async Task Delete_TaskReferencedByTaskScopedContextReturnsConflict()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var task = TaskItem.Create("Context-bound task", projectId);
        _db.Tasks.Add(task);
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
        _db.ContextSections.Add(section);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteTaskHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(
                new DeleteTaskCommand(new DeleteTaskRequest(task.Id), actor),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.True(await _db.Tasks.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken));
        var preserved = await _db.ContextSections.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == section.Id, TestContext.Current.CancellationToken);
        Assert.Equal(task.Id, preserved.TaskId);
        Assert.Equal(ContextScopeType.Task, preserved.ScopeType);
    }

    [Fact]
    public async Task Delete_RemovesProject()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);
        Assert.True(deleted.Success, deleted.Error);
        Assert.False(await _db.Projects.IgnoreQueryFilters().AnyAsync(p => p.Id == projectId, TestContext.Current.CancellationToken));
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
