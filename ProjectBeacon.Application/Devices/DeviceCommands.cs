namespace ProjectBeacon.Application.Devices;

using Application.Common;
using Application.Authorization;
using Domain.Common;
using Domain.Enums;
/// <summary>
/// A workstation device. Token is the raw bcd_ value only on enroll or rotate. Other reads leave it empty.
/// </summary>
public record DaemonDeviceDto(
    Guid Id,
    string Name,
    Guid UserId,
    string Fingerprint,
    string TokenPrefix,
    string? Token,
    DateTime? LastHeartbeatAt,
    bool Online,
    string ProbeJson,
    string WorkstationJson,
    DateTime? RevokedAt,
    DateTime CreatedAt,
    long DesiredRevision = 0,
    long AppliedRevision = 0);
/// <summary>
/// A queued device command, its kind, status, payload, and result or error.
/// </summary>
public record WorkstationCommandDto(
    Guid Id,
    Guid DeviceId,
    Guid? ProjectId,
    Guid? RequestedByUserId,
    WorkstationCommandKind Kind,
    WorkstationCommandStatus Status,
    string PayloadJson,
    string? ResultJson,
    string? Error,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    string? LocalRoot = null,
    int Version = CommandProtocol.CurrentVersion,
    int Generation = 0);
/// <summary>
/// Runtime summary for project members and inherited organization Owner/Admin viewers; never includes the local path.
/// </summary>
public record RuntimeSummary(
    Guid Id,
    Guid ProjectId,
    Guid DeviceId,
    string DeviceName,
    bool DeviceOnline,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    bool GitSyncSupported = false,
    bool AutoSyncSupported = false);
/// <summary>
/// Runtime diagnostics for Project/Org Owner/Admin, system admin, or the device owner; adds the local root.
/// </summary>
public record RuntimeDiagnostics(
    Guid Id,
    Guid ProjectId,
    Guid DeviceId,
    string DeviceName,
    bool DeviceOnline,
    string LocalRoot,
    DateTime CreatedAt,
    DateTime? UpdatedAt);
