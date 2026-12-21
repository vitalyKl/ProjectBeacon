namespace ProjectBeacon.Application.Devices;

using Application.Common;
using Domain.Entities.Tasks;
using Domain.Enums;

/// <summary>
/// Remote-landing pipeline step «отчёт»: maps the recorded remote landing proof and the
/// resulting task state onto the reconciliation response.
/// </summary>
internal static class DeviceRemoteLandingReportStep
{
    public static Result<DeviceRemoteLandingReconciliationResult> Build(
        RemoteLandingProof proof,
        TaskItemStatus status,
        TaskPipelineStage stage,
        bool alreadyRecorded) =>
        Result.Ok(new DeviceRemoteLandingReconciliationResult(
            proof.Id, proof.ProjectId, proof.TaskId, proof.PullRequestNumber,
            proof.PullRequestUrl, proof.SourceSha, proof.MergeCommitSha,
            proof.TargetBranch, proof.RemoteBaseSha, status.ToString(), stage.ToString(), alreadyRecorded));
}