namespace ProjectBeacon.Application.Devices;

using System.Text.Json;
using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Projects;
using Domain.Common;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Device-originated report that records a definitive GitHub async merge failure for the
/// exact queued landing request. It verifies the same device/project/task boundary as the
/// reconciliation pipeline before marking only that attempt Failed; the task remains open.
/// </summary>
internal static class DeviceRemoteLandingFailureReporter
{
    public static async Task<Result<DeviceRemoteLandingFailureResult>> ReportAsync(
        IBeaconDbFactory dbFactory,
        Guid deviceId,
        DeviceRemoteLandingFailureRequest request,
        CancellationToken ct = default)
    {
        Guid? parsedMergeRequestId = null;
        if (request.MergeRequestId is not null)
        {
            if (!Guid.TryParse(request.MergeRequestId, out var parsed) || parsed == Guid.Empty)
                return Result.Failure<DeviceRemoteLandingFailureResult>(
                    "The GitHub async merge request ID is invalid.", ErrorKind.Validation);
            parsedMergeRequestId = parsed;
        }

        var expectedPullRequestState = request.FailureCode switch
        {
            "GitHubAsyncMergeFailed" => "OPEN",
            "GitHubPullRequestClosedWithoutMerge" => "CLOSED",
            _ => null
        };
        if (deviceId == Guid.Empty || request.ProjectId == Guid.Empty
            || request.TaskId == Guid.Empty || request.LandingAttemptId == Guid.Empty
            || request.ReviewRunId == Guid.Empty || request.PullRequestNumber < 1
            || request.VerifiedAtUtc == default
            || request.VerifiedAtUtc > DateTime.UtcNow.AddMinutes(2)
            || !DeviceRemoteLandingValidators.IsValidGitHubRepository(request.Repository)
            || !DeviceRemoteLandingValidators.IsCanonicalPullRequestUrl(request.PullRequestUrl, request.Repository, request.PullRequestNumber)
            || !string.Equals(request.SourceBranch, $"beacon/task/{request.TaskId:N}", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(request.TargetBranch)
            || !DeviceRemoteLandingValidators.IsGitSha(request.SourceSha)
            || expectedPullRequestState is null
            || !string.Equals(request.PullRequestState, expectedPullRequestState, StringComparison.Ordinal))
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "The GitHub async merge failure identity or unmerged PR state is invalid.", ErrorKind.Validation);

        await using var db = dbFactory.CreateDbContext();
        var device = await db.DaemonDevices.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == deviceId, ct);
        if (device is null || device.IsRevoked
            || !WorkstationCapabilities.Supports(device.ProbeJson, WorkstationCapabilities.AutoSyncV1))
            return Result.Forbidden<DeviceRemoteLandingFailureResult>(
                "An active AutoSync-capable device token is required.");

