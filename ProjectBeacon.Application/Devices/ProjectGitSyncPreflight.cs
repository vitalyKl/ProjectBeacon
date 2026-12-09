namespace ProjectBeacon.Application.Devices;

using System.Text.Json;
using System.Text.Json.Serialization;
using Application.Persistence;
using Application.Security;
using Domain.Common;
using Domain.Entities.Devices;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>Read-only repository synchronization gate shared by pipeline preflight and launch handlers.</summary>
internal static class ProjectGitSyncPreflight
{
    public static readonly TimeSpan PendingCommandLifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Atomically expires GitSync commands that have remained Pending for the full queue
    /// lifetime. Every requeue starts a new PendingSince interval; Running commands are
    /// never modified by this timeout.
    /// </summary>
    public static async Task<int> ExpireStalePendingCommandsAsync(
        IBeaconDb db,
        DateTime utcNow,
        CancellationToken ct,
        Guid? projectId = null,
        Guid? deviceId = null)
    {
        var cutoff = utcNow - PendingCommandLifetime;
        var query = db.WorkstationCommands.IgnoreQueryFilters()
            .Where(command => command.Kind == WorkstationCommandKind.GitSync
                && command.Status == WorkstationCommandStatus.Pending
                && command.PendingSince != null
                && command.PendingSince <= cutoff);
        if (projectId is { } scopedProjectId)
            query = query.Where(command => command.ProjectId == scopedProjectId);
        if (deviceId is { } scopedDeviceId)
            query = query.Where(command => command.DeviceId == scopedDeviceId);

        return await query.ExecuteUpdateAsync(update => update
            .SetProperty(command => command.Status, WorkstationCommandStatus.Cancelled)
            .SetProperty(command => command.PendingSince, (DateTime?)null)
            .SetProperty(command => command.Error, "GitSyncPendingExpired")
            .SetProperty(command => command.CompletedAt, utcNow)
            .SetProperty(command => command.LeaseExpiresAt, (DateTime?)null)
            .SetProperty(command => command.ClaimInstanceId, (string?)null), ct);
    }

    internal sealed record State(
        bool Supported,
        bool InProgress,
        bool Blocked,
        int? Behind,
        string? Branch,
        DateTime? CheckedAt,
        GitSyncRefusalCode? ReasonCode);

    internal sealed record PipelineWorkstationOption(
        Guid DeviceId,
        string DeviceName,
        bool IsOnline);

    internal sealed record PipelineWorkstationResolution(
        DaemonDevice? Device,
        bool HasNativeWorkstation,
        bool HasOnlineNativeWorkstation,
        bool HasSupportedWorkstation,
        bool HasOnlineSupportedWorkstation,
        string? BlockedReason,
        IReadOnlyList<PipelineWorkstationOption> AvailableWorkstations,
        bool IsWorkstationFixed);

