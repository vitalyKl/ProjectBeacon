using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Enums;
using MudBlazor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using ProjectBeacon.Web.Resources;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class TaskPipelinePanelTests : BUnitRenderBase
{
    [Fact]
    public void ReviewRunProof_ShowsExactSourceEvidenceWithoutArtifactOrActorDetails()
    {
        var taskId = Guid.NewGuid();
        var sourceSha = new string('a', 40);
        var treeSha = new string('b', 40);
        var review = new ReviewRunProofDto(
            Guid.NewGuid(),
            ReviewerType.Agent,
            ReviewRunStatus.Completed,
            DateTime.UtcNow.AddMinutes(-3),
            DateTime.UtcNow.AddMinutes(-1),
            true,
            true,
            sourceSha,
            treeSha,
            "main");
        var pipeline = new PipelineStateDto(
            taskId,
            "Review proof task",
            TaskItemStatus.InProgress,
            TaskPipelineStage.Approved,
            null,
            [],
            [],
            [],
            LatestReviewRun: review);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskPipelinePanel>(
            parameters => parameters.Add(component => component.Pipeline, pipeline));

        var localizer = Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>();
        Assert.Contains(localizer["ReviewRunEvidenceTitle"].Value, cut.Markup);
        Assert.Contains(localizer["ReviewRunLandingProof"].Value, cut.Markup);
        Assert.Contains(sourceSha, cut.Markup);
        Assert.Contains(treeSha, cut.Markup);
        Assert.Contains("main", cut.Markup);
        Assert.DoesNotContain("local-artifact://", cut.Markup);
        Assert.DoesNotContain("ReviewerActorId", cut.Markup);
        Assert.DoesNotContain("CheckCommandHash", cut.Markup);
    }



    [Fact]
    public void ExternalMergeProof_ShowsTypedGitHubDeliveryEvidenceWithoutInternalIdentifiers()
    {
        var taskId = Guid.NewGuid();
        var sourceSha = new string('a', 40);
        var mergeCommitSha = new string('b', 40);
        var remoteBaseSha = new string('c', 40);
        var pullRequestUrl = "https://github.com/acme/project-beacon/pull/42";
        var proof = new RemoteLandingProofDto(
            "acme/project-beacon",
            42,
            pullRequestUrl,
            $"beacon/task/{taskId:N}",
            "main",
            sourceSha,
            mergeCommitSha,
            remoteBaseSha,
            new DateTime(2026, 12, 10, 11, 30, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 10, 11, 35, 0, DateTimeKind.Utc));
        var pipeline = new PipelineStateDto(
            taskId,
            "Externally merged task",
            TaskItemStatus.Done,
            TaskPipelineStage.Closed,
            "Reviewed and merged.",
            [],
            [],
            [],
            RemoteLandingProof: proof);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskPipelinePanel>(
            parameters => parameters.Add(component => component.Pipeline, pipeline));

        var localizer = Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>();
        Assert.Contains(localizer["ExternalMergeProofTitle"].Value, cut.Markup);
        Assert.Contains(localizer["ExternalMergeProofSourceBranch"].Value, cut.Markup);
        Assert.Contains(localizer["ExternalMergeProofTarget"].Value, cut.Markup);
        Assert.Contains(localizer["ExternalMergeProofRemoteBaseSha"].Value, cut.Markup);
        Assert.Contains(localizer["ExternalMergeProofSourceCommit"].Value, cut.Markup);
        Assert.Contains(localizer["ExternalMergeProofMergeCommit"].Value, cut.Markup);
        Assert.Contains(localizer["ExternalMergeProofMergedAt"].Value, cut.Markup);
        Assert.Contains(localizer["ExternalMergeProofVerifiedAt"].Value, cut.Markup);
        Assert.Contains("acme/project-beacon #42", cut.Markup);
        Assert.Contains(pullRequestUrl, cut.Markup);
        Assert.Contains(sourceSha, cut.Markup);
        Assert.Contains(mergeCommitSha, cut.Markup);
        Assert.Contains(remoteBaseSha, cut.Markup);
        Assert.Contains("beacon/task/" + taskId.ToString("N"), cut.Markup);
        Assert.DoesNotContain("RemoteLandingProofId", cut.Markup);
        Assert.DoesNotContain("DeviceId", cut.Markup);
        Assert.DoesNotContain("ReviewRunId", cut.Markup);
    }

    [Fact]
    public void FailedGitHubMerge_ShowsLocalizedFailureReason()
    {
        var taskId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var landing = new LandingAttemptDto(
            Guid.NewGuid(),
            taskId,
            LandingAttemptStatus.Failed,
            $"beacon/task/{taskId:N}",
            new string('a', 40),
            new string('b', 40),
            Guid.NewGuid(),
            "main",
            new string('c', 40),
            new string('d', 40),
            null,
            null,
            "GitHubAsyncMergeFailed",
            "GitHubAsyncMergeFailed",
            null,
            null,
            now,
            now);
        var pipeline = new PipelineStateDto(
            taskId,
            "Failed merge task",
            TaskItemStatus.InProgress,
            TaskPipelineStage.Approved,
            null,
            [],
            [],
            [],
            LatestLandingAttempt: landing);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskPipelinePanel>(
            parameters => parameters.Add(component => component.Pipeline, pipeline));

        Assert.Contains(Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>()["LandingReasonGitHubAsyncMergeFailed"].Value, cut.Markup);
    }

    [Fact]
    public void PendingGitHubMerge_ShowsProcessingMessageWithoutLeakingRequestId()
    {
        var taskId = Guid.NewGuid();
        var mergeRequestId = Guid.NewGuid().ToString("D");
        var now = DateTime.UtcNow;
        var landing = new LandingAttemptDto(
            Guid.NewGuid(),
            taskId,
            LandingAttemptStatus.ExecutePending,
            $"beacon/task/{taskId:N}",
            new string('a', 40),
            new string('b', 40),
            Guid.NewGuid(),
            "main",
            new string('c', 40),
            new string('d', 40),
            null,
            null,
            "GitHubMergePending:" + mergeRequestId,
            null,
            null,
            null,
            now,
            now);
        var pipeline = new PipelineStateDto(
            taskId,
            "Pending merge task",
            TaskItemStatus.InProgress,
            TaskPipelineStage.Approved,
            null,
            [],
            [],
            [],
            LatestLandingAttempt: landing);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskPipelinePanel>(
            parameters => parameters.Add(component => component.Pipeline, pipeline));

        Assert.Contains(Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>()["LandingReasonGitHubMergePending"].Value, cut.Markup);
        Assert.DoesNotContain(mergeRequestId, cut.Markup);
    }

    [Fact]
    public void QueuedGitHubMerge_ShowsInformationalMessageWithoutLeakingRequestId()
    {
        var taskId = Guid.NewGuid();
        var mergeRequestId = Guid.NewGuid().ToString("D");
        var now = DateTime.UtcNow;
        var landing = new LandingAttemptDto(
            Guid.NewGuid(),
            taskId,
            LandingAttemptStatus.ExecutePending,
            $"beacon/task/{taskId:N}",
            new string('a', 40),
            new string('b', 40),
            Guid.NewGuid(),
            "main",
            new string('c', 40),
            new string('d', 40),
            null,
            null,
            "GitHubMergeEnqueued:" + mergeRequestId,
            null,
            null,
            null,
            now,
            now);

        var pipeline = new PipelineStateDto(
            taskId,
            "Merge queue task",
            TaskItemStatus.InProgress,
            TaskPipelineStage.Approved,
            null,
            [],
            [],
            [],
            LatestLandingAttempt: landing);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskPipelinePanel>(
            parameters => parameters.Add(component => component.Pipeline, pipeline));

        Assert.Contains(Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>()["LandingReasonGitHubMergeQueued"].Value, cut.Markup);
        Assert.DoesNotContain(mergeRequestId, cut.Markup);
    }
}