/// <summary>
/// Name, fingerprint, and owning user. TotpCode is required when that user has TOTP enabled.
/// </summary>
public record CreateDeviceRequest(string Name, string Fingerprint, Guid UserId, string? TotpCode = null, ActorContext Actor = default);
/// <summary>
/// Command for create device.
/// </summary>
public record CreateDeviceCommand(CreateDeviceRequest Request) : ICommand<Result<DaemonDeviceDto>>;
/// <summary>
/// Fields for list devices.
/// </summary>
public record ListDevicesRequest(Guid UserId);
/// <summary>
/// Command for list devices.
/// </summary>
public record ListDevicesCommand(ListDevicesRequest Request) : ICommand<Result<IList<DaemonDeviceDto>>>;
/// <summary>
/// Fields for revoke device.
/// </summary>
public record RevokeDeviceRequest(Guid DeviceId, Guid UserId, ActorContext Actor = default);
/// <summary>
/// Command for revoke device.
/// </summary>
public record RevokeDeviceCommand(RevokeDeviceRequest Request) : ICommand<Result>;
/// <summary>
/// Fields for heartbeat device. InstanceId identifies the daemon process instance.
/// </summary>
public record HeartbeatDeviceRequest(Guid DeviceId, string? ProbeJson, string? WorkstationJson, string? InstanceId = null);
/// <summary>
/// Command for heartbeat device.
/// </summary>
public record HeartbeatDeviceCommand(HeartbeatDeviceRequest Request) : ICommand<Result<DaemonDeviceDto>>;
/// <summary>
/// Device, caller, command kind, optional JSON payload, and optional project.
/// TrustedCheckCommand is the server-verified review check command (RunReviewCheck only); it is
/// injected into the payload after sandboxing and must never come from client JSON.
/// </summary>
public record EnqueueCommandRequest(
    Guid DeviceId,
    Guid UserId,
    WorkstationCommandKind Kind,
    string? PayloadJson,
    Guid? ProjectId,
    string? TrustedCheckCommand = null)
{
    // Set only by server-side landing workflows. Generic API command endpoints cannot bind these.
    internal bool TrustedGitLand { get; init; }

    // Execute must match the policy snapshot revision after the project row has been locked
    // inside the command-creation transaction.
    internal int? TrustedGitPolicyRevision { get; init; }

    // ReleasePrepare is queued only by the server-authorized Release Management workflow.
    internal bool TrustedReleasePrepare { get; init; }
}
/// <summary>
/// Command for enqueue command.
/// </summary>
public record EnqueueCommandCommand(EnqueueCommandRequest Request) : ICommand<Result<WorkstationCommandDto>>;
/// <summary>
/// Device claiming its next command. Wait is how long the claim may block.
/// </summary>
public record ClaimNextCommandRequest(Guid DeviceId, TimeSpan? Wait, bool ControlOnly = false);
/// <summary>
/// Command for claim next command.
/// </summary>
public record ClaimNextCommandCommand(ClaimNextCommandRequest Request) : ICommand<Result<WorkstationCommandDto?>>;
/// <summary>
/// Device finishing a command: success, optional result JSON, and optional error.
/// Generation is the claim generation (Attempts + 1) the client received at claim.
/// </summary>
public record CompleteCommandRequest(Guid CommandId, Guid DeviceId, bool Success, string? ResultJson, string? Error, int? Generation = null, bool Cancelled = false);
/// <summary>
/// Command for complete command.
/// </summary>
public record CompleteCommandCommand(CompleteCommandRequest Request) : ICommand<Result<WorkstationCommandDto>>;
/// <summary>
/// Progress payload reported by a device for a running client-update attempt.
/// </summary>
public record ReportCommandProgressRequest(Guid CommandId, Guid DeviceId, int Generation, string ProgressJson);
/// <summary>Command for reporting daemon update progress.</summary>
public record ReportCommandProgressCommand(ReportCommandProgressRequest Request) : ICommand<Result<WorkstationCommandDto>>;
/// <summary>
/// Fields for get command.
/// </summary>
public record GetCommandRequest(Guid CommandId, Guid UserId);
/// <summary>
/// Command for get command.
/// </summary>
public record GetCommandCommand(GetCommandRequest Request) : ICommand<Result<WorkstationCommandDto>>;
/// <summary>
/// Fields for list commands.
/// </summary>
public record ListCommandsRequest(Guid DeviceId, Guid UserId, int Limit = 20);
/// <summary>
/// Command for list commands.
/// </summary>
public record ListCommandsCommand(ListCommandsRequest Request) : ICommand<Result<IList<WorkstationCommandDto>>>;
/// <summary>
/// Project, device, user, and the local root to bind.
/// </summary>
public record AttachRuntimeRequest(Guid ProjectId, Guid DeviceId, Guid UserId, string LocalRoot, ActorContext Actor);
/// <summary>
/// Command for attach runtime.
/// </summary>
public record AttachRuntimeCommand(AttachRuntimeRequest Request) : ICommand<Result<RuntimeDiagnostics>>;
/// <summary>
/// Project whose runtime summaries are requested and the authenticated caller.
/// </summary>
public record ListRuntimesRequest(Guid ProjectId, ActorContext Actor);
/// <summary>
/// Command for list runtimes.
/// </summary>
public record ListRuntimesCommand(ListRuntimesRequest Request) : ICommand<Result<IList<RuntimeSummary>>>;
/// <summary>
/// User and runtime id for detach runtime.
/// </summary>
public record DetachRuntimeRequest(Guid ProjectId, Guid RuntimeId, Guid UserId, ActorContext Actor);
/// <summary>
/// Command for detach runtime.
/// </summary>
public record DetachRuntimeCommand(DetachRuntimeRequest Request) : ICommand<Result>;
/// <summary>
/// Project, runtime and authenticated caller for runtime diagnostics.
/// </summary>
public record GetRuntimeDiagnosticsRequest(Guid ProjectId, Guid RuntimeId, ActorContext Actor);
/// <summary>
/// Command for get runtime diagnostics.
/// </summary>
public record GetRuntimeDiagnosticsCommand(GetRuntimeDiagnosticsRequest Request) : ICommand<Result<RuntimeDiagnostics>>;
/// <summary>
/// One structured model entry the device runtime consumes directly; the launch command
/// carries the same processed form the legacy YAML would render. Engine is the stable wire
/// key ("llama.cpp", "basalt", "strata"); the default keeps pre-stage-6 entries valid.
/// </summary>
public record DeviceModelConfigDto(
    string Name,
    string LaunchCommand,
    int ContextSize,
    int Ttl,
    IReadOnlyList<string> ExtraFlags,
    bool Concurrent = false,
    string Engine = "llama.cpp");
