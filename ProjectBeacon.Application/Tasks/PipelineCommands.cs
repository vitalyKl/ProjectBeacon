namespace ProjectBeacon.Application.Tasks;

using Application.Authorization;
using Application.Common;
using Application.Devices;
using Domain.Enums;

/// <summary>Subtask row returned by the pipeline.</summary>
public record SubtaskDto(
    Guid Id,
    string Instructions,
    SubtaskStatus Status,
    string? DiffRef,
    string? Summary,
    int ReopenCount,
    IReadOnlyList<string> AllowedMcpTools,
    IReadOnlyList<string> AllowedPaths,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    Guid? TaskPhaseId = null,
    string? ProfileKey = null,
    bool WakePlannerAfter = false,
    string? ProfileName = null,
    string AgentMode = "Act");

/// <summary>One pipeline session, including role, status, prompt context and retry attempt lineage.</summary>
public record PipelineSessionDto(
    Guid Id,
    Guid TaskId,
    Guid? SubtaskId,
    PipelineRole Role,
    SessionStatus Status,
    Guid? ModelBackendId,
    string? LaunchSpec,
    string PromptContext,
    DateTime? LaunchedAt,
    DateTime? ClosedAt,
    string ActivityJson = "{}",
    DateTime? LastActivityAt = null,
    string? FailureReason = null,
    bool CanLaunch = false,
    string? LaunchBlockedReason = null,
    bool HasExternalResult = false,
    bool IsQueued = false,
    string? ModelName = null,
    string AgentMode = "Act",
    int AttemptNumber = 1,
    Guid? RetryOfSessionId = null);

/// <summary>A recorded review verdict for a task, optionally aimed at one subtask.</summary>
public record ReviewVerdictDto(
    Guid Id,
    Guid TaskId,
    Guid? SubtaskId,
    ReviewVerdictKind Kind,
    string Note,
    DateTime CreatedAt);

/// <summary>
/// Safe metadata for a task's latest review run. Local artifact references and actor identifiers are excluded.
/// </summary>
public record ReviewRunProofDto(
    Guid Id,
    ReviewerType ReviewerType,
    ReviewRunStatus Status,
    DateTime StartedAt,
    DateTime? CompletedAt,
    bool IsCheckProof,
    bool IsLandingProof,
    string? CheckedSourceSha,
    string? CheckedTreeSha,
    string? CheckedBaseBranch);

/// <summary>Immutable external GitHub merge evidence for a task's reviewed branch.</summary>
public record RemoteLandingProofDto(
    string GitHubRepository,
    int PullRequestNumber,
    string PullRequestUrl,
    string SourceBranch,
    string TargetBranch,
    string SourceSha,
    string MergeCommitSha,
    string RemoteBaseSha,
    DateTime MergedAtUtc,
    DateTime VerifiedAtUtc);

/// <summary>Task pipeline snapshot: stage, subtasks, sessions, verdicts, and delivery proof.</summary>
public record PipelineStateDto(
    Guid TaskId,
    string Title,
    TaskItemStatus Status,
    TaskPipelineStage? Stage,
    string? ReviewNotes,
    IReadOnlyList<SubtaskDto> Subtasks,
    IReadOnlyList<PipelineSessionDto> Sessions,
    IReadOnlyList<ReviewVerdictDto> Verdicts,
    bool CanStart = false,
    string? StartBlockedReason = null,
    PipelinePreflightDto? Preflight = null,
    LandingAttemptDto? LatestLandingAttempt = null,
    RemoteLandingProofDto? RemoteLandingProof = null,
    ReviewRunProofDto? LatestReviewRun = null);

/// <summary>Server-computed availability of a supported workstation executor and role models.</summary>
public record PipelineWorkstationOptionDto(
    Guid DeviceId,
    string DeviceName,
    bool IsOnline);

