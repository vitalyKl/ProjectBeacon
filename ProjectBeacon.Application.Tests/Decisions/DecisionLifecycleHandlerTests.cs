namespace ProjectBeacon.Application.Tests;

using Domain.Entities.Context;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Common;
using Application.Authorization;
using Application.Common;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Application.Decisions;

public sealed class DecisionLifecycleHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _projectId;
    private readonly Guid _userId;

    public DecisionLifecycleHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
        var org = Org.Create("Org");
        _db.Orgs.Add(org);
        _db.SaveChanges();
        var project = Project.Create("P", null, org.Id);
        _db.Projects.Add(project);
        _db.SaveChanges();
        _projectId = project.Id;
        var user = User.Create("decision-owner", "decision-owner@beacon.local", "hash");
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
    public async Task Propose_IsIdempotentAndNeverAcceptsDecision()
    {
        var handler = new CreateDecisionHandler(HandlerSqlite.Factory(_connection));
        var request = new CreateDecisionRequest(
            _projectId, "Use a review gate", "Human-owned knowledge", "Keep Proposed until reviewed", null, HumanActor());

        var first = await handler.HandleProposalAsync(request, TestContext.Current.CancellationToken);
        var retry = await handler.HandleProposalAsync(request, TestContext.Current.CancellationToken);

        Assert.True(first.Success, first.Error);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(first.Value!.Id, retry.Value!.Id);
        Assert.Equal(DecisionStatus.Proposed, retry.Value.Status);
        Assert.Equal(1, await _db.Decisions.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await _db.ContentVersions.CountAsync(
            v => v.TargetKind == ContentTargetKind.Decision && v.TargetId == retry.Value.Id,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DecisionProposals_RequireProjectMemberOrBoundContextReadToken()
    {
        var handler = new CreateDecisionHandler(HandlerSqlite.Factory(_connection));
        var outsider = new ActorContext(
            ActorType.Human, Guid.NewGuid(), false, null, null, _projectId, null, ApiTokenCapability.None);
        var outsiderResult = await handler.HandleProposalAsync(
            new CreateDecisionRequest(_projectId, "Outsider", "ctx", "body", null, outsider),
            TestContext.Current.CancellationToken);
        Assert.False(outsiderResult.Success);
        Assert.Equal(ErrorKind.Forbidden, outsiderResult.Kind);

        var unboundToken = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            Guid.NewGuid(), null, ApiTokenCapability.ContextRead);
        var unboundResult = await handler.HandleProposalAsync(
            new CreateDecisionRequest(_projectId, "Unbound", "ctx", "body", null, unboundToken),
            TestContext.Current.CancellationToken);
        Assert.False(unboundResult.Success);
        Assert.Equal(ErrorKind.Forbidden, unboundResult.Kind);

        var tokenWithoutCapability = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.TaskRead);
        var capabilityResult = await handler.HandleProposalAsync(
            new CreateDecisionRequest(_projectId, "Wrong capability", "ctx", "body", null, tokenWithoutCapability),
            TestContext.Current.CancellationToken);
        Assert.False(capabilityResult.Success);
        Assert.Equal(ErrorKind.Forbidden, capabilityResult.Kind);

        var manualProjectToken = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.ContextRead);
        var manualResult = await handler.HandleProposalAsync(
            new CreateDecisionRequest(_projectId, "Manual token", "ctx", "body", null, manualProjectToken),
            TestContext.Current.CancellationToken);
        Assert.False(manualResult.Success);
        Assert.Equal(ErrorKind.Forbidden, manualResult.Kind);

        var task = TaskItem.Create("Review proposed decisions.", _projectId);
        _db.Tasks.Add(task);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var subtask = Subtask.Create(
            "Propose a decision.",
            task.Id,
            _projectId,
            allowedMcpTools: [McpToolNames.DecisionPropose],
            profileKey: "knowledge-curator");
        subtask.Start();
        _db.Subtasks.Add(subtask);
        var session = PipelineSession.Create(
            task.Id, _projectId, PipelineRole.Actor, "Decision proposal session.", subtask.Id);
        session.Launch();
        _db.PipelineSessions.Add(session);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var agent = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, HarnessApiTokenCapabilities.Pipeline,
            null, PipelineRole.Actor, task.Id, subtask.Id, session.Id);
        var accepted = await handler.HandleProposalAsync(
            new CreateDecisionRequest(_projectId, "Bound Actor", "ctx", "body", null, agent),
            TestContext.Current.CancellationToken);
        Assert.True(accepted.Success, accepted.Error);
        Assert.Equal(DecisionStatus.Proposed, accepted.Value!.Status);
    }

    [Fact]
    public async Task List_RequiresProjectMembershipOrBoundContextReadToken()
    {
        var created = await new CreateDecisionHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new CreateDecisionRequest(
                _projectId, "Visible decision", "ctx", "body", null, HumanActor()),
                TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var handler = new ListDecisionsHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());

        var outsider = new ActorContext(
            ActorType.Human, Guid.NewGuid(), false, null, null,
            _projectId, null, ApiTokenCapability.None);
        var denied = await handler.HandleAsync(
            _projectId, outsider, TestContext.Current.CancellationToken);
        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Forbidden, denied.Kind);

        var tokenWithoutCapability = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.TaskRead);
        var tokenDenied = await handler.HandleAsync(
            _projectId, tokenWithoutCapability, TestContext.Current.CancellationToken);
        Assert.False(tokenDenied.Success);
        Assert.Equal(ErrorKind.Forbidden, tokenDenied.Kind);

        var contextReadToken = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.ContextRead);
        var tokenAllowed = await handler.HandleAsync(
            _projectId, contextReadToken, TestContext.Current.CancellationToken);
        Assert.True(tokenAllowed.Success, tokenAllowed.Error);
        Assert.Single(tokenAllowed.Value!);
    }

    [Fact]
    public async Task Accept_Then_Supersede_And_Deprecate()
    {
        var create = new CreateDecisionHandler(HandlerSqlite.Factory(_connection));
        var first = await create.HandleAsync(new CreateDecisionRequest(_projectId, "A", "ctx", "body A", "c", HumanActor()), TestContext.Current.CancellationToken);
        var second = await create.HandleAsync(new CreateDecisionRequest(_projectId, "B", "ctx", "body B", null, HumanActor()), TestContext.Current.CancellationToken);
        Assert.True(first.Success);
        Assert.True(second.Success);

        var accept = new AcceptDecisionHandler(HandlerSqlite.Factory(_connection), new AuthorizationService());
        var accepted = await accept.HandleAsync(_projectId, first.Value!.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.Equal(DecisionStatus.Accepted, accepted.Value!.Status);
        Assert.Equal(2, accepted.Value.Revision);

        var supersede = new SupersedeDecisionHandler(HandlerSqlite.Factory(_connection), new AuthorizationService());
        var replaced = await supersede.HandleAsync(_projectId, first.Value.Id, second.Value!.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.True(replaced.Success, replaced.Error);
        Assert.Equal(DecisionStatus.Superseded, replaced.Value!.Status);
        Assert.Equal(3, replaced.Value.Revision);

        var deprecate = new DeprecateDecisionHandler(HandlerSqlite.Factory(_connection), new AuthorizationService());
        var deprecated = await deprecate.HandleAsync(_projectId, second.Value.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.True(deprecated.Success, deprecated.Error);
        Assert.Equal(DecisionStatus.Deprecated, deprecated.Value!.Status);
        Assert.Equal(2, deprecated.Value.Revision);

        var firstHistory = await _db.ContentVersions
            .Where(item => item.TargetKind == ContentTargetKind.Decision && item.TargetId == first.Value.Id)
            .OrderBy(item => item.Revision)
            .Select(item => item.Revision)
            .ToArrayAsync(TestContext.Current.CancellationToken);
        var secondHistory = await _db.ContentVersions
            .Where(item => item.TargetKind == ContentTargetKind.Decision && item.TargetId == second.Value.Id)
            .OrderBy(item => item.Revision)
            .Select(item => item.Revision)
            .ToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 1, 2, 3 }, firstHistory);
        Assert.Equal(new[] { 1, 2 }, secondHistory);
    }

    [Fact]
    public async Task ProjectMemberCannotAcceptOrDeprecateDecision()
    {
        var member = User.Create("decision-member", "decision-member@beacon.local", "hash");
        _db.Users.Add(member);
        _db.SaveChanges();
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, member.Id, MemberRole.Member));
        _db.SaveChanges();
        var actor = new ActorContext(
            ActorType.Human, member.Id, false, null, null, _projectId, null, ApiTokenCapability.None);
        var decision = await new CreateDecisionHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new CreateDecisionRequest(_projectId, "Member proposal", "ctx", "body", null, actor),
                TestContext.Current.CancellationToken);
        Assert.True(decision.Success, decision.Error);
        var factory = HandlerSqlite.Factory(_connection);

        var accept = await new AcceptDecisionHandler(factory, new AuthorizationService())
            .HandleAsync(_projectId, decision.Value!.Id, actor, TestContext.Current.CancellationToken);
        Assert.False(accept.Success);
        Assert.Equal(ErrorKind.Forbidden, accept.Kind);

        var deprecate = await new DeprecateDecisionHandler(factory, new AuthorizationService())
            .HandleAsync(_projectId, decision.Value.Id, actor, TestContext.Current.CancellationToken);
        Assert.False(deprecate.Success);
        Assert.Equal(ErrorKind.Forbidden, deprecate.Kind);

        Assert.Equal(DecisionStatus.Proposed,
            (await _db.Decisions.SingleAsync(item => item.Id == decision.Value.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task DecisionMutations_AreBoundToAuthorizedRouteProject()
    {
        var orgId = await _db.Projects
            .Where(item => item.Id == _projectId)
            .Select(item => item.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var otherProject = Project.Create("Other project", null, orgId);
        var foreignDecision = Decision.Create(
            "Foreign decision", "Other project context", "Do not expose or mutate through the route project.",
            otherProject.Id);
        var localDecision = Decision.Create(
            "Local accepted decision", "Local project context", "A locally authorized decision.",
            _projectId);
        localDecision.Accept();
        var replacement = Decision.Create(
            "Foreign replacement", "Other project context", "Must not be used by the local project.",
            otherProject.Id);
        _db.Projects.Add(otherProject);
        _db.Decisions.AddRange(foreignDecision, localDecision, replacement);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var factory = HandlerSqlite.Factory(_connection);
        var accept = new AcceptDecisionHandler(factory, new AuthorizationService());
        var deprecate = new DeprecateDecisionHandler(factory, new AuthorizationService());
        var supersede = new SupersedeDecisionHandler(factory, new AuthorizationService());

        var foreignAccept = await accept.HandleAsync(
            _projectId, foreignDecision.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.False(foreignAccept.Success);
        Assert.Equal(ErrorKind.NotFound, foreignAccept.Kind);

        var foreignDeprecate = await deprecate.HandleAsync(
            _projectId, foreignDecision.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.False(foreignDeprecate.Success);
        Assert.Equal(ErrorKind.NotFound, foreignDeprecate.Kind);

        var foreignReplacement = await supersede.HandleAsync(
            _projectId, localDecision.Id, replacement.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.False(foreignReplacement.Success);
        Assert.Equal(ErrorKind.NotFound, foreignReplacement.Kind);

        var outsiderRoute = await accept.HandleAsync(
            otherProject.Id, localDecision.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.False(outsiderRoute.Success);
        Assert.Equal(ErrorKind.Forbidden, outsiderRoute.Kind);

        Assert.Equal(DecisionStatus.Proposed,
            await _db.Decisions.Where(item => item.Id == foreignDecision.Id)
                .Select(item => item.Status).SingleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(DecisionStatus.Accepted,
            await _db.Decisions.Where(item => item.Id == localDecision.Id)
                .Select(item => item.Status).SingleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(DecisionStatus.Proposed,
            await _db.Decisions.Where(item => item.Id == replacement.Id)
                .Select(item => item.Status).SingleAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Supersede_Proposed_Fails()
    {
        var create = new CreateDecisionHandler(HandlerSqlite.Factory(_connection));
        var first = await create.HandleAsync(new CreateDecisionRequest(_projectId, "A", "ctx", "body A", null, HumanActor()), TestContext.Current.CancellationToken);
        var second = await create.HandleAsync(new CreateDecisionRequest(_projectId, "B", "ctx", "body B", null, HumanActor()), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        var supersede = new SupersedeDecisionHandler(HandlerSqlite.Factory(_connection), new AuthorizationService());
        var result = await supersede.HandleAsync(_projectId, first.Value!.Id, second.Value!.Id, HumanActor(), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
    }
}
