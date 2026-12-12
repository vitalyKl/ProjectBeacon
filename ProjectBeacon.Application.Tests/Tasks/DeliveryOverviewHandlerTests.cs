namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Tasks;
using Application.Releases;
using Domain.Entities.Devices;
using Domain.Entities.Evals;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Roadmap;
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



    [Fact]
    public async Task OverviewReportsCandidateSnapshotTruncationSeparatelyFromTaskTruncation()
    {
        var project = await _db.Projects.SingleAsync(
            item => item.Id == _projectId,
            TestContext.Current.CancellationToken);
        project.SetVersionPolicyJson(ProjectVersionPolicyCatalog.Serialize(
            new ProjectVersionPolicy("SemVer", 3, null, "v{version}", false, [],
                ReleaseManagementEnabled: true)));

        var device = DaemonDevice.Create(
            "candidate-limit-device",
            _ownerId,
            "candidate-limit-fp-" + Guid.NewGuid().ToString("N"),
            "candidate-limit-hash-" + Guid.NewGuid().ToString("N"),
            "bcd_" + Guid.NewGuid().ToString("N"));
        var task = TaskItem.Create("Candidate truncation task", _projectId);
        task.StartPipeline();
        _db.DaemonDevices.Add(device);
        _db.Tasks.Add(task);

        for (var index = 0; index < 101; index++)
        {
            var version = $"1.2.{index}";
            var release = Release.Create(
                $"Candidate release {index}", null, _projectId, version, "main", index);
            release.TransitionTo(ReleaseStatus.InProgress);

            var candidateId = Guid.NewGuid();
            var prepareCommandId = Guid.NewGuid();
            var verifyCommandId = Guid.NewGuid();
            release.BeginPreparation(device.Id, candidateId, prepareCommandId, "{}");
            release.RecordPrepareSuccess(prepareCommandId, "{}");
            release.BeginVerification(device.Id, verifyCommandId);

            var snapshot = ReleaseCandidateSnapshot.Create(
                _projectId,
                release.Id,
                candidateId,
                device.Id,
                version,
                $"v{version}",
                "main",
                new string('1', 40),
                new string('2', 40),
                new string('3', 40),
                new string('4', 40),
                1,
                release.Revision,
                new string('5', 64),
                """{"schemaVersion":2,"warnings":[],"milestones":[]}""",
                DateTime.UtcNow.AddSeconds(index));
            release.MarkCandidate(snapshot);
            _db.Releases.Add(release);
            _db.ReleaseCandidateSnapshots.Add(snapshot);
        }

        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new GetDeliveryOverviewHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(
                new GetDeliveryOverviewCommand(
                    new GetDeliveryOverviewRequest(_projectId),
                    _ownerActor),
                TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.False(result.Value!.TasksTruncated);
        Assert.True(result.Value.CandidateSnapshotsTruncated);
        Assert.Single(result.Value.Tasks);
    }

    [Fact]
    public async Task OverviewLinksImmutableCandidateV2ToItsExactTaskEvidence()
    {
        var project = await _db.Projects.SingleAsync(
            item => item.Id == _projectId,
            TestContext.Current.CancellationToken);
        project.SetVersionPolicyJson(ProjectVersionPolicyCatalog.Serialize(
            new ProjectVersionPolicy("SemVer", 3, null, "v{version}", false, [],
                ReleaseManagementEnabled: true)));

        var device = DaemonDevice.Create(
            "candidate-device",
            _ownerId,
            "candidate-fp-" + Guid.NewGuid().ToString("N"),
            "candidate-hash-" + Guid.NewGuid().ToString("N"),
            "bcd_" + Guid.NewGuid().ToString("N"));
        var release = Release.Create("1.2.0 release", null, _projectId, "1.2.0", "main", 1);
        release.TransitionTo(ReleaseStatus.InProgress);
        var milestone = Milestone.Create("Delivery milestone", null, _projectId, 1);
        milestone.AssignRelease(release.Id);
        var task = TaskItem.Create("Candidate-linked task", _projectId);
        task.SetMilestone(milestone.Id);
        task.PinPipelineDevice(device.Id);
        task.StartPipeline();
        task.EnterExecuting();
        task.EnterReview();
        task.SetApproved();

        var verdict = ReviewVerdict.Create(
            task.Id, _projectId, ReviewVerdictKind.Approve, "Exact source reviewed.");
        _db.DaemonDevices.Add(device);
        _db.Releases.Add(release);
        _db.Milestones.Add(milestone);
        _db.Tasks.Add(task);
        _db.ReviewVerdicts.Add(verdict);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var reviewRun = ReviewRun.Start(
            _projectId, task.Id, ReviewerType.Agent, targetRunId: Guid.NewGuid());
        reviewRun.SetCheckCommandHash(new string('a', 64));
        var sourceSha = new string('1', 40);
        var treeSha = new string('2', 40);
        reviewRun.CompleteCheck(
            "Exact source/tree checked.", "candidate-review-artifact",
            sourceSha, treeSha, device.Id, "main");
        var landing = LandingAttempt.Start(
            _projectId, task.Id, reviewRun.Id, _ownerId, device.Id,
            "main", sourceSha, treeSha, new string('a', 64),
            "Approved task branch ready for landing.");
        var landingCandidateTreeSha = new string('5', 40);
        landing.RecordPreview(
            "main",
            new string('6', 40),
            landingCandidateTreeSha,
            new string('7', 64),
            0,
            null);
        var remoteProof = Domain.Entities.Tasks.RemoteLandingProof.Create(
            _projectId, task.Id, device.Id, reviewRun.Id,
            "acme/project-beacon", 77,
            "https://github.com/acme/project-beacon/pull/77",
            $"beacon/task/{task.Id:N}", "main",
            sourceSha, new string('3', 40), new string('4', 40),
            DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow);
        task.ClosePipeline("Candidate delivery completed.");
        _db.ReviewRuns.Add(reviewRun);
        _db.LandingAttempts.Add(landing);
        _db.RemoteLandingProofs.Add(remoteProof);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var policyOk = ProjectVersionPolicyCatalog.TryRead(
            project.VersionPolicyJson, out var policy, out var policyError);
        Assert.True(policyOk, policyError);
        var prepared = await ReleasePreparePayload.BuildSnapshotAsync(
            _db, release, project, policy, TestContext.Current.CancellationToken);
        Assert.Null(prepared.Error);
        Assert.NotNull(prepared.Json);

        var candidateId = Guid.NewGuid();
        var prepareCommandId = Guid.NewGuid();
        var verifyCommandId = Guid.NewGuid();
        release.BeginPreparation(device.Id, candidateId, prepareCommandId,
            """{"version":"1.2.0"}""");
        release.RecordPrepareSuccess(prepareCommandId,
            """{"preparedCommitSha":"prepared"}""");
        release.BeginVerification(device.Id, verifyCommandId);
        var candidateSha = new string('5', 40);
        var candidateTreeSha = new string('6', 40);
        var manifestSha = new string('7', 64);
        var snapshot = ReleaseCandidateSnapshot.Create(
            _projectId, release.Id, candidateId, device.Id,
            "1.2.0", "v1.2.0", "main",
            new string('8', 40), new string('9', 40),
            candidateSha, candidateTreeSha,
            project.VersionPolicyRevision, release.Revision,
            manifestSha, prepared.Json!, DateTime.UtcNow);
        release.MarkCandidate(snapshot);
        _db.ReleaseCandidateSnapshots.Add(snapshot);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new GetDeliveryOverviewHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(
                new GetDeliveryOverviewCommand(
                    new GetDeliveryOverviewRequest(_projectId),
                    _ownerActor),
                TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var row = Assert.Single(result.Value!.Tasks);
        var candidate = Assert.Single(row.ReleaseCandidates);
        Assert.Equal(release.Id, candidate.ReleaseId);
        Assert.Equal(candidateId, candidate.CandidateId);
        Assert.Equal(2, candidate.SnapshotSchemaVersion);
        Assert.Equal(candidateSha, candidate.CandidateSha);
        Assert.True(candidate.MatchesCurrentTaskEvidence);

        // A LandingAttempt keeps the same id as it moves through its lifecycle.
        // The Candidate must become historical when the captured evidence changes
        // inside that same attempt, even though no newer attempt id exists.
        landing.MarkExecutePending();
        landing.RecordLanded(
            new string('8', 40),
            landingCandidateTreeSha,
            0,
            new string('9', 64));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var changed = await new GetDeliveryOverviewHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(
                new GetDeliveryOverviewCommand(
                    new GetDeliveryOverviewRequest(_projectId),
                    _ownerActor),
                TestContext.Current.CancellationToken);

        Assert.True(changed.Success, changed.Error);
        var changedRow = Assert.Single(changed.Value!.Tasks);
        var changedCandidate = Assert.Single(changedRow.ReleaseCandidates);
        Assert.Equal(candidateId, changedCandidate.CandidateId);
        Assert.False(changedCandidate.MatchesCurrentTaskEvidence);
    }

    private async Task<TaskItem> SeedClosedTaskWithRemoteProofAsync(bool useExactSourceSha)
    {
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
