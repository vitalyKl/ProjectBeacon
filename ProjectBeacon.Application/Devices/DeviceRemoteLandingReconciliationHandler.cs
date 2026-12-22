namespace ProjectBeacon.Application.Devices;

using Application.Common;
using Application.Persistence;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>Exact GitHub merge evidence reported by the task's pinned workstation.</summary>
public sealed record DeviceRemoteLandingReconciliationRequest(
    Guid ProjectId,
    Guid TaskId,
    Guid ReviewRunId,
    string Repository,
    int PullRequestNumber,
    string PullRequestUrl,
    string SourceBranch,
    string TargetBranch,
    string SourceSha,
    string MergeCommitSha,
    string RemoteBaseSha,
    DateTime MergedAtUtc,
    DateTime VerifiedAtUtc,
    Guid? LandingAttemptId = null,
    string? MergeRequestId = null,
    string? CandidateTreeSha = null,
    int? PostMergeCheckExitCode = null,
    string? PostMergeCheckOutputHash = null);

/// <summary>Exact GitHub asynchronous merge failure reported by the pinned workstation.</summary>
public sealed record DeviceRemoteLandingFailureRequest(
    Guid ProjectId,
    Guid TaskId,
    Guid LandingAttemptId,
    Guid ReviewRunId,
    string Repository,
    int PullRequestNumber,
    string PullRequestUrl,
    string SourceBranch,
    string TargetBranch,
    string SourceSha,
    string? MergeRequestId,
    DateTime VerifiedAtUtc,
    string FailureCode = "GitHubAsyncMergeFailed",
    string PullRequestState = "OPEN");

public sealed record DeviceRemoteLandingFailureResult(
    Guid LandingAttemptId,
    Guid ProjectId,
    Guid TaskId,
    string FailureCode,
    string AttemptStatus);

public sealed record DeviceRemoteLandingStatusRequest(
    Guid ProjectId,
    Guid TaskId,
    Guid LandingAttemptId,
    Guid ReviewRunId,
    string Repository,
    int PullRequestNumber,
    string PullRequestUrl,
    string SourceBranch,
    string TargetBranch,
    string SourceSha,
    string MergeRequestId,
    string MergeRequestStatus,
    string PullRequestState,
    DateTime VerifiedAtUtc);

public sealed record DeviceRemoteLandingStatusResult(
    Guid LandingAttemptId,
    Guid ProjectId,
    Guid TaskId,
    string MergeRequestStatus,
    bool AlreadyRecorded);

public sealed record DeviceRemoteLandingReconciliationResult(
    Guid ProofId,
    Guid ProjectId,
    Guid TaskId,
    int PullRequestNumber,
    string PullRequestUrl,
    string SourceSha,
    string MergeCommitSha,
    string TargetBranch,
    string RemoteBaseSha,
    string TaskStatus,
    string PipelineStage,
    bool AlreadyRecorded);

/// <summary>
/// Records a workstation-verified GitHub PR merge only when it matches the task's immutable
/// workstation pin and latest successful Review proof. It never invokes a Git merge or GH merge.
/// </summary>
public sealed class ReconcileDeviceRemoteLandingHandler
{
    private readonly IBeaconDbFactory _dbFactory;

    public ReconcileDeviceRemoteLandingHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    /// <summary>
    /// Records a definitive GitHub async merge failure for the exact queued request.
    /// This is a device-originated status report, never an instruction to merge or mutate refs.
    /// </summary>
    public Task<Result<DeviceRemoteLandingFailureResult>> ReportFailureAsync(
        Guid deviceId,
        DeviceRemoteLandingFailureRequest request,
        CancellationToken ct = default)
        => DeviceRemoteLandingFailureReporter.ReportAsync(_dbFactory, deviceId, request, ct);


    /// <summary>
    /// Persists the pinned workstation's observation that the exact pending GitHub
    /// async merge request entered the merge queue. This transition is monotonic:
    /// it neither closes the task nor records a successful landing proof.
    /// </summary>
    public Task<Result<DeviceRemoteLandingStatusResult>> ReportAsyncMergeStatusAsync(
        Guid deviceId,
        DeviceRemoteLandingStatusRequest request,
        CancellationToken ct = default)
        => DeviceRemoteLandingMergeStatusReporter.ReportAsync(_dbFactory, deviceId, request, ct);

    public async Task<Result<DeviceRemoteLandingReconciliationResult>> HandleAsync(
        Guid deviceId,
        DeviceRemoteLandingReconciliationRequest request,
        CancellationToken ct = default)
    {
        var validation = DeviceRemoteLandingReconcileStep.Validate(deviceId, request);
        if (!validation.Success)
            return Result.Failure<DeviceRemoteLandingReconciliationResult>(validation);

        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, request.ProjectId, ct))
                return Result.Failure<DeviceRemoteLandingReconciliationResult>(
                    "Project not found.", ErrorKind.NotFound);

            var verified = await DeviceRemoteLandingReconcileStep.ReconcileAsync(db, deviceId, request, ct);
            if (!verified.Success)
                return Result.Failure<DeviceRemoteLandingReconciliationResult>(verified.Error!, verified.Kind);
            if (verified.Value!.AlreadyRecordedProof is { } recordedProof)
                return DeviceRemoteLandingReportStep.Build(
                    recordedProof, TaskItemStatus.Done, TaskPipelineStage.Closed, alreadyRecorded: true);

            var project = verified.Value.Project;
            var gitPolicy = verified.Value.GitPolicy;

            var compared = await DeviceRemoteLandingCompareStep.CompareAsync(
                db, deviceId, request, project, gitPolicy, ct);
            if (!compared.Success)
                return Result.Failure<DeviceRemoteLandingReconciliationResult>(compared.Error!, compared.Kind);

            var task = compared.Value!;

            var applied = await DeviceRemoteLandingApplyStep.ApplyAsync(
                db, transaction, task, project, deviceId, request, ct);
            if (!applied.Success)
                return Result.Failure<DeviceRemoteLandingReconciliationResult>(applied.Error!, applied.Kind);

            var proof = applied.Value!;
            return DeviceRemoteLandingReportStep.Build(
                proof, task.Status, task.PipelineStage ?? TaskPipelineStage.None, alreadyRecorded: false);

        });
    }
}