public record PipelinePreflightDto(
    bool HasNativeWorkstation,
    bool HasOnlineNativeWorkstation,
    bool PlannerModelConfigured,
    bool ActorModelConfigured,
    bool ReviewModelConfigured,
    int? LastKnownRepositoryBehind = null,
    string? LastKnownRepositoryBranch = null,
    DateTime? LastKnownRepositoryStatusAt = null,
    Guid? PipelineDeviceId = null,
    bool PipelineGitSyncSupported = false,
    bool RepositorySyncInProgress = false,
    bool RepositorySyncBlocked = false,
    GitSyncRefusalCode? LastKnownRepositoryReasonCode = null,
    string? PipelineWorkstationBlockedReason = null,
    IReadOnlyList<PipelineWorkstationOptionDto>? AvailableWorkstations = null,
    bool IsWorkstationFixed = false,
    bool HasSupportedWorkstation = false,
    bool HasOnlineSupportedWorkstation = false);

/// <summary>Finds the most recently active pipeline for the current project.</summary>
public record GetLivePipelineTaskRequest(Guid ProjectId);
public record GetLivePipelineTaskCommand(GetLivePipelineTaskRequest Request) : ICommand<Result<Guid?>>;

/// <summary>Identifies the task whose pipeline should start.</summary>
public record StartPipelineRequest(Guid TaskId, Guid? DeviceId = null);