/// <summary>
/// Generated llama-swap YAML, the port the client should use, and the structured model
/// list. The YAML is a legacy shape kept for enrolled clients that predate structured delivery.
/// </summary>
public record LlamaSwapConfigDto(string Yaml, int Port, IReadOnlyList<DeviceModelConfigDto>? Models = null);
/// <summary>
/// Fields for get llama swap config.
/// </summary>
public record GetLlamaSwapConfigRequest(Guid DeviceId);
/// <summary>
/// Command for get llama swap config.
/// </summary>
public record GetLlamaSwapConfigCommand(GetLlamaSwapConfigRequest Request) : ICommand<Result<LlamaSwapConfigDto>>;
/// <summary>
/// One CPU, memory, and GPU sample from a device heartbeat.
/// </summary>
public record DeviceHostSampleDto(
    Guid Id,
    Guid DeviceId,
    DateTime SampledAt,
    double? CpuPercent,
    long? RamUsedBytes,
    long? RamTotalBytes,
    string? GpuName,
    double? GpuUtilizationPercent,
    long? GpuMemoryUsedBytes,
    long? GpuMemoryTotalBytes);
/// <summary>
/// User whose samples to list. DeviceId limits the list to one device.
/// </summary>
public record ListHostSamplesRequest(Guid UserId, Guid? DeviceId = null);
/// <summary>
/// Command for list host samples.
/// </summary>
public record ListHostSamplesCommand(ListHostSamplesRequest Request) : ICommand<Result<IList<DeviceHostSampleDto>>>;

/// <summary>
/// One runtime-metric sample reported by a device heartbeat (TZ §19), with the parsed
/// provider-failure categories and the bounded switch ring.
/// </summary>
public record DeviceRuntimeMetricSampleDto(
    Guid Id,
    Guid DeviceId,
    DateTime SampledAt,
    double? ModelSwitchDurationMs,
    double? RuntimeStartDurationMs,
    double? RuntimeStopDurationMs,
    double? RuntimeModelReadyDurationMs,
    double? SchedulerQueueWaitMs,
    long? ActiveRequests,
    long? ResidentModels,
    long? VramUsedBytes,
    long? AdmissionRejectedTotal,
    long? StartFailuresTotal,
    long? RecoveryTotal,
    double? ProviderFirstTokenLatencyMs,
    IReadOnlyDictionary<string, long> ProviderFailures,
    IReadOnlyList<DeviceRuntimeSwitchEventDto> RecentSwitches);

/// <summary>One recorded model switch event from a device runtime.</summary>
public record DeviceRuntimeSwitchEventDto(
    string Model,
    string? From,
    double DurationMs,
    string Outcome,
    DateTime AtUtc);

/// <summary>
/// User whose runtime metric samples to list. DeviceId limits the list to one device.
/// </summary>
public record ListRuntimeMetricSamplesRequest(Guid UserId, Guid? DeviceId = null);
/// <summary>Command for list runtime metric samples.</summary>
public record ListRuntimeMetricSamplesCommand(ListRuntimeMetricSamplesRequest Request) : ICommand<Result<IList<DeviceRuntimeMetricSampleDto>>>;


/// <summary>Supported repository synchronization operation.</summary>
public enum GitSyncMode
{
    Status = 0,
    PullFastForward = 1
}

/// <summary>Outcome returned by a GitSync command.</summary>
public enum GitSyncOutcome
{
    UpToDate = 0,
    FastForwarded = 1,
    Refused = 2,
    Failed = 3
}

/// <summary>Machine-readable refusal or failure reason for GitSync.</summary>
public enum GitSyncRefusalCode
{
    DirtyWorkingTree = 0,
    ActiveSessions = 1,
    Diverged = 2,
    Detached = 3,
    NoUpstream = 4,
    FetchFailed = 5,
    Timeout = 6,
    MergeFailed = 7,
    RuntimeChanged = 8,
    NeverSynced = 9
}

/// <summary>Bounded repository state returned by the workstation. Stderr is sanitized.</summary>
public sealed record GitSyncResultDto(
    string? Branch,
    string? Upstream,
    int Ahead,
    int Behind,
    bool Clean,
    bool Detached,
    bool HasUpstream,
    bool Diverged,
    string? HeadBefore,
    string? HeadAfter,
    GitSyncOutcome Outcome,
    GitSyncRefusalCode? ReasonCode,
    string? Stderr);
