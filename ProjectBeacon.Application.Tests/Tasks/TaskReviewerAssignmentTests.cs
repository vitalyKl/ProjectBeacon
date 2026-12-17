namespace ProjectBeacon.Application.Tests.Tasks;

using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Tasks;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Audit;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Application.Tests;

/// <summary>
/// Human reviewer assignment contract (notifications/readiness contract 2026-12-16 §10.8):
/// assignment rows are created and revoked only by Owner/Admin holders, never by self-
/// assignment, approval rights for non-admin Members exist only while an active row exists
/// and the reviewer remains a member, and the verdict gate re-evaluates the assignment on
/// every attempt. Audit events are written on the same unit of work as the row change.
/// </summary>
public sealed class TaskReviewerAssignmentTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _orgId;
    private readonly Guid _projectId;
    private readonly Guid _ownerId;
    private readonly Guid _memberId;
    private readonly Guid _outsiderId;
    private readonly Guid _taskId;

    public TaskReviewerAssignmentTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var org = Org.Create("Assignment Org");
        _db.Orgs.Add(org);
        _db.SaveChanges();
        _orgId = org.Id;

        var project = Project.Create("Assignment Project", "Original description", org.Id);
        _db.Projects.Add(project);
        _db.SaveChanges();
        _projectId = project.Id;

        _ownerId = SeedUser("assignment-owner");
        _memberId = SeedUser("assignment-member");
        _outsiderId = SeedUser("assignment-outsider");
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _ownerId, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _memberId, MemberRole.Member));

        var task = TaskItem.Create("Reviewer assignment task", _projectId);
        _db.Tasks.Add(task);
        _db.SaveChanges();
        _taskId = task.Id;
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Assign_OnlyOwnerAdmin_CreatesRowAndAudit()
    {
        var handler = new AssignTaskReviewerHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService(), new EfAuditWriter());

        var asMember = await handler.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_memberId)),
            TestContext.Current.CancellationToken);
        Assert.False(asMember.Success);

        var result = await handler.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        Assert.Equal(_memberId, result.Value!.ReviewerUserId);
        Assert.Equal(_ownerId, result.Value.AssignedByUserId);
        Assert.Null(result.Value.RevokedAt);

        Assert.Single(await _db.TaskReviewerAssignments.AsNoTracking().ToListAsync(
            TestContext.Current.CancellationToken));
        Assert.NotEmpty(await _db.AuditEvents.AsNoTracking()
            .Where(audit => audit.Action == "task.reviewer.assigned")
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)] // self-assignment
    [InlineData(true)]  // reviewer outside the project
    public async Task Assign_InvalidReviewer_StagesNothing(bool self)
    {
        var handler = new AssignTaskReviewerHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService(), new EfAuditWriter());

        var result = await handler.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, self ? _ownerId : _outsiderId),
                Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Empty(await _db.TaskReviewerAssignments.AsNoTracking().ToListAsync(
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Assign_Twice_RevokedThenReassigned_KeepsOneActiveRow()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var assign = new AssignTaskReviewerHandler(factory, new AuthorizationService(), new EfAuditWriter());
        var revoke = new RevokeTaskReviewerHandler(factory, new AuthorizationService(), new EfAuditWriter());

        var first = await assign.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        var duplicate = await assign.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.False(duplicate.Success);

        var revoked = await revoke.HandleAsync(
            new RevokeTaskReviewerCommand(
                new RevokeTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.True(revoked.Success, revoked.Error);
        Assert.NotNull(revoked.Value!.RevokedAt);

        var second = await assign.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.True(second.Success, second.Error);

        var rows = await _db.TaskReviewerAssignments.AsNoTracking()
            .Where(assignment => assignment.TaskId == _taskId)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, assignment => assignment.IsActive);
    }

    [Fact]
    public async Task Revoke_OnlyOwnerAdmin_LapsesRight()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var assign = new AssignTaskReviewerHandler(factory, new AuthorizationService(), new EfAuditWriter());
        var revoke = new RevokeTaskReviewerHandler(factory, new AuthorizationService(), new EfAuditWriter());
        await assign.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);

        var asMember = await revoke.HandleAsync(
            new RevokeTaskReviewerCommand(
                new RevokeTaskReviewerRequest(_taskId, _memberId), Actor(_memberId)),
            TestContext.Current.CancellationToken);
        Assert.False(asMember.Success);

        var asOwner = await revoke.HandleAsync(
            new RevokeTaskReviewerCommand(
                new RevokeTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.True(asOwner.Success, asOwner.Error);

        var gate = await PipelineExecutionAuthorization.CanSubmitReviewVerdictAsync(
            _db, new AuthorizationService(), Actor(_memberId), Task(),
            TestContext.Current.CancellationToken);
        Assert.False(gate.Success);

        Assert.NotEmpty(await _db.AuditEvents.AsNoTracking()
            .Where(audit => audit.Action == "task.reviewer.revoked")
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task VerdictGate_AssignmentGrantsRightOnlyWhileActiveAndMember()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var assign = new AssignTaskReviewerHandler(factory, new AuthorizationService(), new EfAuditWriter());
        var revoke = new RevokeTaskReviewerHandler(factory, new AuthorizationService(), new EfAuditWriter());

        var unassigned = await PipelineExecutionAuthorization.CanSubmitReviewVerdictAsync(
            _db, new AuthorizationService(), Actor(_memberId), Task(),
            TestContext.Current.CancellationToken);
        Assert.False(unassigned.Success);

        var owner = await PipelineExecutionAuthorization.CanSubmitReviewVerdictAsync(
            _db, new AuthorizationService(), Actor(_ownerId), Task(),
            TestContext.Current.CancellationToken);
        Assert.True(owner.Success, owner.Error);

        await assign.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        var assigned = await PipelineExecutionAuthorization.CanSubmitReviewVerdictAsync(
            _db, new AuthorizationService(), Actor(_memberId), Task(),
            TestContext.Current.CancellationToken);
        Assert.True(assigned.Success, assigned.Error);

        // Losing membership lapses the right even without an explicit revocation.
        _db.ProjectMembers.Remove(await _db.ProjectMembers.SingleAsync(
            member => member.ProjectId == _projectId && member.UserId == _memberId,
            TestContext.Current.CancellationToken));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var lapsed = await PipelineExecutionAuthorization.CanSubmitReviewVerdictAsync(
            _db, new AuthorizationService(), Actor(_memberId), Task(),
            TestContext.Current.CancellationToken);
        Assert.False(lapsed.Success);

        await revoke.HandleAsync(
            new RevokeTaskReviewerCommand(
                new RevokeTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        var revoked = await PipelineExecutionAuthorization.CanSubmitReviewVerdictAsync(
            _db, new AuthorizationService(), Actor(_memberId), Task(),
            TestContext.Current.CancellationToken);
        Assert.False(revoked.Success);
    }

    [Fact]
    public async Task List_ShowsRowsToProjectReaders_AndNothingToOutsiders()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var assign = new AssignTaskReviewerHandler(factory, new AuthorizationService());
        await assign.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);

        var memberView = await new ListTaskReviewerAssignmentsHandler(
            factory, new AuthorizationService()).HandleAsync(
            new ListTaskReviewerAssignmentsQuery(Actor(_memberId), _taskId),
            TestContext.Current.CancellationToken);
        Assert.Single(memberView);
        Assert.Equal(_memberId, memberView[0].ReviewerUserId);
        Assert.Equal("assignment-member", memberView[0].ReviewerLogin);

        var outsiderView = await new ListTaskReviewerAssignmentsHandler(
            factory, new AuthorizationService()).HandleAsync(
            new ListTaskReviewerAssignmentsQuery(Actor(_outsiderId), _taskId),
            TestContext.Current.CancellationToken);
        Assert.Empty(outsiderView);
    }

    [Fact]
    public async Task Permissions_TaskScopedVerdictAffordanceFollowsTheAssignment()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var permissions = new GetTaskDetailPermissionsHandler(factory, new AuthorizationService());
        var assign = new AssignTaskReviewerHandler(factory, new AuthorizationService());

        var unassigned = await permissions.HandleAsync(
            new GetTaskDetailPermissionsQuery(_projectId, Actor(_memberId), _taskId),
            TestContext.Current.CancellationToken);
        Assert.True(unassigned.Success, unassigned.Error);
        Assert.False(unassigned.Value!.CanSubmitReviewVerdict);

        await assign.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        var assigned = await permissions.HandleAsync(
            new GetTaskDetailPermissionsQuery(_projectId, Actor(_memberId), _taskId),
            TestContext.Current.CancellationToken);
        Assert.True(assigned.Success, assigned.Error);
        Assert.True(assigned.Value!.CanSubmitReviewVerdict);

        var owner = await permissions.HandleAsync(
            new GetTaskDetailPermissionsQuery(_projectId, Actor(_ownerId), _taskId),
            TestContext.Current.CancellationToken);
        Assert.True(owner.Success, owner.Error);
        Assert.True(owner.Value!.CanSubmitReviewVerdict);

        // Without a task id the affordance stays the project-level Owner/Admin gate.
        var projectLevel = await permissions.HandleAsync(
            new GetTaskDetailPermissionsQuery(_projectId, Actor(_memberId)),
            TestContext.Current.CancellationToken);
        Assert.True(projectLevel.Success, projectLevel.Error);
        Assert.False(projectLevel.Value!.CanSubmitReviewVerdict);
    }

    [Fact]
    public async Task Assign_UniqueViolationAtSave_ReturnsRetryableFailureAndStagesNoAudit()
    {
        // A unique violation arriving at save time (a rival commit between the active
        // check and the save) must convert into a Result rejection, not escape the
        // handler; with no rival row visible the rejection stays retryable. The trigger
        // carries the provider's unique-violation text so the filter classifies it.
        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TRIGGER trg_reviewer_assign_race
            BEFORE INSERT ON "TaskReviewerAssignments"
            BEGIN
                SELECT RAISE(ABORT, 'UNIQUE constraint failed: TaskReviewerAssignments.TaskId, TaskReviewerAssignments.ReviewerUserId');
            END;
            """,
            TestContext.Current.CancellationToken);

        var handler = new AssignTaskReviewerHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService(), new EfAuditWriter());
        var result = await handler.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Contains("conflicted", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _db.AuditEvents.AsNoTracking().ToListAsync(
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Assign_NonUniqueSaveFailure_StaysContainedAsRetryableRejection()
    {
        // A concurrent task deletion (cascade FK) or a provider fault arrives as a
        // non-unique DbUpdateException; the handler must contain it as a retryable
        // rejection instead of tearing down the caller's circuit.
        await _db.Database.ExecuteSqlRawAsync(
            """
            CREATE TRIGGER trg_reviewer_assign_fk
            BEFORE INSERT ON "TaskReviewerAssignments"
            BEGIN
                SELECT RAISE(ABORT, 'violates foreign key constraint');
            END;
            """,
            TestContext.Current.CancellationToken);

        var handler = new AssignTaskReviewerHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService(), new EfAuditWriter());
        var result = await handler.HandleAsync(
            new AssignTaskReviewerCommand(
                new AssignTaskReviewerRequest(_taskId, _memberId), Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Contains("try again", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ActiveAssignmentIndex_AdmitsOnlyOneRowPerTaskReviewerPair()
    {
        // Pins the partial unique index behind the race conversion: a second active row
        // for the same pair fails at the database even when the handler check is bypassed.
        var factory = HandlerSqlite.Factory(_connection);
        await using (var first = factory.CreateDbContext())
        {
            first.TaskReviewerAssignments.Add(
                TaskReviewerAssignment.Create(
                    _taskId, _projectId, _memberId, _ownerId, DateTime.UtcNow));
            await first.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var second = factory.CreateDbContext();
        second.TaskReviewerAssignments.Add(
            TaskReviewerAssignment.Create(
                _taskId, _projectId, _memberId, _ownerId, DateTime.UtcNow));
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            second.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    private TaskItem Task() => _db.Tasks.Single(row => row.Id == _taskId);

    private Guid SeedUser(string login)
    {
        var user = User.Create(login, $"{login}@beacon.local", "hash");
        _db.Users.Add(user);
        _db.SaveChanges();
        return user.Id;
    }

    private static ActorContext Actor(Guid userId) =>
        new(ActorType.Human, userId, false, null, null, null, null, ApiTokenCapability.None);
}