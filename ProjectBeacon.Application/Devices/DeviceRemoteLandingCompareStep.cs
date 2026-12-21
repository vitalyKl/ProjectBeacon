namespace ProjectBeacon.Application.Devices;

using System.Security.Cryptography;
using System.Text;
using Application.Common;
using Application.Persistence;
using Application.Projects;
using Application.Releases;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Remote-landing pipeline step «сравнение»: compares the reported merge against the task's
/// pinned workstation, the latest successful Review proof, the latest Approve verdict and the
/// exact LandingAttempt/async-request evidence, then applies the final pre-write gates
/// (AutoSync policy and absence of active pipeline sessions).
/// </summary>
internal static class DeviceRemoteLandingCompareStep
{
    public static async Task<Result<TaskItem>> CompareAsync(
        IBeaconDb db,
        Guid deviceId,
        DeviceRemoteLandingReconciliationRequest request,
        Project project,
        ProjectGitPolicyDto gitPolicy,
        CancellationToken ct)
    {
        var task = await db.Tasks.IgnoreQueryFilters()
            .FirstOrDefaultAsync(item => item.Id == request.TaskId
                && item.ProjectId == request.ProjectId, ct);
        if (task is null)
            return Result.Failure<TaskItem>(
                "Task not found.", ErrorKind.NotFound);
        var releaseBlock = await ReleaseTaskMutationGuard.GetBlockReasonAsync(
            db, request.ProjectId, [task.MilestoneId], ct);
        if (releaseBlock is not null)
            return Result.Failure<TaskItem>(
                releaseBlock, ErrorKind.Conflict);
        if (task.PipelineDeviceId != deviceId)
            return Result.Forbidden<TaskItem>(
                "Only the workstation pinned to this task can report its remote landing.");
        if (task.Status != TaskItemStatus.InProgress
            || task.PipelineStage != TaskPipelineStage.Approved)
            return Result.Failure<TaskItem>(
                "The task must still be InProgress and pipeline-approved before a remote merge can close it.",
                ErrorKind.Conflict);

        var reviewRun = await db.ReviewRuns.IgnoreQueryFilters().AsNoTracking()
            .Where(run => run.ProjectId == request.ProjectId && run.TaskId == request.TaskId)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync(ct);
        if (reviewRun is null || reviewRun.Id != request.ReviewRunId
            || !reviewRun.IsLandingProof()
            || reviewRun.CheckedDeviceId != deviceId
            || !string.Equals(reviewRun.CheckedSourceSha, request.SourceSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(reviewRun.CheckedBaseBranch, request.TargetBranch, StringComparison.Ordinal))
            return Result.Failure<TaskItem>(
                "The reported merge does not match the latest successful Review proof for this pinned task workstation.",
                ErrorKind.Conflict);

        var latestVerdict = await db.ReviewVerdicts.IgnoreQueryFilters().AsNoTracking()
            .Where(verdict => verdict.ProjectId == request.ProjectId && verdict.TaskId == request.TaskId)
            .OrderByDescending(verdict => verdict.CreatedAt)
            .ThenByDescending(verdict => verdict.Id)
            .FirstOrDefaultAsync(ct);
        if (latestVerdict is null || latestVerdict.Kind != ReviewVerdictKind.Approve)
            return Result.Failure<TaskItem>(
                "The latest pipeline review verdict must still be Approve.", ErrorKind.Conflict);

        // External/manual merges may be reconciled only when project AutoSync is enabled.
        // Beacon-managed async merges remain ExecutePending while GitHub processes a direct
        // merge or merge-queue entry. They become Landed only after the pinned workstation
        // proves the exact merge commit/tree and reruns the immutable project check.
        var latestLandingAttempt = await db.LandingAttempts.IgnoreQueryFilters()
            .Where(attempt => attempt.ProjectId == request.ProjectId && attempt.TaskId == request.TaskId)
            .OrderByDescending(attempt => attempt.CreatedAt)
            .ThenByDescending(attempt => attempt.Id)
            .FirstOrDefaultAsync(ct);
        if (latestLandingAttempt is not null)
        {
            var proofMatches = request.LandingAttemptId == latestLandingAttempt.Id
                && latestLandingAttempt.ReviewRunId == request.ReviewRunId
                && latestLandingAttempt.DeviceId == deviceId
                && string.Equals(latestLandingAttempt.ReviewCommandHash, reviewRun.CheckCommandHash, StringComparison.OrdinalIgnoreCase)
                && string.Equals(latestLandingAttempt.SourceSha, request.SourceSha, StringComparison.OrdinalIgnoreCase)
                && string.Equals(latestLandingAttempt.TargetBranch, request.TargetBranch, StringComparison.Ordinal);
            if (!proofMatches)
                return Result.Failure<TaskItem>(
                    "The remote merge does not match the latest Beacon landing attempt.", ErrorKind.Conflict);

            if (latestLandingAttempt.Status == LandingAttemptStatus.Landed)
            {
                if (!string.Equals(latestLandingAttempt.MergeCommitSha, request.MergeCommitSha, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(latestLandingAttempt.CandidateTreeSha, request.CandidateTreeSha, StringComparison.OrdinalIgnoreCase)
                    || latestLandingAttempt.PostMergeCheckExitCode != 0
                    || request.PostMergeCheckExitCode != latestLandingAttempt.PostMergeCheckExitCode
                    || !string.Equals(
                        latestLandingAttempt.PostMergeCheckOutputHash,
                        request.PostMergeCheckOutputHash,
                        StringComparison.OrdinalIgnoreCase)
                    || !DeviceRemoteLandingValidators.IsSha256(latestLandingAttempt.PostMergeCheckOutputHash))
                    return Result.Failure<TaskItem>(
                        "The GitHub merge candidate tree or post-merge evidence differs from the verified Beacon landing result.",
                        ErrorKind.Conflict);
            }
            else if (latestLandingAttempt.TryReadGitHubMergeRequestId(out var expectedMergeRequestId))
            {
                if (!string.Equals(latestLandingAttempt.ReviewCommandHash, reviewRun.CheckCommandHash, StringComparison.OrdinalIgnoreCase))
                    return Result.Failure<TaskItem>(
                        "The queued landing attempt no longer matches the successful Review command proof.",
                        ErrorKind.Conflict);

                var pinnedCheckCommand = project.ReviewCheckCommand?.Trim();
                var currentCheckHash = string.IsNullOrWhiteSpace(pinnedCheckCommand)
                    ? null
                    : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pinnedCheckCommand))).ToLowerInvariant();
                if (!string.Equals(currentCheckHash, latestLandingAttempt.ReviewCommandHash, StringComparison.OrdinalIgnoreCase))
                    return Result.Failure<TaskItem>(
                        "The project's ReviewCheckCommand changed after the landing request. Restore the reviewed command and retry reconciliation.",
                        ErrorKind.Conflict);

                if (request.LandingAttemptId != latestLandingAttempt.Id
                    || !string.Equals(request.MergeRequestId, expectedMergeRequestId, StringComparison.Ordinal)
                    || !string.Equals(request.CandidateTreeSha, latestLandingAttempt.CandidateTreeSha, StringComparison.OrdinalIgnoreCase)
                    || request.PostMergeCheckExitCode != 0
                    || !DeviceRemoteLandingValidators.IsSha256(request.PostMergeCheckOutputHash)
                    || !DeviceRemoteLandingValidators.IsGitSha(request.CandidateTreeSha)
                    || !DeviceRemoteLandingValidators.IsGitSha(request.MergeCommitSha))
                    return Result.Failure<TaskItem>(
                        "The queued GitHub merge lacks exact async-request, candidate-tree or post-merge-check evidence.",
                        ErrorKind.Conflict);
                try
                {
                    latestLandingAttempt.RecordLanded(
                        request.MergeCommitSha, request.CandidateTreeSha!,
                        request.PostMergeCheckExitCode.Value, request.PostMergeCheckOutputHash!);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                    return Result.Failure<TaskItem>(
                        "The queued GitHub merge evidence could not advance the landing attempt to Landed.",
                        ErrorKind.Conflict);
                }
            }
            else
            {
                return Result.Failure<TaskItem>(
                    "The Beacon landing attempt has not reached a verified Landed state for this exact GitHub merge. Resolve the landing attempt before closing the task.",
                    ErrorKind.Conflict);
            }
        }

        if (!gitPolicy.AutoSyncEnabled && latestLandingAttempt is null)
            return Result.Forbidden<TaskItem>(
                "AutoSync is disabled for this project. Only a Beacon-managed landing attempt with verified Landed evidence can be reconciled without AutoSync.");

        var activeSession = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(session => session.ProjectId == request.ProjectId
                && session.TaskId == request.TaskId
                && (session.Status == SessionStatus.Ready
                    || session.Status == SessionStatus.Active
                    || session.Status == SessionStatus.WaitingForUser), ct);
        if (activeSession)
            return Result.Failure<TaskItem>(
                "A pipeline session is still active or queued for this task. Remote landing was not recorded.",
                ErrorKind.Conflict);

        return Result.Ok(task);
    }
}