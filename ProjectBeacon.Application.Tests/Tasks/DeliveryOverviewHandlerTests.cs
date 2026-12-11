namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Tasks;
using Domain.Entities.Devices;
using Domain.Entities.Evals;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class DeliveryOverviewHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _projectId;
    private readonly Guid _ownerId;
    private readonly ActorContext _ownerActor;

    public DeliveryOverviewHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
        var org = Org.Create("Delivery overview");
        var owner = User.Create(
            "delivery-owner",
            $"delivery-owner-{Guid.NewGuid():N}@example.test",
            "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(owner);
        _db.SaveChanges();

        var project = Project.Create("Delivery project", null, org.Id);
        _db.Projects.Add(project);
        _db.SaveChanges();
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
        _db.SaveChanges();

        _projectId = project.Id;
        _ownerId = owner.Id;
        _ownerActor = new ActorContext(
            ActorType.Human, owner.Id, false, null, null, project.Id, org.Id,
            ApiTokenCapability.None);
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task OverviewLinksOnlyTheExactLatestReviewAndRemoteMergeProof()
    {
        var task = await SeedClosedTaskWithRemoteProofAsync(useExactSourceSha: true);

        var result = await new GetDeliveryOverviewHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(
                new GetDeliveryOverviewCommand(
                    new GetDeliveryOverviewRequest(_projectId),
                    _ownerActor),
                TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var overview = result.Value!;
        var row = Assert.Single(overview.Tasks);
        Assert.Equal(task.Id, row.TaskId);
        Assert.Equal($"beacon/task/{task.Id:N}", row.TaskBranch);
        Assert.NotNull(row.Review);
        Assert.True(row.Review!.IsLandingProof);
        Assert.Equal(new string('1', 40), row.Review.SourceSha);
        Assert.NotNull(row.ExternalMerge);
        Assert.Equal("acme/project-beacon", row.ExternalMerge!.Repository);
        Assert.Equal(42, row.ExternalMerge.PullRequestNumber);
        Assert.Equal(new string('b', 40), row.ExternalMerge.MergeCommitSha);
        Assert.Equal(1, overview.ExternallyMergedTasks);
        Assert.Empty(row.ReleaseCandidates);
    }

    [Fact]
    public async Task OverviewDoesNotAttachRemoteMergeProofWhenSourceShaDiffersFromLatestReview()
    {
        var task = await SeedClosedTaskWithRemoteProofAsync(useExactSourceSha: false);

        var result = await new GetDeliveryOverviewHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(
                new GetDeliveryOverviewCommand(
                    new GetDeliveryOverviewRequest(_projectId),
                    _ownerActor),
                TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var row = Assert.Single(result.Value!.Tasks);
        Assert.Equal(task.Id, row.TaskId);
        Assert.NotNull(row.Review);
        Assert.Null(row.ExternalMerge);
        Assert.Equal(0, result.Value.ExternallyMergedTasks);
    }

    [Fact]
    public async Task OverviewRequiresTaskReadAndDeniesOrdinaryOrganizationMembers()
    {
        var member = User.Create(
            "delivery-org-member",
            $"delivery-org-member-{Guid.NewGuid():N}@example.test",
            "hash");
        _db.Users.Add(member);
        _db.OrgMembers.Add(OrgMember.Create(
            (await _db.Projects.AsNoTracking().Where(p => p.Id == _projectId)
                .Select(p => p.OrgId).SingleAsync(TestContext.Current.CancellationToken)),
            member.Id,
            MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(
            ActorType.Human, member.Id, false, null, null, _projectId, null,
            ApiTokenCapability.None);
        var result = await new GetDeliveryOverviewHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(
                new GetDeliveryOverviewCommand(
                    new GetDeliveryOverviewRequest(_projectId),
                    actor),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    private async Task<TaskItem> SeedClosedTaskWithRemoteProofAsync(bool useExactSourceSha)
    {
        var projectOrgId = await _db.Projects.AsNoTracking()
            .Where(project => project.Id == _projectId)
            .Select(project => project.OrgId)
            .SingleAsync(TestContext.Current.CancellationToken);
        var device = DaemonDevice.Create(
            "delivery-proof-device",
            _ownerId,
            "delivery-fp-" + Guid.NewGuid().ToString("N"),
            "delivery-hash-" + Guid.NewGuid().ToString("N"),
            "bcd_" + Guid.NewGuid().ToString("N"));
        var task = TaskItem.Create("Delivery evidence task", _projectId);
        task.StartPipeline();
        task.EnterExecuting();
        task.EnterReview();
        task.SetApproved();
        var verdict = ReviewVerdict.Create(
            task.Id, _projectId, ReviewVerdictKind.Approve, "Reviewed exact source.");
        _db.DaemonDevices.Add(device);
        _db.Tasks.Add(task);
        _db.ReviewVerdicts.Add(verdict);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var reviewRun = ReviewRun.Start(
            _projectId, task.Id, ReviewerType.Agent, targetRunId: Guid.NewGuid());
        reviewRun.SetCheckCommandHash(new string('a', 64));
        var sourceSha = new string('1', 40);
        reviewRun.CompleteCheck(
            "Reviewed and checked.", "review-artifact",
            sourceSha, new string('2', 40), device.Id, "main");
        task.ClosePipeline("Verified task delivery.");
        var proof = Domain.Entities.Tasks.RemoteLandingProof.Create(
            _projectId,
            task.Id,
            device.Id,
            reviewRun.Id,
            "acme/project-beacon",
            42,
            $"https://github.com/acme/project-beacon/pull/42",
            $"beacon/task/{task.Id:N}",
            "main",
            useExactSourceSha ? sourceSha : new string('f', 40),
            new string('b', 40),
            new string('c', 40),
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow);
        _db.ReviewRuns.Add(reviewRun);
        _db.RemoteLandingProofs.Add(proof);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return task;
    }
}
