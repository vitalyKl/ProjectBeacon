namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Entitlements;
using Application.Identity;
using Application.Persistence;
using Application.Projects;
using System.Text.Json;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Roadmap;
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
        Assert.Contains("queued or running work on a workstation", deleted.Error);
        Assert.True(await _db.Projects.IgnoreQueryFilters().AnyAsync(
            project => project.Id == projectId,
            TestContext.Current.CancellationToken));
        Assert.Equal(running ? WorkstationCommandStatus.Running : WorkstationCommandStatus.Pending,
            (await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == command.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Delete_RetainsProjectDataForThirtyDaysAndRestoreDoesNotReviveCredentials()
    {
        var (actor, projectId) = await CreateOwnedProject();
        var release = Release.Create("v1 release", null, projectId, "1.0.0", "main", 1);
        _db.Releases.Add(release);

        var device = DaemonDevice.Create(
            "retained-runtime",
            actor.UserId!.Value,
            "fp-" + Guid.NewGuid().ToString("N"),
            "secret-hash",
            "bcd_" + Guid.NewGuid().ToString("N"));
        device.Heartbeat("{}", """{"agentRuntime":"native"}""");
        _db.DaemonDevices.Add(device);
        var runtime = ProjectRuntime.Create(projectId, device.Id, Path.GetTempPath());
        _db.ProjectRuntimes.Add(runtime);

        var token = ApiToken.Create(
            "project-token",
            "hash-" + Guid.NewGuid().ToString("N"),
            "bcn_test",
            projectId,
            ApiTokenCapability.TaskRead,
            null,
            null);
        _db.ApiTokens.Add(token);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var deleted = await new DeleteProjectHandler(HandlerSqlite.Factory(_connection), _auth)
            .HandleAsync(new DeleteProjectCommand(projectId, actor), TestContext.Current.CancellationToken);
        Assert.True(deleted.Success, deleted.Error);

        _db.ChangeTracker.Clear();
        var project = await _db.Projects.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(p => p.Id == projectId, TestContext.Current.CancellationToken);
        Assert.NotNull(project.DeletedAt);
        Assert.NotNull(project.PurgeAfter);
        Assert.InRange(project.PurgeAfter!.Value - project.DeletedAt!.Value,
            TimeSpan.FromDays(30) - TimeSpan.FromSeconds(1),
            TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1));
        Assert.False(await _db.Projects.AnyAsync(p => p.Id == projectId, TestContext.Current.CancellationToken));
        Assert.True(await _db.Releases.IgnoreQueryFilters().AnyAsync(
            item => item.Id == release.Id, TestContext.Current.CancellationToken));
        Assert.True(await _db.ProjectRuntimes.IgnoreQueryFilters().AnyAsync(
            item => item.Id == runtime.Id, TestContext.Current.CancellationToken));
        var revokedToken = await _db.ApiTokens.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(item => item.Id == token.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(revokedToken.RevokedAt);

        var restored = await new RestoreProjectHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new RestoreProjectCommand(projectId, actor), TestContext.Current.CancellationToken);
        Assert.True(restored.Success, restored.Error);

        _db.ChangeTracker.Clear();
        var restoredProject = await _db.Projects.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(item => item.Id == projectId, TestContext.Current.CancellationToken);
        Assert.Null(restoredProject.DeletedAt);
        Assert.True(await _db.Releases.IgnoreQueryFilters().AnyAsync(
            item => item.Id == release.Id, TestContext.Current.CancellationToken));
        Assert.True(await _db.ProjectRuntimes.IgnoreQueryFilters().AnyAsync(
            item => item.Id == runtime.Id, TestContext.Current.CancellationToken));
        var stillRevoked = await _db.ApiTokens.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(item => item.Id == token.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(stillRevoked.RevokedAt);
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
