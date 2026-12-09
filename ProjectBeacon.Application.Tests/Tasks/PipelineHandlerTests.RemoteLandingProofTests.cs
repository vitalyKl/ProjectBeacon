namespace ProjectBeacon.Application.Tests;

using Application.Persistence;
using Application.Tasks;
using Domain.Entities.Evals;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task PipelineState_ProjectsRemoteProofForExactLatestLandingAttempt()
    {
        var (projectId, task) = await SeedTaskAsync("Verified remote landing");
        Guid deviceId;
        Guid userId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.SingleAsync(
                item => item.ProjectId == projectId,
                TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.SingleAsync(
                item => item.Id == runtime.DeviceId,
                TestContext.Current.CancellationToken);
            deviceId = device.Id;
            userId = device.UserId;
        }

        var reviewRunId = Guid.NewGuid();
        var sourceSha = new string('a', 40);
        var reviewTreeSha = new string('b', 40);
        var candidateTreeSha = new string('c', 40);
        var mergeCommitSha = new string('d', 40);
        var remoteBaseSha = new string('e', 40);
        var now = DateTime.UtcNow;

        var attempt = LandingAttempt.Start(
            projectId,
            task.Id,
            reviewRunId,
            userId,
            deviceId,
            "main",
            sourceSha,
            reviewTreeSha,
            new string('f', 64),
            "Approved task branch ready for landing.");
        attempt.RecordPreview("main", remoteBaseSha, candidateTreeSha, null, 0, null);
        attempt.MarkExecutePending();
        attempt.RecordLanded(mergeCommitSha, candidateTreeSha, 0, new string('1', 64));

        var proof = RemoteLandingProof.Create(
            projectId,
            task.Id,
            deviceId,
            reviewRunId,
            "acme/project",
            42,
            "https://github.com/acme/project/pull/42",
            $"beacon/task/{task.Id:N}",
            "main",
            sourceSha,
            mergeCommitSha,
            remoteBaseSha,
            now.AddMinutes(-1),
            now);

        using (TenantScope.EnterUnscoped())
        {
            _db.LandingAttempts.Add(attempt);
            _db.RemoteLandingProofs.Add(proof);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var persistedTask = await _db.Tasks.SingleAsync(
                item => item.Id == task.Id,
                TestContext.Current.CancellationToken);
            var state = await PipelineSupport.StateAsync(
                _db,
                persistedTask,
                TestContext.Current.CancellationToken);

            Assert.Equal(LandingAttemptStatus.Landed, state.LatestLandingAttempt!.Status);
            Assert.NotNull(state.RemoteLandingProof);
            Assert.Equal("acme/project", state.RemoteLandingProof!.GitHubRepository);
            Assert.Equal(42, state.RemoteLandingProof.PullRequestNumber);
            Assert.Equal("https://github.com/acme/project/pull/42", state.RemoteLandingProof.PullRequestUrl);
            Assert.Equal(mergeCommitSha, state.RemoteLandingProof.MergeCommitSha);
            Assert.Equal(now, state.RemoteLandingProof.VerifiedAtUtc);
        }
    }


    [Fact]
    public async Task PipelineState_ProjectsLatestTypedReviewProofWithoutPrivateArtifactMetadata()
    {
        var (projectId, task) = await SeedTaskAsync("Typed review evidence");
        Guid deviceId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.SingleAsync(
                item => item.ProjectId == projectId,
                TestContext.Current.CancellationToken);
            deviceId = runtime.DeviceId;
        }

        var sourceSha = new string('a', 40);
        var treeSha = new string('b', 40);
        var review = ReviewRun.Start(projectId, task.Id, ReviewerType.Agent, Guid.NewGuid());
        review.SetCheckCommandHash(new string('f', 64));
        review.CompleteCheck(
            "Private findings must not be copied into the read DTO.",
            "local-artifact://private-review-transcript",
            sourceSha,
            treeSha,
            deviceId,
            "main");

        var otherTask = TaskItem.Create("Different task in the same project", projectId);
        var otherReview = ReviewRun.Start(projectId, otherTask.Id, ReviewerType.Human, Guid.NewGuid());
        otherReview.SetCheckCommandHash(new string('e', 64));
        otherReview.CompleteCheck(
            "This later review belongs to another task.",
            "another-local-artifact://private-review",
            new string('c', 40),
            new string('d', 40),
            deviceId,
            "release");
        using (TenantScope.EnterUnscoped())
        {
            _db.Tasks.Add(otherTask);
            _db.ReviewRuns.AddRange(review, otherReview);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var persistedTask = await _db.Tasks.SingleAsync(
                item => item.Id == task.Id,
                TestContext.Current.CancellationToken);
            var state = await PipelineSupport.StateAsync(
                _db,
                persistedTask,
                TestContext.Current.CancellationToken);

            var dto = Assert.IsType<ReviewRunProofDto>(state.LatestReviewRun);
            Assert.Equal(review.Id, dto.Id);
            Assert.Equal(ReviewerType.Agent, dto.ReviewerType);
            Assert.Equal(ReviewRunStatus.Completed, dto.Status);
            Assert.True(dto.IsCheckProof);
            Assert.True(dto.IsLandingProof);
            Assert.Equal(sourceSha, dto.CheckedSourceSha);
            Assert.Equal(treeSha, dto.CheckedTreeSha);
            Assert.Equal("main", dto.CheckedBaseBranch);
            Assert.Equal(review.StartedAt, dto.StartedAt);
            Assert.Equal(review.CompletedAt, dto.CompletedAt);
            Assert.DoesNotContain("Artifact", typeof(ReviewRunProofDto).GetProperties().Select(p => p.Name));
            Assert.DoesNotContain("Findings", typeof(ReviewRunProofDto).GetProperties().Select(p => p.Name));
            Assert.DoesNotContain("ReviewerActorId", typeof(ReviewRunProofDto).GetProperties().Select(p => p.Name));
            Assert.DoesNotContain("CheckCommandHash", typeof(ReviewRunProofDto).GetProperties().Select(p => p.Name));
        }
    }

    [Fact]
    public async Task PipelineState_ProjectsRemoteProofForLatestApprovedReviewWithoutLandingAttempt()
    {
        var (projectId, task) = await SeedTaskAsync("External merge without Beacon landing attempt");
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.SingleAsync(
                item => item.ProjectId == projectId,
                TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.SingleAsync(
                item => item.Id == runtime.DeviceId,
                TestContext.Current.CancellationToken);

            task.StartPipeline();
            task.EnterExecuting();
            task.EnterReview();
            task.SetApproved();
            _db.ReviewVerdicts.Add(ReviewVerdict.Create(
                task.Id, projectId, ReviewVerdictKind.Approve, "Reviewed and approved."));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var sourceSha = new string('a', 40);
            var review = ReviewRun.Start(projectId, task.Id, ReviewerType.Agent, Guid.NewGuid());
            review.SetCheckCommandHash(new string('f', 64));
            review.CompleteCheck(
                "Pinned review check passed.",
                "review-artifact",
                sourceSha,
                new string('b', 40),
                device.Id,
                "main");
            _db.ReviewRuns.Add(review);

            task.ClosePipeline("Human review summary remains the task-level review note.");
            var proof = RemoteLandingProof.Create(
                projectId,
                task.Id,
                device.Id,
                review.Id,
                "acme/project",
                42,
                "https://github.com/acme/project/pull/42",
                $"beacon/task/{task.Id:N}",
                "main",
                sourceSha,
                new string('c', 40),
                new string('d', 40),
                DateTime.UtcNow.AddMinutes(-2),
                DateTime.UtcNow.AddMinutes(-1));
            _db.RemoteLandingProofs.Add(proof);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var state = await PipelineSupport.StateAsync(
                _db,
                task,
                TestContext.Current.CancellationToken);

            Assert.Null(state.LatestLandingAttempt);
            Assert.NotNull(state.RemoteLandingProof);
            Assert.Equal(review.Id, proof.ReviewRunId);
            Assert.Equal(sourceSha, state.RemoteLandingProof!.SourceSha);
            Assert.Equal(42, state.RemoteLandingProof.PullRequestNumber);
            Assert.Equal(proof.MergeCommitSha, state.RemoteLandingProof.MergeCommitSha);
        }
    }


    [Fact]
    public async Task PipelineState_DoesNotAttachRemoteProofWhenLandingDeviceOrTargetDoesNotMatch()
    {
        var (projectId, task) = await SeedTaskAsync("Mismatched landing target");
        Guid deviceId;
        Guid userId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.SingleAsync(
                item => item.ProjectId == projectId,
                TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.SingleAsync(
                item => item.Id == runtime.DeviceId,
                TestContext.Current.CancellationToken);
            deviceId = device.Id;
            userId = device.UserId;
        }

        var reviewRunId = Guid.NewGuid();
        var sourceSha = new string('a', 40);
        var attempt = LandingAttempt.Start(
            projectId,
            task.Id,
            reviewRunId,
            userId,
            deviceId,
            "main",
            sourceSha,
            new string('b', 40),
            new string('f', 64),
            "Approved task branch ready for landing.");
        attempt.RecordPreview("main", new string('c', 40), new string('d', 40), null, 0, null);
        attempt.MarkExecutePending();
        attempt.RecordLanded(new string('e', 40), new string('d', 40), 0, new string('1', 64));

        // Reuse the exact review and source SHA but deliberately forge a different
        // device/target identity. The UI projection must not treat it as this attempt's proof.
        var mismatchedProof = RemoteLandingProof.Create(
            projectId,
            task.Id,
            Guid.NewGuid(),
            reviewRunId,
            "acme/project",
            44,
            "https://github.com/acme/project/pull/44",
            $"beacon/task/{task.Id:N}",
            "release",
            sourceSha,
            new string('e', 40),
            new string('c', 40),
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow);

        using (TenantScope.EnterUnscoped())
        {
            _db.LandingAttempts.Add(attempt);
            _db.RemoteLandingProofs.Add(mismatchedProof);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var persistedTask = await _db.Tasks.SingleAsync(
                item => item.Id == task.Id,
                TestContext.Current.CancellationToken);
            var state = await PipelineSupport.StateAsync(
                _db,
                persistedTask,
                TestContext.Current.CancellationToken);

            Assert.NotNull(state.LatestLandingAttempt);
            Assert.Equal(reviewRunId, state.LatestLandingAttempt!.ReviewRunId);
            Assert.Null(state.RemoteLandingProof);
        }
    }

    [Fact]
    public async Task PipelineState_DoesNotAttachProofFromAnotherReviewRun()
    {
        var (projectId, task) = await SeedTaskAsync("Mismatched remote proof");
        Guid deviceId;
        Guid userId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.SingleAsync(
                item => item.ProjectId == projectId,
                TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.SingleAsync(
                item => item.Id == runtime.DeviceId,
                TestContext.Current.CancellationToken);
            deviceId = device.Id;
            userId = device.UserId;
        }

        var sourceSha = new string('a', 40);
        var attempt = LandingAttempt.Start(
            projectId,
            task.Id,
            Guid.NewGuid(),
            userId,
            deviceId,
            "main",
            sourceSha,
            new string('b', 40),
            new string('f', 64),
            "Approved task branch ready for landing.");
        attempt.RecordPreview("main", new string('c', 40), new string('d', 40), null, 0, null);
        attempt.MarkExecutePending();
        attempt.RecordLanded(new string('e', 40), new string('d', 40), 0, new string('1', 64));

        var proof = RemoteLandingProof.Create(
            projectId,
            task.Id,
            deviceId,
            Guid.NewGuid(),
            "acme/project",
            43,
            "https://github.com/acme/project/pull/43",
            $"beacon/task/{task.Id:N}",
            "main",
            sourceSha,
            new string('e', 40),
            new string('c', 40),
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow);

        using (TenantScope.EnterUnscoped())
        {
            _db.LandingAttempts.Add(attempt);
            _db.RemoteLandingProofs.Add(proof);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var persistedTask = await _db.Tasks.SingleAsync(
                item => item.Id == task.Id,
                TestContext.Current.CancellationToken);
            var state = await PipelineSupport.StateAsync(
                _db,
                persistedTask,
                TestContext.Current.CancellationToken);

            Assert.Null(state.RemoteLandingProof);
        }
    }
}
