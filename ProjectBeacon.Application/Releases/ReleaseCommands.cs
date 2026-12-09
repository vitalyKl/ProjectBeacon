namespace ProjectBeacon.Application.Releases;

using Application.Authorization;
using Domain.Enums;

public sealed record ReleaseDto(
    Guid Id,
    Guid ProjectId,
    string Name,
    string? Description,
    string? TargetVersion,
    string TargetBranch,
    ReleaseStatus Status,
    int Order,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    DateTime? PublishedAt,
    int Revision,
    int MilestoneCount,
    ReleasePreparationStatus PreparationStatus = ReleasePreparationStatus.NotStarted,
    int PreparationRevision = 1,
    Guid? PreparationDeviceId = null,
    Guid? CandidateId = null,
    Guid? PreparationCommandId = null,
    Guid? VerificationCommandId = null,
    string? PreparationResultJson = null,
    string? PreparationError = null,
    ReleasePublicationStatus PublicationStatus = ReleasePublicationStatus.NotStarted,
    int PublicationRevision = 1,
    bool PublicationTagPushed = false,
    string? PublicationError = null,
    string? PublishedTagName = null,
    long? DeploymentWorkflowRunId = null,
    string? DeploymentWorkflowRunUrl = null,
    string? DeployedVersion = null,
    string? DeployedCommitSha = null,
    DateTime? DeployedAtUtc = null,
    ReleaseCandidateEvidenceDto? CandidateEvidence = null);

public sealed record ReleaseCandidateEvidenceDto(
    Guid CandidateId,
    string Version,
    string TagName,
    string TargetBranch,
    string BaseSha,
    string PreparedCommitSha,
    string CandidateSha,
    string CandidateTreeSha,
    int VersionPolicyRevision,
    int ReleaseRevision,
    string ManifestSha256,
    DateTime PreparedAtUtc,
    int SchemaVersion,
    int MilestoneCount,
    int TaskCount,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<ReleaseCandidateTaskEvidenceDto> Tasks);

public sealed record ReleaseCandidateTaskEvidenceDto(
    Guid TaskId,
    Guid MilestoneId,
    string Title,
    string Status,
    ReleaseReviewEvidenceDto? LatestReviewRun,
    ReleaseLocalLandingEvidenceDto? LatestLocalLandingAttempt,
    ReleaseExternalMergeEvidenceDto? ExternalMergeProof);

public sealed record ReleaseReviewEvidenceDto(
    Guid Id,
    string Status,
    string ReviewerType,
    DateTime StartedAt,
    DateTime? CompletedAt,
    bool IsCheckProof,
    bool IsLandingProof,
    string? CheckedSourceSha,
    string? CheckedTreeSha,
    string? CheckedBaseBranch);

public sealed record ReleaseLocalLandingEvidenceDto(
    Guid Id,
    Guid ReviewRunId,
    string Status,
    string SourceBranch,
    string SourceSha,
    string TargetBranch,
    string? TargetHeadSha,
    string? CandidateTreeSha,
    string? MergeCommitSha,
    string? RevertCommitSha,
    int? PostMergeCheckExitCode,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? PreviewedAt,
    DateTime? ExecutedAt,
    DateTime? RevertedAt);

public sealed record ReleaseExternalMergeEvidenceDto(
    Guid Id,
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
    DateTime VerifiedAtUtc);

public sealed record CreateReleaseRequest(
    string Name,
    string? Description,
    string? TargetVersion,
    string TargetBranch,
    int Order);

public sealed record CreateReleaseCommand(Guid ProjectId, CreateReleaseRequest Request, ActorContext Actor);
public sealed record UpdateReleaseRequest(
    Guid ReleaseId, Guid ProjectId, string? Name, string? Description, string? TargetVersion,
    string? TargetBranch, int? Order, int ExpectedRevision);
public sealed record UpdateReleaseCommand(UpdateReleaseRequest Request, ActorContext Actor);
public sealed record SetReleaseStatusRequest(Guid ReleaseId, Guid ProjectId, ReleaseStatus Status, int ExpectedRevision);
public sealed record SetReleaseStatusCommand(SetReleaseStatusRequest Request, ActorContext Actor);
public sealed record DeleteReleaseRequest(Guid ReleaseId, Guid ProjectId);
public sealed record DeleteReleaseCommand(DeleteReleaseRequest Request, ActorContext Actor);
public sealed record GetReleaseRequest(Guid ReleaseId, Guid ProjectId);
public sealed record GetReleaseCommand(GetReleaseRequest Request, ActorContext Actor);
public sealed record ListProjectReleasesRequest(Guid ProjectId);
public sealed record ListProjectReleasesCommand(ListProjectReleasesRequest Request, ActorContext Actor);

public sealed record SetMilestoneReleaseRequest(
    Guid MilestoneId, Guid ProjectId, Guid? ReleaseId, int ExpectedRevision);
public sealed record SetMilestoneReleaseCommand(SetMilestoneReleaseRequest Request, ActorContext Actor);
