namespace ProjectBeacon.Application.Devices;

using Application.Common;
using Application.Persistence;
using Application.Projects;
using Domain.Common;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Remote-landing pipeline step «сверка»: validates the reported merge identity, verifies the
/// reporting device, project, Git policy and runtime-attachment boundary, and detects an
/// already-recorded remote landing proof before any comparison or application happens.
/// </summary>
internal static class DeviceRemoteLandingReconcileStep
{
    /// <summary>Boundary state verified for one reconciliation request.</summary>
    internal sealed record Verified(
        Project Project,
        ProjectGitPolicyDto GitPolicy,
        RemoteLandingProof? AlreadyRecordedProof);

    /// <summary>
    /// Validates the reported merge identity. Runs before any database work starts.
    /// </summary>
    public static Result Validate(
        Guid deviceId,
        DeviceRemoteLandingReconciliationRequest request)
    {
        if (deviceId == Guid.Empty || request.ProjectId == Guid.Empty
            || request.TaskId == Guid.Empty || request.ReviewRunId == Guid.Empty)
            return Result.Failure(
                "Device, project, task, and review identifiers are required.", ErrorKind.Validation);

        if (request.VerifiedAtUtc > DateTime.UtcNow.AddMinutes(2)
            || request.MergedAtUtc > DateTime.UtcNow.AddMinutes(2)
            || request.MergedAtUtc == default || request.VerifiedAtUtc == default)
            return Result.Failure(
                "GitHub merge and workstation verification timestamps are invalid.", ErrorKind.Validation);

        return Result.Ok();
    }

    public static async Task<Result<Verified>> ReconcileAsync(
        IBeaconDb db,
        Guid deviceId,
        DeviceRemoteLandingReconciliationRequest request,
        CancellationToken ct)
    {
        var device = await db.DaemonDevices.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == deviceId, ct);
        if (device is null || device.IsRevoked
            || !WorkstationCapabilities.Supports(device.ProbeJson, WorkstationCapabilities.AutoSyncV1))
            return Result.Forbidden<Verified>(
                "An active AutoSync-capable device token is required.");

        var project = await db.Projects.IgnoreQueryFilters()
            .FirstOrDefaultAsync(item => item.Id == request.ProjectId, ct);
        if (project is null)
            return Result.Failure<Verified>(
                "Project not found.", ErrorKind.NotFound);
        if (!ProjectGitPolicyCatalog.TryRead(
            project.GitPolicyJson, project.GitPolicyRevision, out var gitPolicy))
            return Result.Forbidden<Verified>(
                "The project Git policy is invalid; remote landing reconciliation is disabled.");

        if (!gitPolicy.AutoSyncEnabled
            && !WorkstationCapabilities.Supports(
                device.ProbeJson, WorkstationCapabilities.RemoteLandingReconcileV1))
            return Result.Forbidden<Verified>(
                "This workstation does not advertise the AutoSync-independent remote landing protocol.");

        var runtimeAttached = await db.ProjectRuntimes.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(runtime => runtime.ProjectId == request.ProjectId
                && runtime.DeviceId == deviceId, ct);
        if (!runtimeAttached)
            return Result.Forbidden<Verified>(
                "The device is not attached to the requested project.");

        var existing = await db.RemoteLandingProofs.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(proof => proof.ProjectId == request.ProjectId
                && proof.TaskId == request.TaskId, ct);
        if (existing is not null)
        {
            if (Matches(existing, deviceId, request))
                return Result.Ok(new Verified(project, gitPolicy, existing));
            return Result.Failure<Verified>(
                "A different remote landing proof is already recorded for this task.", ErrorKind.Conflict);
        }

        return Result.Ok(new Verified(project, gitPolicy, null));
    }

    private static bool Matches(
        RemoteLandingProof proof,
        Guid deviceId,
        DeviceRemoteLandingReconciliationRequest request) =>
        proof.DeviceId == deviceId
        && proof.ReviewRunId == request.ReviewRunId
        && string.Equals(proof.GitHubRepository, request.Repository, StringComparison.OrdinalIgnoreCase)
        && proof.PullRequestNumber == request.PullRequestNumber
        && string.Equals(proof.PullRequestUrl, request.PullRequestUrl, StringComparison.Ordinal)
        && string.Equals(proof.SourceBranch, request.SourceBranch, StringComparison.Ordinal)
        && string.Equals(proof.TargetBranch, request.TargetBranch, StringComparison.Ordinal)
        && string.Equals(proof.SourceSha, request.SourceSha, StringComparison.OrdinalIgnoreCase)
        && string.Equals(proof.MergeCommitSha, request.MergeCommitSha, StringComparison.OrdinalIgnoreCase)
        && string.Equals(proof.RemoteBaseSha, request.RemoteBaseSha, StringComparison.OrdinalIgnoreCase);
}