namespace ProjectBeacon.Application.Tasks;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Releases;
using Domain.Entities.Evals;
using Domain.Entities.Roadmap;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>Requests a read-only project delivery overview.</summary>
public sealed record GetDeliveryOverviewRequest(Guid ProjectId);

public sealed record GetDeliveryOverviewCommand(
    GetDeliveryOverviewRequest Request,
    ActorContext Actor) : ICommand<Result<DeliveryOverviewDto>>;

public sealed record DeliveryReviewEvidenceDto(
    Guid ReviewRunId,
    string ReviewerType,
    string Status,
    bool IsCheckProof,
    bool IsLandingProof,
    string? SourceSha,
    string? TreeSha,
    string? BaseBranch,
    DateTime StartedAtUtc,
    DateTime? CompletedAtUtc);

public sealed record DeliveryLandingEvidenceDto(
    Guid LandingAttemptId,
    string Status,
    string SourceBranch,
    string SourceSha,
    string ReviewTreeSha,
    string TargetBranch,
    string? TargetHeadSha,
    string? CandidateTreeSha,
    string? MergeCommitSha,
    string? RevertCommitSha,
    int? PostMergeCheckExitCode,
    string? FailureCode,
    string? EscalationCode,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public sealed record DeliveryExternalMergeEvidenceDto(
    Guid RemoteLandingProofId,
    string Repository,
    int PullRequestNumber,
    string PullRequestUrl,
    string SourceBranch,
    string TargetBranch,
    string SourceSha,
    string MergeCommitSha,
    string RemoteBaseSha,
    DateTime MergedAtUtc,
    DateTime VerifiedAtUtc);

public sealed record DeliveryCandidateEvidenceDto(
    Guid ReleaseId,
    string ReleaseName,
    string? TargetVersion,
    string ReleaseStatus,
    Guid CandidateId,
    int SnapshotSchemaVersion,
    string TagName,
    string TargetBranch,
    string BaseSha,
    string PreparedCommitSha,
    string CandidateSha,
    string CandidateTreeSha,
    string ManifestSha256,
    DateTime PreparedAtUtc,
    string CapturedTaskStatus,
    bool MatchesCurrentTaskEvidence,
    IReadOnlyList<string> Warnings);

public sealed record DeliveryTaskDto(
    Guid TaskId,
    string Title,
    TaskItemStatus Status,
    TaskPipelineStage? PipelineStage,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc,
    string TaskBranch,
    DeliveryReviewEvidenceDto? Review,
    DeliveryLandingEvidenceDto? LocalLanding,
    DeliveryExternalMergeEvidenceDto? ExternalMerge,
    IReadOnlyList<DeliveryCandidateEvidenceDto> ReleaseCandidates);

public sealed record DeliveryOverviewDto(
    string ProjectName,
    DateTime GeneratedAtUtc,
    bool ReleaseManagementEnabled,
    bool TasksTruncated,
    bool CandidateSnapshotsTruncated,
    int TotalTasks,
    int ReviewedTasks,
    int LocallyLandedTasks,
    int ExternallyMergedTasks,
    int CandidateLinkedTasks,
    IReadOnlyList<DeliveryTaskDto> Tasks);

/// <summary>
/// Aggregates the immutable and latest task delivery evidence into one read-only view.
/// It never creates or changes a review, landing, merge, or release record.
/// </summary>
public sealed class GetDeliveryOverviewHandler
{
    private const int TaskLimit = 100;
    private const int CandidateSnapshotLimit = 100;

    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetDeliveryOverviewHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<DeliveryOverviewDto>> HandleAsync(
        GetDeliveryOverviewCommand command,
        CancellationToken ct = default)
    {
        var projectId = command.Request.ProjectId;
        if (projectId == Guid.Empty)
            return Result.Failure<DeliveryOverviewDto>(
                "Project id is required.", ErrorKind.Validation);

        await using var db = _dbFactory.CreateDbContext();
        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Task, AuthAction.Read,
            projectId: projectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<DeliveryOverviewDto>(permission);

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == projectId, ct);
        if (project is null)
            return Result.Failure<DeliveryOverviewDto>(
                "Project not found.", ErrorKind.NotFound);

        var releaseManagementEnabled =
            ProjectVersionPolicyCatalog.TryRead(project.VersionPolicyJson, out var versionPolicy, out _)
            && versionPolicy.ReleaseManagementEnabled;

        // Delivery is relevant to pipeline tasks, milestone-scoped work, and hotfixes.
        // Bound the overview so a large project cannot turn this read model into an
        // unbounded history export. Task Detail remains the complete per-task record.
        var taskRows = await db.Tasks.AsNoTracking()
            .Where(task => task.ProjectId == projectId
                && (task.PipelineStage != null
                    || task.MilestoneId != null
                    || task.HotfixSourceReleaseId != null
                    || task.VersionImpact != null))
            .OrderByDescending(task => task.CompletedAt ?? task.CreatedAt)
            .ThenByDescending(task => task.Id)
            .Take(TaskLimit + 1)
            .ToListAsync(ct);

        var tasksTruncated = taskRows.Count > TaskLimit;
        var tasks = taskRows.Take(TaskLimit).ToArray();
        var taskIds = tasks.Select(task => task.Id).ToArray();

        List<ReviewRun> reviewRows = [];
        List<LandingAttempt> landingRows = [];
        List<RemoteLandingProof> remoteProofRows = [];
        List<ReviewVerdict> verdictRows = [];
        if (taskIds.Length > 0)
        {
            reviewRows = await db.ReviewRuns.AsNoTracking()
                .Where(run => run.ProjectId == projectId && taskIds.Contains(run.TaskId))
                .ToListAsync(ct);
            landingRows = await db.LandingAttempts.AsNoTracking()
                .Where(attempt => attempt.ProjectId == projectId && taskIds.Contains(attempt.TaskId))
                .ToListAsync(ct);
            remoteProofRows = await db.RemoteLandingProofs.AsNoTracking()
                .Where(proof => proof.ProjectId == projectId && taskIds.Contains(proof.TaskId))
                .ToListAsync(ct);
            verdictRows = await db.ReviewVerdicts.AsNoTracking()
                .Where(verdict => verdict.ProjectId == projectId && taskIds.Contains(verdict.TaskId))
                .ToListAsync(ct);
        }

        var latestReviews = reviewRows
            .GroupBy(run => run.TaskId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .First());
        var latestLandings = landingRows
            .GroupBy(attempt => attempt.TaskId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(attempt => attempt.CreatedAt)
                    .ThenByDescending(attempt => attempt.Id)
                    .First());
        var latestVerdicts = verdictRows
            .GroupBy(verdict => verdict.TaskId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(verdict => verdict.CreatedAt)
                    .ThenByDescending(verdict => verdict.Id)
                    .First());

        var releaseCandidatesByTask = new Dictionary<Guid, List<DeliveryCandidateEvidenceDto>>();
        var candidateSnapshotsTruncated = false;
        if (releaseManagementEnabled)
        {
            var snapshotRows = await db.ReleaseCandidateSnapshots.AsNoTracking()
                .Where(snapshot => snapshot.ProjectId == projectId)
                .OrderByDescending(snapshot => snapshot.PreparedAtUtc)
                .ThenByDescending(snapshot => snapshot.Id)
                .Take(CandidateSnapshotLimit + 1)
                .ToListAsync(ct);
            candidateSnapshotsTruncated = snapshotRows.Count > CandidateSnapshotLimit;
            var snapshots = snapshotRows.Take(CandidateSnapshotLimit).ToArray();
            var releaseIds = snapshots.Select(snapshot => snapshot.ReleaseId).Distinct().ToArray();
            var releases = releaseIds.Length == 0
                ? new Dictionary<Guid, Release>()
                : await db.Releases.AsNoTracking()
                    .Where(release => release.ProjectId == projectId && releaseIds.Contains(release.Id))
                    .ToDictionaryAsync(release => release.Id, ct);
            var includedTaskIds = taskIds.ToHashSet();

            foreach (var snapshot in snapshots)
            {
                if (!releases.TryGetValue(snapshot.ReleaseId, out var release)
                    || release.CandidateId != snapshot.CandidateId)
                    continue;

                var candidateEvidence = ReleaseCandidateEvidenceProjection.ToDto(snapshot);
                foreach (var taskEvidence in candidateEvidence.Tasks)
                {
                    if (!includedTaskIds.Contains(taskEvidence.TaskId))
                        continue;

                    var task = tasks.First(item => item.Id == taskEvidence.TaskId);
                    latestReviews.TryGetValue(task.Id, out var latestReview);
                    latestLandings.TryGetValue(task.Id, out var latestLanding);
                    var currentExternalProof = ResolveExternalProof(
                        task, latestReview, latestLanding,
                        latestVerdicts.GetValueOrDefault(task.Id), remoteProofRows);

                    var expectedReviewId = latestLanding?.ReviewRunId
                        ?? latestReview?.Id;
                    var reviewMatches = taskEvidence.ReviewProof?.ReviewRunId == expectedReviewId;
                    var landingMatches = taskEvidence.LocalLanding is null
                        ? latestLanding is null
                        : latestLanding is not null
                            && taskEvidence.LocalLanding.LandingAttemptId == latestLanding.Id
                            && string.Equals(
                                taskEvidence.LocalLanding.Status,
                                latestLanding.Status.ToString(),
                                StringComparison.Ordinal)
                            && string.Equals(
                                taskEvidence.LocalLanding.SourceSha,
                                latestLanding.SourceSha,
                                StringComparison.OrdinalIgnoreCase)
                            && string.Equals(
                                taskEvidence.LocalLanding.TargetBranch,
                                latestLanding.TargetBranch,
                                StringComparison.Ordinal)
                            && string.Equals(
                                taskEvidence.LocalLanding.CandidateTreeSha,
                                latestLanding.CandidateTreeSha,
                                StringComparison.OrdinalIgnoreCase)
                            && string.Equals(
                                taskEvidence.LocalLanding.MergeCommitSha,
                                latestLanding.MergeCommitSha,
                                StringComparison.OrdinalIgnoreCase)
                            && taskEvidence.LocalLanding.PostMergeCheckExitCode
                                == latestLanding.PostMergeCheckExitCode
                            && taskEvidence.LocalLanding.UpdatedAtUtc == latestLanding.UpdatedAt;
                    var externalMatches = taskEvidence.ExternalMerge?.RemoteLandingProofId
                        == currentExternalProof?.Id;
                    var statusMatches = string.Equals(
                        taskEvidence.Status, task.Status.ToString(), StringComparison.Ordinal);
                    var schemaMatches = candidateEvidence.TaskEvidenceCaptured
                        && candidateEvidence.SnapshotSchemaVersion == 2;

                    var candidate = new DeliveryCandidateEvidenceDto(
                        snapshot.ReleaseId,
                        release.Name,
                        release.TargetVersion,
                        release.Status.ToString(),
                        snapshot.CandidateId,
                        candidateEvidence.SnapshotSchemaVersion,
                        snapshot.TagName,
                        snapshot.TargetBranch,
                        snapshot.BaseSha,
                        snapshot.PreparedCommitSha,
                        snapshot.CandidateSha,
                        snapshot.CandidateTreeSha,
                        snapshot.ManifestSha256,
                        snapshot.PreparedAtUtc,
                        taskEvidence.Status,
                        schemaMatches && reviewMatches && landingMatches && externalMatches && statusMatches,
                        candidateEvidence.Warnings);

                    if (!releaseCandidatesByTask.TryGetValue(task.Id, out var list))
                        releaseCandidatesByTask[task.Id] = list = [];
                    list.Add(candidate);
                }
            }
        }

        var rows = new List<DeliveryTaskDto>(tasks.Length);
        foreach (var task in tasks)
        {
            latestReviews.TryGetValue(task.Id, out var review);
            latestLandings.TryGetValue(task.Id, out var landing);
            var verdict = latestVerdicts.GetValueOrDefault(task.Id);
            var external = ResolveExternalProof(task, review, landing, verdict, remoteProofRows);

            var reviewDto = review is null
                ? null
                : new DeliveryReviewEvidenceDto(
                    review.Id,
                    review.ReviewerType.ToString(),
                    review.Status.ToString(),
                    review.IsCheckProof(),
                    review.IsLandingProof(),
                    review.CheckedSourceSha,
                    review.CheckedTreeSha,
                    review.CheckedBaseBranch,
                    review.StartedAt,
                    review.CompletedAt);
            var landingDto = landing is null
                ? null
                : new DeliveryLandingEvidenceDto(
                    landing.Id,
                    landing.Status.ToString(),
                    landing.SourceBranch,
                    landing.SourceSha,
                    landing.ReviewTreeSha,
                    landing.TargetBranch,
                    landing.TargetHeadSha,
                    landing.CandidateTreeSha,
                    landing.MergeCommitSha,
                    landing.RevertCommitSha,
                    landing.PostMergeCheckExitCode,
                    landing.FailureCode,
                    landing.EscalationCode,
                    landing.CreatedAt,
                    landing.UpdatedAt);
            var externalDto = external is null
                ? null
                : new DeliveryExternalMergeEvidenceDto(
                    external.Id,
                    external.GitHubRepository,
                    external.PullRequestNumber,
                    external.PullRequestUrl,
                    external.SourceBranch,
                    external.TargetBranch,
                    external.SourceSha,
                    external.MergeCommitSha,
                    external.RemoteBaseSha,
                    external.MergedAtUtc,
                    external.VerifiedAtUtc);

            rows.Add(new DeliveryTaskDto(
                task.Id,
                task.Title,
                task.Status,
                task.PipelineStage,
                task.CreatedAt,
                task.CompletedAt,
                $"beacon/task/{task.Id:N}",
                reviewDto,
                landingDto,
                externalDto,
                releaseCandidatesByTask.GetValueOrDefault(task.Id) ?? []));
        }

        return Result.Ok(new DeliveryOverviewDto(
            project.Name,
            DateTime.UtcNow,
            releaseManagementEnabled,
            tasksTruncated,
            candidateSnapshotsTruncated,
            rows.Count,
            rows.Count(row => row.Review is { IsCheckProof: true } or { IsLandingProof: true }),
            rows.Count(row => row.LocalLanding?.Status == "Landed"),
            rows.Count(row => row.ExternalMerge is not null),
            rows.Count(row => row.ReleaseCandidates.Count > 0),
            rows));
    }

    private static RemoteLandingProof? ResolveExternalProof(
        TaskItem task,
        ReviewRun? latestReview,
        LandingAttempt? latestLanding,
        ReviewVerdict? latestVerdict,
        IReadOnlyCollection<RemoteLandingProof> proofs)
    {
        if (latestLanding is not null)
        {
            return proofs.SingleOrDefault(proof =>
                proof.ProjectId == task.ProjectId
                && proof.TaskId == task.Id
                && proof.ReviewRunId == latestLanding.ReviewRunId
                && proof.SourceSha == latestLanding.SourceSha
                && proof.DeviceId == latestLanding.DeviceId
                && proof.TargetBranch == latestLanding.TargetBranch);
        }

        // External GitHub merges can be reconciled without a local GitLand attempt.
        // In that path, bind the proof to the exact latest approved landing ReviewRun.
        if (task.Status != TaskItemStatus.Done
            || task.PipelineStage != TaskPipelineStage.Closed
            || latestReview is null
            || !latestReview.IsLandingProof()
            || latestVerdict?.Kind != ReviewVerdictKind.Approve
            || latestReview.StartedAt < latestVerdict.CreatedAt)
            return null;

        return proofs.SingleOrDefault(proof =>
            proof.ProjectId == task.ProjectId
            && proof.TaskId == task.Id
            && proof.ReviewRunId == latestReview.Id
            && proof.SourceSha == latestReview.CheckedSourceSha
            && proof.DeviceId == latestReview.CheckedDeviceId
            && proof.TargetBranch == latestReview.CheckedBaseBranch);
    }
}
