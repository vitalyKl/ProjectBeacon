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
    public void VerifiedRemoteLanding_ShowsExactPullRequestLinkAndVerificationTime()
    {
        var taskId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var pullRequestUrl = "https://github.com/acme/project/pull/42";
        var verified = new VerifiedRemoteLandingDto(
            "acme/project",
            42,
            pullRequestUrl,
            "main",
            new string('a', 40),
            now.AddMinutes(-2),
            now);
        var pipeline = new PipelineStateDto(
            taskId,
            "Verified landing task",
            TaskItemStatus.Done,
            TaskPipelineStage.Closed,
            null,
            [],
            [],
            [],
            VerifiedRemoteLanding: verified);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskPipelinePanel>(
            parameters => parameters.Add(component => component.Pipeline, pipeline));

        Assert.Contains("acme/project#42", cut.Markup);
        Assert.Contains(pullRequestUrl, cut.Markup);
        Assert.Contains(
            Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>()
                ["RemoteLandingProofVerifiedAt"].Value,
            cut.Markup);
        Assert.Contains(new string('a', 40), cut.Markup);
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
