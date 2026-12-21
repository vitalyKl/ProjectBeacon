namespace ProjectBeacon.Application.Devices;

using System.Text.Json;
using Application.Audit;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>
/// Remote-landing pipeline step «применение»: creates the immutable remote landing proof,
/// closes the pinned task with the generated or preserved review note, records the device
/// audit event and persists the reconciliation transaction.
/// </summary>
internal static class DeviceRemoteLandingApplyStep
{
    public static async Task<Result<RemoteLandingProof>> ApplyAsync(
        IBeaconDb db,
        IDbContextTransaction transaction,
        TaskItem task,
        Project project,
        Guid deviceId,
        DeviceRemoteLandingReconciliationRequest request,
        CancellationToken ct)
    {
        RemoteLandingProof proof;
        try
        {
            proof = RemoteLandingProof.Create(
                request.ProjectId, request.TaskId, deviceId, request.ReviewRunId,
                request.Repository, request.PullRequestNumber, request.PullRequestUrl,
                request.SourceBranch, request.TargetBranch, request.SourceSha,
                request.MergeCommitSha, request.RemoteBaseSha,
                request.MergedAtUtc, request.VerifiedAtUtc);
        }
        catch (ArgumentException exception)
        {
            return Result.Failure<RemoteLandingProof>(
                exception.Message, ErrorKind.Validation);
        }

        var mergeNote =
            $"Merged through GitHub PR #{proof.PullRequestNumber} ({proof.PullRequestUrl}).\n" +
            $"Reviewed task commit: {proof.SourceSha}\n" +
            $"GitHub merge commit: {proof.MergeCommitSha}\n" +
            $"Target branch: {proof.TargetBranch}\n" +
            $"Fetched origin/{proof.TargetBranch} at: {proof.RemoteBaseSha}\n" +
            $"GitHub merged at: {proof.MergedAtUtc:O}; verified by pinned workstation at: {proof.VerifiedAtUtc:O}.";
        // Human/agent Review Notes are an independent task artifact. Keep them intact;
        // the immutable RemoteLandingProof is the authoritative typed merge trail.
        // Only use a generated note when the task has no review summary yet.
        var reviewNotes = string.IsNullOrWhiteSpace(task.ReviewNotes)
            ? mergeNote
            : task.ReviewNotes;
        var expectedContentRevision = task.ContentRevision;
        try
        {
            task.ClosePipeline(reviewNotes);
        }
        catch (InvalidOperationException exception)
        {
            return Result.Failure<RemoteLandingProof>(
                exception.Message, ErrorKind.Conflict);
        }
        catch (ArgumentException exception)
        {
            return Result.Failure<RemoteLandingProof>(
                exception.Message, ErrorKind.Validation);
        }

        if (task.ContentRevision != expectedContentRevision)
        {
            // A generated fallback note is revisioned content. Persist its snapshot
            // with device attribution; existing human notes remain untouched.
            new ContentWriter().AddVersion(db, task, "Device", deviceId.ToString("D"));
        }

        db.RemoteLandingProofs.Add(proof);
        var actor = new ActorContext(
            ActorType.Device, null, false, null, deviceId,
            request.ProjectId, project.OrgId, ApiTokenCapability.None);
        db.AuditEvents.Add(AuditEventFactory.ForActor(
            actor,
            "task.remote_landing.reconciled",
            "RemoteLandingProof",
            proof.Id.ToString("D"),
            project.OrgId,
            request.ProjectId,
            detailsJson: JsonSerializer.Serialize(new
            {
                deviceId,
                sourceBranch = proof.SourceBranch,
                sourceSha = proof.SourceSha,
                targetBranch = proof.TargetBranch,
                mergeCommitSha = proof.MergeCommitSha,
                targetHeadSha = proof.RemoteBaseSha,
                reviewRunId = proof.ReviewRunId,
                resultCode = "TaskClosed"
            })));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Failure<RemoteLandingProof>(
                "The task changed while the remote merge was being reconciled. Refresh and retry.", ErrorKind.Conflict);
        }
        catch (DbUpdateException)
        {
            return Result.Failure<RemoteLandingProof>(
                "A concurrent remote landing proof was recorded for this task. Read the task state before retrying.",
                ErrorKind.Conflict);
        }

        await transaction.CommitAsync(ct);
        return Result.Ok(proof);
    }
}