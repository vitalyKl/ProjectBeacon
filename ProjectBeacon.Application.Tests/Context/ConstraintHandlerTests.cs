namespace ProjectBeacon.Application.Tests;

using Application.Context;
using Application.Authorization;
using Application.Common;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Common;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class ConstraintHandlerTests : IDisposable
{
    private readonly BeaconDbContext _db;
    private readonly SqliteConnection _connection;
    private readonly IDisposable _unscoped;
    private readonly Guid _projectId;
    private readonly Guid _userId;

    public ConstraintHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
        var org = Org.Create("Org");
        _db.Orgs.Add(org);
        _db.SaveChanges();
        var project = Project.Create("P", null, org.Id);
        _db.Projects.Add(project);
        _db.SaveChanges();
        _projectId = project.Id;
        var user = User.Create("constraint-owner", "constraint-owner@beacon.local", "hash");
        _db.Users.Add(user);
        _db.SaveChanges();
        _userId = user.Id;
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _userId, MemberRole.Owner));
        _db.SaveChanges();
    }

    private ActorContext HumanActor() =>
        new(ActorType.Human, _userId, false, null, null, _projectId, null, ApiTokenCapability.None);

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Propose_IsIdempotentAndNeverActivatesConstraint()
    {
        var handler = new CreateConstraintHandler(HandlerSqlite.Factory(_connection));
        var request = new CreateConstraintRequest(_projectId, "Agents may only propose constraints", ConstraintKind.Must, HumanActor());

        var first = await handler.HandleProposalAsync(request, HumanActor(), TestContext.Current.CancellationToken);
        var retry = await handler.HandleProposalAsync(request, HumanActor(), TestContext.Current.CancellationToken);

        Assert.True(first.Success, first.Error);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(first.Value!.Id, retry.Value!.Id);
        Assert.Equal(ConstraintStatus.Proposed, retry.Value.Status);
        Assert.Equal(1, await _db.Constraints.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await _db.ContentVersions.CountAsync(
            v => v.TargetKind == ContentTargetKind.Constraint && v.TargetId == retry.Value.Id,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ConstraintProposals_RequireProjectMemberOrActiveTaskBoundActorSession()
    {
        var handler = new CreateConstraintHandler(HandlerSqlite.Factory(_connection));
        var outsider = new ActorContext(
            ActorType.Human, Guid.NewGuid(), false, null, null, _projectId, null, ApiTokenCapability.None);
        var outsiderResult = await handler.HandleProposalAsync(
            new CreateConstraintRequest(_projectId, "Outsider rule", ConstraintKind.Must, outsider),
            outsider, TestContext.Current.CancellationToken);
        Assert.False(outsiderResult.Success);
        Assert.Equal(ErrorKind.Forbidden, outsiderResult.Kind);

        var unboundToken = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            Guid.NewGuid(), null, ApiTokenCapability.ContextRead);
        var unboundResult = await handler.HandleProposalAsync(
            new CreateConstraintRequest(_projectId, "Unbound rule", ConstraintKind.Must, unboundToken),
            unboundToken, TestContext.Current.CancellationToken);
        Assert.False(unboundResult.Success);
        Assert.Equal(ErrorKind.Forbidden, unboundResult.Kind);

        var tokenWithoutCapability = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.TaskRead);
        var capabilityResult = await handler.HandleProposalAsync(
            new CreateConstraintRequest(_projectId, "Wrong capability rule", ConstraintKind.Must, tokenWithoutCapability),
            tokenWithoutCapability, TestContext.Current.CancellationToken);
        Assert.False(capabilityResult.Success);
        Assert.Equal(ErrorKind.Forbidden, capabilityResult.Kind);

        // A project-bound token with broad capabilities is still not an Actor harness.
        // Agent proposals require a server-pinned task/subtask/session context.
        var manualProjectToken = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.ContextRead | ApiTokenCapability.SessionDrive);
        var rejectedAgent = await handler.HandleProposalAsync(
            new CreateConstraintRequest(_projectId, "Unscoped Actor rule", ConstraintKind.Must, manualProjectToken),
            manualProjectToken, TestContext.Current.CancellationToken);
        Assert.False(rejectedAgent.Success);
        Assert.Equal(ErrorKind.Forbidden, rejectedAgent.Kind);

        var task = TaskItem.Create("Review project constraints.", _projectId);
        _db.Tasks.Add(task);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var subtask = Subtask.Create(
            "Propose a constraint.",
            task.Id,
            _projectId,
            allowedMcpTools: [McpToolNames.ConstraintPropose],
            profileKey: "knowledge-curator");
        subtask.Start();
        _db.Subtasks.Add(subtask);
        var session = PipelineSession.Create(
            task.Id, _projectId, PipelineRole.Actor, "Constraint proposal session.", subtask.Id);
        session.Launch();
        _db.PipelineSessions.Add(session);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, HarnessApiTokenCapabilities.Pipeline,
            null, PipelineRole.Actor, task.Id, subtask.Id, session.Id);
        var accepted = await handler.HandleProposalAsync(
            new CreateConstraintRequest(_projectId, "Bound Actor rule", ConstraintKind.Must, actor),
            actor, TestContext.Current.CancellationToken);
        Assert.True(accepted.Success, accepted.Error);
        Assert.Equal(ConstraintStatus.Proposed, accepted.Value!.Status);
    }

    [Fact]
    public async Task ProjectMemberCannotActivateOrRejectProposedConstraint()
    {
        var member = User.Create("constraint-member", "constraint-member@beacon.local", "hash");
        _db.Users.Add(member);
        _db.SaveChanges();
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, member.Id, MemberRole.Member));
        _db.SaveChanges();

        var actor = new ActorContext(
            ActorType.Human, member.Id, false, null, null, _projectId, null, ApiTokenCapability.None);
        var created = await new CreateConstraintHandler(HandlerSqlite.Factory(_connection)).HandleAsync(
            new CreateConstraintRequest(_projectId, "Owner approval required.", ConstraintKind.Must, actor),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        var factory = HandlerSqlite.Factory(_connection);

        var activate = await new ActivateConstraintHandler(factory, new AuthorizationService())
            .HandleAsync(_projectId, created.Value!.Id, actor, TestContext.Current.CancellationToken);
        Assert.False(activate.Success);
        Assert.Equal(ErrorKind.Forbidden, activate.Kind);

        var reject = await new RejectConstraintHandler(factory, new AuthorizationService())
            .HandleAsync(_projectId, created.Value.Id, actor, TestContext.Current.CancellationToken);
        Assert.False(reject.Success);
        Assert.Equal(ErrorKind.Forbidden, reject.Kind);

        Assert.Equal(ConstraintStatus.Proposed,
            (await _db.Constraints.SingleAsync(item => item.Id == created.Value.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task ConstraintGovernance_IsBoundToAuthorizedRouteProject()
    {
        var orgId = await _db.Projects
            .Where(item => item.Id == _projectId)
            .Select(item => item.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var otherProject = Project.Create("Other project", null, orgId);
        var foreignConstraint = Domain.Entities.Context.Constraint.Create(
            "Foreign project constraint", ConstraintKind.Must, otherProject.Id);
        var localConstraint = Domain.Entities.Context.Constraint.Create(
            "Local project constraint", ConstraintKind.Must, _projectId);
        _db.Projects.Add(otherProject);
        _db.Constraints.AddRange(foreignConstraint, localConstraint);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var factory = HandlerSqlite.Factory(_connection);
        var activate = new ActivateConstraintHandler(factory, new AuthorizationService());
        var reject = new RejectConstraintHandler(factory, new AuthorizationService());

        var foreignActivate = await activate.HandleAsync(
            _projectId, foreignConstraint.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.False(foreignActivate.Success);
        Assert.Equal(ErrorKind.NotFound, foreignActivate.Kind);

        var foreignReject = await reject.HandleAsync(
            _projectId, foreignConstraint.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.False(foreignReject.Success);
        Assert.Equal(ErrorKind.NotFound, foreignReject.Kind);

        var unauthorizedRoute = await activate.HandleAsync(
            otherProject.Id, localConstraint.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.False(unauthorizedRoute.Success);
        Assert.Equal(ErrorKind.Forbidden, unauthorizedRoute.Kind);

        Assert.Equal(ConstraintStatus.Proposed,
            await _db.Constraints.Where(item => item.Id == foreignConstraint.Id)
                .Select(item => item.Status).SingleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(ConstraintStatus.Proposed,
            await _db.Constraints.Where(item => item.Id == localConstraint.Id)
                .Select(item => item.Status).SingleAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Activate_ThenReject_UpdatesStatus()
    {
        var created = await new CreateConstraintHandler(HandlerSqlite.Factory(_connection)).HandleAsync(
            new CreateConstraintRequest(_projectId, "must ship tests", ConstraintKind.Must, HumanActor()), TestContext.Current.CancellationToken);
        Assert.True(created.Success);
        Assert.Equal(ConstraintStatus.Proposed, created.Value!.Status);

        var activated = await new ActivateConstraintHandler(HandlerSqlite.Factory(_connection), new AuthorizationService()).HandleAsync(_projectId, created.Value!.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.True(activated.Success);
        Assert.Equal(ConstraintStatus.Active, activated.Value!.Status);
        Assert.Equal(2, activated.Value.Revision);

        var rejected = await new RejectConstraintHandler(HandlerSqlite.Factory(_connection), new AuthorizationService()).HandleAsync(_projectId, created.Value!.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.True(rejected.Success);
        Assert.Equal(ConstraintStatus.Rejected, rejected.Value!.Status);
        Assert.Equal(3, rejected.Value.Revision);

        var history = await _db.ContentVersions
            .Where(item => item.TargetKind == ContentTargetKind.Constraint && item.TargetId == created.Value.Id)
            .OrderBy(item => item.Revision)
            .Select(item => item.Revision)
            .ToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 1, 2, 3 }, history);
    }
}