/// <summary>Starts the pipeline for a task and returns the created session.</summary>
public record StartPipelineCommand(StartPipelineRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineSessionDto>>;

/// <summary>Instructions and optional tool and path limits for a new subtask.</summary>
public record CreateSubtaskRequest(
    Guid TaskId,
    string Instructions,
    IReadOnlyList<string>? AllowedMcpTools = null,
    IReadOnlyList<string>? AllowedPaths = null,
    string? Profile = null,
    bool WakePlannerAfter = false,
    IReadOnlyList<string>? OptionalMcpTools = null);

/// <summary>Creates a subtask on a task.</summary>
public record CreateSubtaskCommand(CreateSubtaskRequest Request, ActorContext Actor = default) : ICommand<Result<SubtaskDto>>;

/// <summary>Identifies the subtask an actor session should run.</summary>
public record StartActorSessionRequest(Guid TaskId, Guid SubtaskId);

/// <summary>Starts an actor session for a subtask.</summary>
public record StartActorSessionCommand(StartActorSessionRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineSessionDto>>;

/// <summary>Identifies a pipeline session to launch.</summary>
public record LaunchSessionRequest(Guid SessionId, Guid? DeviceId = null);

/// <summary>Launches an existing pipeline session.</summary>
public record LaunchSessionCommand(LaunchSessionRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineSessionDto>>;

/// <summary>Identifies a failed or closed session attempt to retry.</summary>
public record RetryPipelineSessionRequest(Guid SessionId);

/// <summary>Creates a new attempt using the original session prompt and role.</summary>
public record RetryPipelineSessionCommand(RetryPipelineSessionRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineSessionDto>>;

/// <summary>Diff reference and summary reported for a subtask.</summary>
public record ReportSubtaskResultRequest(Guid TaskId, Guid SubtaskId, string DiffRef, string Summary, string? Abstract = null);

/// <summary>Records a subtask result and returns pipeline state.</summary>
public record ReportSubtaskResultCommand(ReportSubtaskResultRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;

/// <summary>Reason a subtask failed.</summary>
public record FailSubtaskRequest(Guid TaskId, Guid SubtaskId, string Reason, string? Abstract = null);

/// <summary>Marks a subtask failed and returns pipeline state.</summary>
public record FailSubtaskCommand(FailSubtaskRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;

/// <summary>Identifies the task whose review stage should start.</summary>
public record StartReviewRequest(Guid TaskId, bool AutoLaunch = false);

/// <summary>Starts the review session for a task.</summary>
public record StartReviewCommand(StartReviewRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineSessionDto>>;

/// <summary>Verdict kind, note, and optional subtask for a review.</summary>
public record RecordReviewVerdictRequest(Guid TaskId, ReviewVerdictKind Kind, string Note, Guid? SubtaskId = null);

/// <summary>Records a review verdict and returns pipeline state.</summary>
public record RecordReviewVerdictCommand(RecordReviewVerdictRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;

/// <summary>Device, actor, and check command used to record a review check. CheckCommand is supplied only by human actors; token actors leave it empty and the project's pinned ReviewCheckCommand is used.</summary>
public record RecordReviewCheckRequest(Guid TaskId, Guid DeviceId, Guid ActorId, string? CheckCommand, string? Path = null);

/// <summary>Records a review check and returns pipeline state.</summary>
public record RecordReviewCheckCommand(RecordReviewCheckRequest Request, ActorContext Actor) : ICommand<Result<PipelineStateDto>>;

/// <summary>One server-owned landing attempt and its verified preview or execution state.</summary>
public record LandingAttemptDto(
    Guid Id,
    Guid TaskId,
    LandingAttemptStatus Status,
    string SourceBranch,
    string SourceSha,
    string ReviewTreeSha,
    Guid DeviceId,
    string? TargetBranch,
    string? TargetHeadSha,
    string? CandidateTreeSha,
    string? MergeCommitSha,
    string? RevertCommitSha,
    string? FailureCode,
    string? ConflictFilesJson,
    int? PostMergeCheckExitCode,
    string? PostMergeCheckOutputHash,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? EscalationCode = null,
    int GitPolicyRevision = 1);

/// <summary>Requests a verified preview for the approved task branch.</summary>
public record RequestLandingRequest(Guid TaskId, string Rationale);
public record RequestLandingCommand(RequestLandingRequest Request, ActorContext Actor)
    : ICommand<Result<LandingAttemptDto>>;

/// <summary>Identifies a landing attempt to inspect, execute, or revert.</summary>
public record GetLandingAttemptRequest(Guid TaskId, Guid LandingAttemptId);
public record GetLandingAttemptCommand(GetLandingAttemptRequest Request)
    : ICommand<Result<LandingAttemptDto>>;

/// <summary>Requests execution of a previously reviewed and previewed task landing.</summary>
public record ExecuteLandingRequest(Guid TaskId, Guid LandingAttemptId, bool Automatic = false);
public record ExecuteLandingCommand(ExecuteLandingRequest Request, ActorContext Actor)
    : ICommand<Result<LandingAttemptDto>>;

/// <summary>Requests a guarded revert of a previously landed attempt.</summary>
public record RevertLandingRequest(Guid TaskId, Guid LandingAttemptId, bool Automatic = false);
public record RevertLandingCommand(RevertLandingRequest Request, ActorContext Actor)
    : ICommand<Result<LandingAttemptDto>>;

/// <summary>Task to approve, with an optional note.</summary>
public record ApprovePipelineRequest(Guid TaskId, string? Note = null);

/// <summary>Approves a pipeline and returns its state.</summary>
public record ApprovePipelineCommand(ApprovePipelineRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;

/// <summary>Task to force-close and an optional reason.</summary>
public record ForceClosePipelineRequest(Guid TaskId, string? Reason = null);

/// <summary>Force-closes a pipeline using the trusted actor resolved by the server boundary.</summary>
public record ForceClosePipelineCommand(
    ForceClosePipelineRequest Request,
    ActorContext Actor,
    string? WorkerToken = null) : ICommand<Result<PipelineStateDto>>;

/// <summary>Stops one planner or review session (Actor work is cancelled by subtask).</summary>
public record CancelPipelineSessionRequest(Guid TaskId, Guid SessionId);
public record CancelPipelineSessionCommand(CancelPipelineSessionRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;

/// <summary>Stops an Actor subtask and returns it to Pending.</summary>
public record CancelSubtaskRequest(Guid TaskId, Guid SubtaskId);
public record CancelSubtaskCommand(CancelSubtaskRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;

/// <summary>Stops all current work and marks the pipeline cancelled.</summary>
public record CancelPipelineRequest(Guid TaskId);
public record CancelPipelineCommand(CancelPipelineRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;

/// <summary>Clears the current pipeline output and makes the task startable from Planning again.</summary>
public record RestartPipelineRequest(Guid TaskId);
public record RestartPipelineCommand(RestartPipelineRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;

/// <summary>Identifies the task whose pipeline state is requested.</summary>
public record GetPipelineRequest(Guid TaskId, Guid? DeviceId = null);

/// <summary>Loads pipeline state for a task.</summary>
public record GetPipelineCommand(GetPipelineRequest Request, ActorContext Actor = default) : ICommand<Result<PipelineStateDto>>;