    /// <summary>
    /// Resolves the one workstation that owns a task's persistent branch workspace.
    /// A saved pin always wins. Legacy tasks are inferred only when every claimed
    /// pipeline command identifies the same workstation; ambiguous history fails closed.
    /// This resolver never chooses a replacement workstation when an existing owner is offline.
    /// </summary>
    public static async Task<PipelineWorkstationResolution> ResolveTaskWorkstationAsync(
        IBeaconDb db,
        TaskItem task,
        DateTime utcNow,
        CancellationToken ct,
        Guid? requestedDeviceId = null)
    {
        var runtimes = await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(runtime => runtime.ProjectId == task.ProjectId)
            .ToListAsync(ct);
        var runtimeDeviceIds = runtimes.Select(runtime => runtime.DeviceId).Distinct().ToArray();
        var devices = runtimeDeviceIds.Length == 0
            ? new List<DaemonDevice>()
            : await db.DaemonDevices.IgnoreQueryFilters()
                .Where(device => runtimeDeviceIds.Contains(device.Id))
                .ToListAsync(ct);
        var supportedDevices = devices
            .Where(device => IsSupportedAgentRuntime(device.WorkstationJson))
            .ToList();
        var onlineSupportedDevices = supportedDevices
            .Where(device => device.IsOnline(utcNow))
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id)
            .ToList();
        var availableWorkstations = supportedDevices
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id)
            .Select(device => new PipelineWorkstationOption(
                device.Id,
                device.Name,
                device.IsOnline(utcNow)))
            .ToArray();

        var nativeDevices = devices
            .Where(device => IsNativeRuntime(device.WorkstationJson))
            .ToList();
        var onlineNativeDevices = nativeDevices
            .Where(device => device.IsOnline(utcNow))
            .ToList();

        PipelineWorkstationResolution CreateResolution(
            DaemonDevice? device,
            string? blockedReason,
            bool isWorkstationFixed,
            bool? hasNativeWorkstation = null,
            bool? hasOnlineNativeWorkstation = null)
            => new(
                device,
                hasNativeWorkstation ?? nativeDevices.Count > 0,
                hasOnlineNativeWorkstation ?? onlineNativeDevices.Count > 0,
                supportedDevices.Count > 0,
                onlineSupportedDevices.Count > 0,
                blockedReason,
                availableWorkstations,
                isWorkstationFixed);

        if (requestedDeviceId == Guid.Empty)
        {
            return CreateResolution(
                null,
                "PipelineWorkstationSelectionInvalid",
                task.PipelineDeviceId is not null);
        }

        Guid? selectedDeviceId = task.PipelineDeviceId;
        var isWorkstationFixed = selectedDeviceId is not null;
        if (selectedDeviceId is null)
        {
            var launchedCommands = await db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .Where(command => command.ProjectId == task.ProjectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession
                    // Requeue clears StartedAt, but Attempts and ClaimInstanceId retain
                    // evidence that this workstation previously claimed the task session.
                    && (command.Attempts > 0
                        || command.ClaimInstanceId != null
                        || (command.StartedAt != null
                            && !(command.Status == WorkstationCommandStatus.Failed
                                && command.Error == CommandSandbox.RuntimeRequired))))
                .Select(command => new { command.DeviceId, command.PayloadJson })
                .ToListAsync(ct);
            var historicalDeviceIds = launchedCommands
                .Where(command => IsPipelineCommandForTask(command.PayloadJson, task.Id))
                .Select(command => command.DeviceId)
                .Distinct()
                .ToArray();

            if (historicalDeviceIds.Length > 1)
            {
                return CreateResolution(
                    null,
                    "PipelineWorkstationHistoryAmbiguous",
                    true,
                    hasNativeWorkstation: true,
                    hasOnlineNativeWorkstation: false);
            }

            if (historicalDeviceIds.Length == 1)
            {
                selectedDeviceId = historicalDeviceIds[0];
                isWorkstationFixed = true;
            }
        }

        if (selectedDeviceId is { } fixedDeviceId
            && requestedDeviceId is { } requestedFixedDeviceId
            && requestedFixedDeviceId != fixedDeviceId)
        {
            var fixedDevice = devices.FirstOrDefault(device => device.Id == fixedDeviceId);
            return CreateResolution(
                fixedDevice,
                "PipelineWorkstationSelectionMismatch",
                true,
                hasNativeWorkstation: nativeDevices.Count > 0,
                hasOnlineNativeWorkstation: fixedDevice?.IsOnline(utcNow) == true);
        }

        if (selectedDeviceId is null && requestedDeviceId is { } explicitlyRequestedDeviceId)
            selectedDeviceId = explicitlyRequestedDeviceId;

        if (selectedDeviceId is null)
        {
            if (onlineSupportedDevices.Count == 0)
            {
                return CreateResolution(
                    null,
                    supportedDevices.Count > 0
                        ? "PipelineWorkstationOffline"
                        : "PipelineNoSupportedWorkstation",
                    false);
            }

            if (onlineSupportedDevices.Count > 1)
            {
                return CreateResolution(
                    null,
                    "PipelineWorkstationSelectionRequired",
                    false);
            }

            selectedDeviceId = onlineSupportedDevices[0].Id;
        }

        var selectedDevice = devices.FirstOrDefault(device => device.Id == selectedDeviceId.Value);
        var isAttached = runtimeDeviceIds.Contains(selectedDeviceId.Value);
        if (!isAttached)
        {
            return CreateResolution(
                selectedDevice,
                "PipelineWorkstationNotAttached",
                isWorkstationFixed,
                hasNativeWorkstation: nativeDevices.Count > 0,
                hasOnlineNativeWorkstation: false);
        }

        if (selectedDevice is null)
        {
            return CreateResolution(
                null,
                "PipelineWorkstationNotAttached",
                isWorkstationFixed,
                hasNativeWorkstation: nativeDevices.Count > 0,
                hasOnlineNativeWorkstation: false);
        }

        if (!IsSupportedAgentRuntime(selectedDevice.WorkstationJson))
        {
            return CreateResolution(
                selectedDevice,
                "PipelineWorkstationRuntimeUnsupported",
                isWorkstationFixed,
                hasNativeWorkstation: nativeDevices.Count > 0,
                hasOnlineNativeWorkstation: false);
        }

        if (!selectedDevice.IsOnline(utcNow))
        {
            return CreateResolution(
                selectedDevice,
                "PipelineWorkstationOffline",
                isWorkstationFixed,
                hasNativeWorkstation: nativeDevices.Count > 0,
                hasOnlineNativeWorkstation: false);
        }

        return CreateResolution(
            selectedDevice,
            null,
            isWorkstationFixed,
            hasNativeWorkstation: nativeDevices.Count > 0,
            hasOnlineNativeWorkstation: IsNativeRuntime(selectedDevice.WorkstationJson));
    }

    /// <summary>Compare-and-set the immutable task workstation pin inside the caller's transaction.</summary>
    public static async Task<bool> TryPinTaskWorkstationAsync(
        IBeaconDb db,
        Guid taskId,
        Guid deviceId,
        CancellationToken ct)
    {
        if (deviceId == Guid.Empty)
            return false;

        var current = await db.Tasks.IgnoreQueryFilters()
            .Where(task => task.Id == taskId)
            .Select(task => task.PipelineDeviceId)
            .FirstOrDefaultAsync(ct);
        if (current == deviceId)
            return true;
        if (current is not null)
            return false;

        var updated = await db.Tasks.IgnoreQueryFilters()
            .Where(task => task.Id == taskId && task.PipelineDeviceId == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(task => task.PipelineDeviceId, (Guid?)deviceId), ct);
        if (updated == 1)
            return true;

        current = await db.Tasks.IgnoreQueryFilters()
            .Where(task => task.Id == taskId)
            .Select(task => task.PipelineDeviceId)
            .FirstOrDefaultAsync(ct);
        return current == deviceId;
    }

    private static bool IsPipelineCommandForTask(string payloadJson, Guid taskId)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("taskId", out var taskIdElement)
                && taskIdElement.ValueKind == JsonValueKind.String
                && Guid.TryParse(taskIdElement.GetString(), out var parsedTaskId)
                && parsedTaskId == taskId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string WorkstationBlockedMessage(string? reason) => reason switch
    {
        "PipelineWorkstationHistoryAmbiguous" =>
            "This task has pipeline runs on multiple workstations. Its local task worktree cannot be selected safely; reconcile or migrate the worktree explicitly before continuing.",
        "PipelineWorkstationSelectionRequired" =>
            "Several supported workstations are available. Select the workstation that owns this task's local worktree before starting the pipeline.",
        "PipelineWorkstationSelectionMismatch" =>
            "This task is already bound to another workstation. Changing its workspace owner requires an explicit migration; the pipeline will not be rerouted automatically.",
        "PipelineWorkstationSelectionInvalid" =>
            "The selected workstation ID is invalid.",
        "PipelineWorkstationNotAttached" =>
            "The workstation pinned to this task is no longer attached to the project. Reattach it or explicitly migrate the task worktree; automatic rerouting is disabled.",
        "PipelineWorkstationRuntimeUnsupported" =>
            "The workstation pinned to this task no longer advertises a supported agent runtime. Enable Native or experimental MAF, or explicitly migrate the task worktree.",
        "PipelineWorkstationOffline" =>
            "The workstation pinned to this task is offline.",
        "PipelineNoSupportedWorkstation" =>
            "No supported agent workstation is attached to this project.",
        _ => "The task's pinned pipeline workstation is unavailable."
    };

    /// <summary>
    /// Reads the single configured workstation runtime. Legacy settings without a selector
    /// retain the Native default; malformed, duplicated or unknown selectors fail closed.
    /// </summary>
    public static string? ReadAgentRuntime(string? workstationJson)
    {
        if (string.IsNullOrWhiteSpace(workstationJson))
            return "native";
        try
        {
            using var document = JsonDocument.Parse(workstationJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var runtimeProperties = document.RootElement.EnumerateObject()
                .Where(property => string.Equals(
                    property.Name, "agentRuntime", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (runtimeProperties.Length == 0)
                return "native";
            if (runtimeProperties.Length != 1 || runtimeProperties[0].Value.ValueKind != JsonValueKind.String)
                return null;
            var runtime = runtimeProperties[0].Value.GetString()?.Trim().ToLowerInvariant();
            return runtime is "native" or "maf" ? runtime : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the runtime actually loaded by the daemon from its heartbeat probe.
    /// Older daemons did not report runtime status and can only have been Native; a present but
    /// malformed or unsupported status fails closed.
    /// </summary>
    public static string? ReadActiveAgentRuntime(string? probeJson)
    {
        if (string.IsNullOrWhiteSpace(probeJson))
            return "native";

        try
        {
            using var document = JsonDocument.Parse(probeJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var statusProperties = document.RootElement.EnumerateObject()
                .Where(property => string.Equals(
                    property.Name, "agentRuntime", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (statusProperties.Length == 0)
                return "native";
            if (statusProperties.Length != 1 || statusProperties[0].Value.ValueKind != JsonValueKind.Object)
                return null;

            var runtimeProperties = statusProperties[0].Value.EnumerateObject()
                .Where(property => string.Equals(
                    property.Name, "runtime", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (runtimeProperties.Length != 1 || runtimeProperties[0].Value.ValueKind != JsonValueKind.String)
                return null;

            var runtime = runtimeProperties[0].Value.GetString()?.Trim().ToLowerInvariant();
            return runtime is "native" or "maf" ? runtime : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Checks readiness advertised by the active runtime heartbeat.
    /// Older Native-only clients did not send the nested status object or readiness flags;
    /// those clients retain the legacy ready default. Present but malformed flags fail closed.
    /// </summary>
    public static bool IsActiveAgentRuntimeReady(string? probeJson)
    {
        if (string.IsNullOrWhiteSpace(probeJson))
            return true;

        try
        {
            using var document = JsonDocument.Parse(probeJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var statusProperties = document.RootElement.EnumerateObject()
                .Where(property => string.Equals(
                    property.Name, "agentRuntime", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (statusProperties.Length == 0)
                return true;
            if (statusProperties.Length != 1 || statusProperties[0].Value.ValueKind != JsonValueKind.Object)
                return false;

            var activeRuntime = ReadActiveAgentRuntime(probeJson);
            if (activeRuntime is null)
                return false;

            // MAF was introduced with this nested status contract and always emits both flags.
            // Only older Native-only clients may omit readiness metadata without being rejected.
            if (string.Equals(activeRuntime, "maf", StringComparison.Ordinal)
                && (!HasExactlyOneReadyFlag(statusProperties[0].Value, "available")
                    || !HasExactlyOneReadyFlag(statusProperties[0].Value, "healthy")))
                return false;

            return ReadOptionalReadyFlag(statusProperties[0].Value, "available")
                && ReadOptionalReadyFlag(statusProperties[0].Value, "healthy");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasExactlyOneReadyFlag(JsonElement status, string name)
        => status.EnumerateObject().Count(property => string.Equals(
            property.Name, name, StringComparison.OrdinalIgnoreCase)) == 1;

    private static bool ReadOptionalReadyFlag(JsonElement status, string name)
    {
        var properties = status.EnumerateObject()
            .Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (properties.Length == 0)
            return true;

        return properties.Length == 1
            && properties[0].Value.ValueKind == JsonValueKind.True;
    }

    /// <summary>Identifies Native for preferred selection; missing legacy values retain the Native default.</summary>
    public static bool IsNativeRuntime(string? workstationJson) =>
        string.Equals(ReadAgentRuntime(workstationJson), "native", StringComparison.Ordinal);

    /// <summary>Accepts the workstation-local Native and experimental MAF agent runtimes.</summary>
    public static bool IsSupportedAgentRuntime(string? workstationJson) =>
        ReadAgentRuntime(workstationJson) is not null;

    public static async Task<State> EvaluateAsync(
        IBeaconDb db,
        Guid projectId,
        DaemonDevice? device,
        CancellationToken ct)
    {
        if (device is null)
            return new State(false, false, false, null, null, null, null);

        // Expire only the current Pending interval before checking whether the task
        // workspace is blocked. Requeued commands get a fresh PendingSince timestamp.
        await ExpireStalePendingCommandsAsync(db, DateTime.UtcNow, ct, projectId, device.Id);

        // An already queued command may still mutate this checkout even if the latest
        // heartbeat no longer advertises GitSync. Check the active operation before
        // consulting capability metadata so it cannot slip past the launch barrier.
        var inProgress = await db.WorkstationCommands.AsNoTracking()
            .AnyAsync(command => command.ProjectId == projectId
                && command.DeviceId == device.Id
                && command.Kind == WorkstationCommandKind.GitSync
                && (command.Status == WorkstationCommandStatus.Pending
                    || command.Status == WorkstationCommandStatus.Running), ct);
        if (inProgress)
            return new State(
                WorkstationCapabilities.Supports(device.ProbeJson, WorkstationCapabilities.GitSyncV1),
                true,
                true,
                null,
                null,
                null,
                null);

        if (!WorkstationCapabilities.Supports(device.ProbeJson, WorkstationCapabilities.GitSyncV1))
            return new State(false, false, false, null, null, null, null);

        // Cancelled commands are often superseded by a replacement Pull. They must not
        // erase the last usable repository observation.
        var attempts = await db.WorkstationCommands.AsNoTracking()
            .Where(command => command.ProjectId == projectId
                && command.DeviceId == device.Id
                && command.Kind == WorkstationCommandKind.GitSync
                && command.Status != WorkstationCommandStatus.Cancelled)
            .OrderByDescending(command => command.CreatedAt)
            .ThenByDescending(command => command.Id)
            .Take(20)
            .Select(command => new
            {
                command.Status,
                command.ResultJson,
                command.CompletedAt,
                command.CreatedAt
            })
            .ToListAsync(ct);

        if (attempts.Count == 0)
            return new State(true, false, false, null, null, null, GitSyncRefusalCode.NeverSynced);

        // A transport/worker failure does not invalidate the last successful Git result.
        // Prefer the newest parseable command result and retain that older result when a
        // newer command failed before it could report repository state.
        var verificationIndex = -1;
        GitSyncResultDto? result = null;
        for (var index = 0; index < attempts.Count; index++)
        {
            var attempt = attempts[index];
            if (attempt.Status != WorkstationCommandStatus.Succeeded
                || string.IsNullOrWhiteSpace(attempt.ResultJson))
                continue;

            if (TryReadSuccessfulResult(attempt.ResultJson, out var parsed))
            {
                verificationIndex = index;
                result = parsed;
                break;
            }
        }

        if (verificationIndex < 0 || result is null)
        {
            GitSyncRefusalCode? reason = attempts[0].Status is WorkstationCommandStatus.Failed
                or WorkstationCommandStatus.Succeeded
                    ? GitSyncRefusalCode.FetchFailed
                    : null;
            return new State(true, false, false, null, null, attempts[0].CompletedAt, reason);
        }

        var verification = attempts[verificationIndex];
        var newerAttemptFailed = attempts.Take(verificationIndex).Any(attempt =>
            attempt.Status == WorkstationCommandStatus.Failed
            || attempt.Status == WorkstationCommandStatus.Succeeded
                && (string.IsNullOrWhiteSpace(attempt.ResultJson)
                    || !TryReadSuccessfulResult(attempt.ResultJson, out _)));

        // GitSync verifies one concrete LocalRoot. If the runtime was created or its root
        // changed after the result completed, keep this as a warning rather than a launch gate.
        var runtimeVersionAt = await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(runtime => runtime.ProjectId == projectId && runtime.DeviceId == device.Id)
            .Select(runtime => (DateTime?)(runtime.UpdatedAt ?? runtime.CreatedAt))
            .FirstOrDefaultAsync(ct);

        var sameHead = string.Equals(result.HeadBefore, result.HeadAfter, StringComparison.OrdinalIgnoreCase);
        var inconsistentSuccess = result.Outcome switch
        {
            GitSyncOutcome.UpToDate => !sameHead,
            GitSyncOutcome.FastForwarded => sameHead || result.Behind != 0 || !result.Clean,
            _ => false
        };

        GitSyncRefusalCode? reasonCode;
        if (newerAttemptFailed)
            reasonCode = GitSyncRefusalCode.FetchFailed;
        else if (result.ReasonCode is { } reportedReason)
            reasonCode = reportedReason;
        else if (result.Detached)
            reasonCode = GitSyncRefusalCode.Detached;
        else if (!result.HasUpstream)
            reasonCode = GitSyncRefusalCode.NoUpstream;
        else if (result.Diverged)
            reasonCode = GitSyncRefusalCode.Diverged;
        else if ((result.Outcome is GitSyncOutcome.UpToDate or GitSyncOutcome.FastForwarded)
            && !result.Clean)
            reasonCode = GitSyncRefusalCode.DirtyWorkingTree;
        else if (inconsistentSuccess
            || (result.Outcome is GitSyncOutcome.Failed or GitSyncOutcome.Refused))
            reasonCode = GitSyncRefusalCode.FetchFailed;
        else
            reasonCode = null;

        if (runtimeVersionAt is null
            || verification.CompletedAt is null
            || runtimeVersionAt.Value >= verification.CompletedAt.Value)
            reasonCode = GitSyncRefusalCode.RuntimeChanged;

        // Behind, dirty, detached, divergent, missing-upstream, and failed-fetch states are
        // surfaced to the UI as warnings. They do not make a local pipeline un-runnable.
        return new State(true, false, false, result.Behind, result.Branch, verification.CompletedAt, reasonCode);
    }

    private static bool TryReadSuccessfulResult(string json, out GitSyncResultDto result)
    {
        result = default!;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryReadNonNegativeInt(root, "ahead", out _)
                || !TryReadNonNegativeInt(root, "behind", out _)
                || !TryReadBoolean(root, "clean", out _)
                || !TryReadBoolean(root, "detached", out _)
                || !TryReadBoolean(root, "hasUpstream", out var hasUpstream)
                || !TryReadBoolean(root, "diverged", out _)
                || !TryReadNullableString(root, "branch", out var branchName)
                || !TryReadNullableString(root, "upstream", out var upstream)
                || !TryReadNullableString(root, "headBefore", out var headBefore)
                || !TryReadNullableString(root, "headAfter", out var headAfter)
                || !root.TryGetProperty("outcome", out var outcome)
                || !TryReadOutcome(outcome)
                || !root.TryGetProperty("reasonCode", out var reasonCode)
                || !TryReadReasonCode(reasonCode)
                || (hasUpstream && string.IsNullOrWhiteSpace(upstream)))
                return false;

            var outcomeValue = ReadOutcome(outcome);
            var detachedValue = root.GetProperty("detached").GetBoolean();
            if (outcomeValue is GitSyncOutcome.UpToDate or GitSyncOutcome.FastForwarded)
            {
                if ((!detachedValue && string.IsNullOrWhiteSpace(branchName))
                    || !IsCommitId(headBefore)
                    || !IsCommitId(headAfter))
                    return false;
            }

            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new JsonStringEnumConverter());
            var parsed = JsonSerializer.Deserialize<GitSyncResultDto>(root.GetRawText(), options);
            if (parsed is null)
                return false;

            result = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadOutcome(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetInt32(out var numeric)
                && Enum.IsDefined(typeof(GitSyncOutcome), numeric);
        return element.ValueKind == JsonValueKind.String
            && Enum.TryParse<GitSyncOutcome>(element.GetString(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed);
    }

    private static GitSyncOutcome ReadOutcome(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number
            ? (GitSyncOutcome)element.GetInt32()
            : Enum.Parse<GitSyncOutcome>(element.GetString()!, ignoreCase: true);

    private static bool TryReadReasonCode(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetInt32(out var numeric)
                && Enum.IsDefined(typeof(GitSyncRefusalCode), numeric);
        return element.ValueKind == JsonValueKind.String
            && Enum.TryParse<GitSyncRefusalCode>(element.GetString(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed);
    }

    private static bool IsCommitId(string? value) =>
        value is { Length: 40 or 64 }
        && value.All(character => character is >= '0' and <= '9'
            or >= 'a' and <= 'f'
            or >= 'A' and <= 'F');

    private static bool TryReadNullableString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element))
            return false;
        if (element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString();
        return true;
    }

    private static bool TryReadNonNegativeInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value)
            && value >= 0;
    }

    private static bool TryReadBoolean(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out var element))
            return false;
        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }
        if (element.ValueKind == JsonValueKind.False)
            return true;
        return false;
    }
}