        var project = await db.Projects.IgnoreQueryFilters()
            .FirstOrDefaultAsync(item => item.Id == request.ProjectId, ct);
        if (project is null)
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "Project not found.", ErrorKind.NotFound);
        if (!ProjectGitPolicyCatalog.TryRead(
                project.GitPolicyJson, project.GitPolicyRevision, out var gitPolicy))
            return Result.Forbidden<DeviceRemoteLandingFailureResult>(
                "The project Git policy is invalid; remote landing failure reports are disabled.");
        if (!gitPolicy.AutoSyncEnabled
            && !WorkstationCapabilities.Supports(
                device.ProbeJson, WorkstationCapabilities.RemoteLandingReconcileV1))
            return Result.Forbidden<DeviceRemoteLandingFailureResult>(
                "This workstation does not advertise the AutoSync-independent remote landing protocol.");

        var runtimeAttached = await db.ProjectRuntimes.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(runtime => runtime.ProjectId == request.ProjectId
                && runtime.DeviceId == deviceId, ct);
        if (!runtimeAttached)
            return Result.Forbidden<DeviceRemoteLandingFailureResult>(
                "The device is not attached to the requested project.");

        var task = await db.Tasks.IgnoreQueryFilters()
            .FirstOrDefaultAsync(item => item.Id == request.TaskId
                && item.ProjectId == request.ProjectId, ct);
        if (task is null)
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "Task not found.", ErrorKind.NotFound);
        if (task.PipelineDeviceId != deviceId)
            return Result.Forbidden<DeviceRemoteLandingFailureResult>(
                "Only the workstation pinned to this task can report its GitHub merge failure.");
        if (task.Status != TaskItemStatus.InProgress
            || task.PipelineStage != TaskPipelineStage.Approved)
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "The task must remain InProgress and pipeline-approved while a queued merge is monitored.",
                ErrorKind.Conflict);

        var attempt = await db.LandingAttempts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(item => item.Id == request.LandingAttemptId
                && item.ProjectId == request.ProjectId
                && item.TaskId == request.TaskId, ct);
        if (attempt is null)
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "Landing attempt not found.", ErrorKind.NotFound);

        var latestAttemptId = await db.LandingAttempts.IgnoreQueryFilters().AsNoTracking()
            .Where(item => item.ProjectId == request.ProjectId && item.TaskId == request.TaskId)
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(ct);
        if (latestAttemptId != attempt.Id)
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "The GitHub async merge failure belongs to an older landing attempt. The latest attempt must be resolved instead.",
                ErrorKind.Conflict);

        var expectedFailureCode = request.FailureCode;
        if (attempt.Status != LandingAttemptStatus.ExecutePending
            || attempt.DeviceId != deviceId
            || attempt.ReviewRunId != request.ReviewRunId
            || !attempt.IsGitHubMergeAccepted
            || !attempt.TryReadGitHubMergeRequestId(out var expectedRequestId)
            || !string.Equals(expectedRequestId, parsedMergeRequestId?.ToString("D"), StringComparison.Ordinal)
            || !string.Equals(attempt.SourceSha, request.SourceSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(attempt.SourceBranch, request.SourceBranch, StringComparison.Ordinal)
            || !string.Equals(attempt.TargetBranch, request.TargetBranch, StringComparison.Ordinal))
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "The GitHub async merge failure does not match the exact accepted Beacon async landing attempt.",
                ErrorKind.Conflict);

        var reviewRun = await db.ReviewRuns.IgnoreQueryFilters().AsNoTracking()
            .Where(run => run.ProjectId == request.ProjectId && run.TaskId == request.TaskId)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync(ct);
        if (reviewRun is null || reviewRun.Id != attempt.ReviewRunId
            || !reviewRun.IsLandingProof()
            || reviewRun.CheckedDeviceId != deviceId
            || !string.Equals(reviewRun.CheckedSourceSha, attempt.SourceSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(reviewRun.CheckedBaseBranch, attempt.TargetBranch, StringComparison.Ordinal)
            || !string.Equals(reviewRun.CheckCommandHash, attempt.ReviewCommandHash, StringComparison.OrdinalIgnoreCase))
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "The queued merge failure does not match the latest successful Review proof.",
                ErrorKind.Conflict);

        // This is a definitive failure report, not a merge or post-merge proof.
        // The attempt is still bound to its immutable successful ReviewRun/hash above;
        // later edits to the project's mutable ReviewCheckCommand must not prevent a
        // failed queue request from leaving ExecutePending.

        var latestVerdict = await db.ReviewVerdicts.IgnoreQueryFilters().AsNoTracking()
            .Where(verdict => verdict.ProjectId == request.ProjectId && verdict.TaskId == request.TaskId)
            .OrderByDescending(verdict => verdict.CreatedAt)
            .ThenByDescending(verdict => verdict.Id)
            .FirstOrDefaultAsync(ct);
        if (latestVerdict is null || latestVerdict.Kind != ReviewVerdictKind.Approve)
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "The latest pipeline review verdict must still be Approve.", ErrorKind.Conflict);

        var activeSession = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(session => session.ProjectId == request.ProjectId
                && session.TaskId == request.TaskId
                && (session.Status == SessionStatus.Ready
                    || session.Status == SessionStatus.Active
                    || session.Status == SessionStatus.WaitingForUser), ct);
        if (activeSession)
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "A pipeline session is still active or queued for this task. The merge failure was not recorded.",
                ErrorKind.Conflict);

        try
        {
            attempt.Fail(expectedFailureCode);
            attempt.SetEscalationCode(expectedFailureCode);
        }
        catch (InvalidOperationException exception)
        {
            return Result.Failure<DeviceRemoteLandingFailureResult>(exception.Message, ErrorKind.Conflict);
        }

        var actor = new ActorContext(
            ActorType.Device, null, false, null, deviceId,
            request.ProjectId, project.OrgId, ApiTokenCapability.None);
        db.AuditEvents.Add(AuditEventFactory.ForActor(
            actor,
            "task.remote_landing.merge_failed",
            "LandingAttempt",
            attempt.Id.ToString("D"),
            project.OrgId,
            request.ProjectId,
            detailsJson: JsonSerializer.Serialize(new
            {
                deviceId,
                sourceBranch = request.SourceBranch,
                targetBranch = request.TargetBranch,
                sourceSha = request.SourceSha,
                reviewRunId = request.ReviewRunId.ToString("D"),
                policyCode = expectedFailureCode,
                resultCode = request.FailureCode == "GitHubPullRequestClosedWithoutMerge"
                    ? "QueuedPullRequestClosed"
                    : "QueuedMergeFailed"
            })));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "The landing attempt changed while the GitHub merge failure was being recorded. Refresh and retry.",
                ErrorKind.Conflict);
        }
        catch (DbUpdateException)
        {
            return Result.Failure<DeviceRemoteLandingFailureResult>(
                "The queued GitHub merge failure could not be recorded because of a concurrent update.",
                ErrorKind.Conflict);
        }

        return Result.Ok(new DeviceRemoteLandingFailureResult(
            attempt.Id, attempt.ProjectId, attempt.TaskId, expectedFailureCode,
            attempt.Status.ToString()));
    }
}