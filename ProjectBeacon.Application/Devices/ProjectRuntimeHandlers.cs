namespace ProjectBeacon.Application.Devices;

using Domain.Common;
using Application.Agents;
using Application.Authorization;
using Application.Auth;
using Application.Audit;
using Application.Common;
using Application.Security;
using Domain.Entities.Devices;
using Domain.Entities.Projects;
using Domain.Enums;
using Application.Persistence;
using Application.Runtime;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Binds a project to a device and local root. A Project Member may attach their own device; Project/Org Owner/Admin may manage bindings but cannot attach another user's device. Root length is capped at 1000 characters.
/// </summary>
public class AttachRuntimeHandler : ICommandHandler<AttachRuntimeCommand, Result<RuntimeDiagnostics>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter? _auditWriter;
    private readonly IAuthorizationService _authorization;

    public AttachRuntimeHandler(
        IBeaconDbFactory dbFactory,
        IAuditWriter? auditWriter = null,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<RuntimeDiagnostics>> HandleAsync(AttachRuntimeCommand command, CancellationToken ct = default)
    {
        var request = command.Request;
        if (request.Actor is not { IsHuman: true, UserId: { } actorUserId }
            || actorUserId != request.UserId)
            return Result.Forbidden<RuntimeDiagnostics>("The authenticated user does not match the runtime owner.");

        if (string.IsNullOrWhiteSpace(request.LocalRoot) || request.LocalRoot.Trim().Length > 1000)
            return Result.Failure<RuntimeDiagnostics>("LocalRoot is required (max 1000 characters).");

        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var access = await _authorization.CanAsync(
                db, request.Actor, ResourceType.ProjectRuntime, AuthAction.Read,
                projectId: request.ProjectId, ct: ct);
            if (!access.Success)
                return Result.Failure<RuntimeDiagnostics>(access);

            // A member or Org Owner/Admin may bind a workstation they own. Project scope
            // and device ownership are independent checks; admin rights do not transfer
            // ownership of another user's workstation.
            var device = await db.DaemonDevices.FirstOrDefaultAsync(d => d.Id == request.DeviceId, ct);
            if (device is null || device.IsRevoked || device.UserId != request.UserId)
                return Result.Failure<RuntimeDiagnostics>("Device not found.");

            // Serialize runtime-root changes with GitSync enqueue and pipeline start/launch.
            // If GitSync was queued first, its immutable LocalRoot cannot be invalidated by
            // changing this runtime while the workstation is reading or updating that checkout.
            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, request.ProjectId, ct))
                return Result.Failure<RuntimeDiagnostics>("Project not found.");

            var existing = await db.ProjectRuntimes.IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.ProjectId == request.ProjectId && r.DeviceId == request.DeviceId, ct);
            var normalizedRoot = request.LocalRoot.Trim();
            if (existing is not null && string.Equals(
                existing.LocalRoot,
                normalizedRoot,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                await transaction.CommitAsync(ct);
                return Result.Ok(MapDiagnostics(existing, device, DateTime.UtcNow));
            }

            if (await ProjectRuntimeMutationGate.HasActiveRepositoryOperationAsync(db, request.ProjectId, ct))
                return Result.Failure<RuntimeDiagnostics>(
                    "The project has an active repository operation, pipeline session, or chat. Wait for GitSync, workstation commands, and open pipeline/chat sessions to finish before changing or attaching a local directory.",
                    ErrorKind.Conflict);

            var orgId = await db.Projects.IgnoreQueryFilters()
                .Where(project => project.Id == request.ProjectId)
                .Select(project => (Guid?)project.OrgId)
                .FirstOrDefaultAsync(ct);
            if (orgId is null)
                return Result.Failure<RuntimeDiagnostics>("Project not found.", ErrorKind.NotFound);

            if (existing is not null)
            {
                existing.SetLocalRoot(normalizedRoot);
                if (_auditWriter is not null)
                    _auditWriter.Stage(db, AuditEventFactory.ForActor(
                    request.Actor,
                    "project.runtime.updated",
                    "ProjectRuntime",
                    existing.Id.ToString(),
                    orgId,
                    request.ProjectId,
                    detailsJson: """{"reasonCode":"local-root-updated"}"""));
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Result.Ok(MapDiagnostics(existing, device, DateTime.UtcNow));
            }

            var runtime = ProjectRuntime.Create(request.ProjectId, request.DeviceId, request.LocalRoot);
            db.ProjectRuntimes.Add(runtime);
            if (_auditWriter is not null)
                _auditWriter.Stage(db, AuditEventFactory.ForActor(
                request.Actor,
                "project.runtime.attached",
                "ProjectRuntime",
                runtime.Id.ToString(),
                orgId,
                request.ProjectId,
                detailsJson: """{"newState":"Attached"}"""));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Result.Ok(MapDiagnostics(runtime, device, DateTime.UtcNow));
        });
    }

    internal static RuntimeSummary MapSummary(ProjectRuntime runtime, DaemonDevice device, DateTime utcNow) =>
        new(runtime.Id, runtime.ProjectId, runtime.DeviceId, device.Name, device.IsOnline(utcNow),
            runtime.CreatedAt, runtime.UpdatedAt,
            WorkstationCapabilities.Supports(device.ProbeJson, WorkstationCapabilities.GitSyncV1),
            WorkstationCapabilities.Supports(device.ProbeJson, WorkstationCapabilities.AutoSyncV1));

    internal static RuntimeDiagnostics MapDiagnostics(ProjectRuntime runtime, DaemonDevice device, DateTime utcNow) =>
        new(runtime.Id, runtime.ProjectId, runtime.DeviceId, device.Name, device.IsOnline(utcNow),
            runtime.LocalRoot, runtime.CreatedAt, runtime.UpdatedAt);
}
/// <summary>
/// Lists runtime summaries for Project Members and inherited Organization Owners/Admins, without exposing local roots.
/// </summary>
public class ListRuntimesHandler : ICommandHandler<ListRuntimesCommand, Result<IList<RuntimeSummary>>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public ListRuntimesHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<IList<RuntimeSummary>>> HandleAsync(ListRuntimesCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var access = await _authorization.CanAsync(
            db, command.Request.Actor, ResourceType.ProjectRuntime, AuthAction.Read,
            projectId: command.Request.ProjectId, ct: ct);
        if (!access.Success)
            return Result.Failure<IList<RuntimeSummary>>(access);

        var runtimes = await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(r => r.ProjectId == command.Request.ProjectId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(ct);
        var deviceIds = runtimes.Select(r => r.DeviceId).ToList();
        var devices = await db.DaemonDevices.Where(d => deviceIds.Contains(d.Id)).ToListAsync(ct);
        var byId = devices.ToDictionary(d => d.Id);
        var now = DateTime.UtcNow;
        var dtos = new List<RuntimeSummary>();
        foreach (var runtime in runtimes)
        {
            if (!byId.TryGetValue(runtime.DeviceId, out var device))
                continue;
            dtos.Add(AttachRuntimeHandler.MapSummary(runtime, device, now));
        }
        return Result.Ok((IList<RuntimeSummary>)dtos);
    }
}
/// <summary>
/// Removes a project binding for Project/Org Owner/Admin or the owner of the bound device, subject to project visibility and repository-operation locks.
/// </summary>
public class DetachRuntimeHandler : ICommandHandler<DetachRuntimeCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuditWriter? _auditWriter;
    private readonly IAuthorizationService _authorization;

    public DetachRuntimeHandler(
        IBeaconDbFactory dbFactory,
        IAuditWriter? auditWriter = null,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _auditWriter = auditWriter;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result> HandleAsync(DetachRuntimeCommand command, CancellationToken ct = default)
    {
        if (command.Request.Actor is not { IsHuman: true, UserId: { } actorUserId }
            || actorUserId != command.Request.UserId)
            return Result.Forbidden("The authenticated user does not match the runtime owner.");

        await using var db = _dbFactory.CreateDbContext();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            var runtime = await db.ProjectRuntimes.IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.Id == command.Request.RuntimeId
                    && r.ProjectId == command.Request.ProjectId, ct);
            if (runtime is null)
                return Result.Failure("Runtime not found.");

            var deviceOwnerId = await db.DaemonDevices.IgnoreQueryFilters()
                .Where(device => device.Id == runtime.DeviceId)
                .Select(device => (Guid?)device.UserId)
                .FirstOrDefaultAsync(ct);
            if (deviceOwnerId is null)
                return Result.Failure("Runtime not found.");

            // The exact device owner may revoke their own binding even after losing every
            // project membership. This path reveals no project metadata or local root.
            var isDeviceOwner = deviceOwnerId == actorUserId;
            if (!isDeviceOwner)
            {
                var access = await _authorization.CanAsync(
                    db, command.Request.Actor, ResourceType.ProjectRuntime, AuthAction.Read,
                    projectId: runtime.ProjectId, ct: ct);
                if (!access.Success)
                    return Result.Failure("Runtime not found.", ErrorKind.NotFound);
            }

            if (!await ProjectRuntimeMutationGate.TryLockProjectAsync(db, runtime.ProjectId, ct))
                return Result.Failure("Runtime not found.");

            if (await ProjectRuntimeMutationGate.HasActiveRepositoryOperationAsync(db, runtime.ProjectId, ct))
                return Result.Failure(
                    "The project has an active repository operation, pipeline session, or chat. Wait for GitSync, workstation commands, and open pipeline/chat sessions to finish before detaching the runtime.",
                    ErrorKind.Conflict);

            // Re-read after acquiring the project lock so concurrent detach/reattach requests
            // cannot delete a runtime row that has already been replaced.
            var current = await db.ProjectRuntimes.IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.Id == command.Request.RuntimeId
                    && r.ProjectId == runtime.ProjectId
                    && r.DeviceId == runtime.DeviceId, ct);
            if (current is null)
                return Result.Failure("Runtime not found.");

            var currentDeviceOwnerId = await db.DaemonDevices.IgnoreQueryFilters()
                .Where(device => device.Id == current.DeviceId)
                .Select(device => (Guid?)device.UserId)
                .FirstOrDefaultAsync(ct);
            if (currentDeviceOwnerId is null)
                return Result.Failure("Runtime not found.");

            var isCurrentDeviceOwner = currentDeviceOwnerId == actorUserId;
            if (!isCurrentDeviceOwner)
            {
                var currentAccess = await _authorization.CanAsync(
                    db, command.Request.Actor, ResourceType.ProjectRuntime, AuthAction.Read,
                    projectId: current.ProjectId, ct: ct);
                if (!currentAccess.Success)
                    return Result.Failure("Runtime not found.", ErrorKind.NotFound);

                var manage = await _authorization.CanAsync(
                    db, command.Request.Actor, ResourceType.Project, AuthAction.Administer,
                    projectId: current.ProjectId, ct: ct);
                if (!manage.Success)
                    return Result.Forbidden("Only the device owner, a project or organization owner/admin, or a system admin can detach this runtime.");
            }

            var lockedRuntime = await ProjectRuntimeMutationGate.LockRuntimeBindingsAsync(
                db, current.ProjectId, [current.Id], ct);
            if (lockedRuntime != 1)
                return Result.Failure("Runtime not found.", ErrorKind.NotFound);

            await ProjectRuntimeMutationGate.CancelPendingRuntimeCommandsAsync(
                db,
                current.ProjectId,
                [current.DeviceId],
                DateTime.UtcNow,
                "Project runtime was detached before the command could be claimed.",
                ct);

            var orgId = await db.Projects.IgnoreQueryFilters()
                .Where(project => project.Id == current.ProjectId)
                .Select(project => (Guid?)project.OrgId)
                .FirstOrDefaultAsync(ct);
            if (orgId is null)
                return Result.Failure("Project not found.", ErrorKind.NotFound);

            if (_auditWriter is not null)
                _auditWriter.Stage(db, AuditEventFactory.ForActor(
                command.Request.Actor,
                "project.runtime.detached",
                "ProjectRuntime",
                current.Id.ToString(),
                orgId,
                current.ProjectId,
                detailsJson: """{"newState":"Detached"}"""));
            db.ProjectRuntimes.Remove(current);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Result.Ok();
        });
    }
}
/// <summary>
/// Returns full runtime diagnostics (including the local root) only to a Project/Org Owner/Admin,
/// a system admin, or the owner of the runtime's device. Ordinary project members see summaries only.
/// </summary>
public class GetRuntimeDiagnosticsHandler : ICommandHandler<GetRuntimeDiagnosticsCommand, Result<RuntimeDiagnostics>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetRuntimeDiagnosticsHandler(
        IBeaconDbFactory dbFactory,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<RuntimeDiagnostics>> HandleAsync(GetRuntimeDiagnosticsCommand command, CancellationToken ct = default)
    {
        var actor = command.Request.Actor;
        if (!actor.IsHuman || actor.UserId is not { } userId)
            return Result.Forbidden<RuntimeDiagnostics>();

        await using var db = _dbFactory.CreateDbContext();
        var runtime = await db.ProjectRuntimes.IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == command.Request.RuntimeId
                && r.ProjectId == command.Request.ProjectId, ct);
        if (runtime is null)
            return Result.Failure<RuntimeDiagnostics>("Runtime not found.", ErrorKind.NotFound);

        var access = await _authorization.CanAsync(
            db, actor, ResourceType.ProjectRuntime, AuthAction.Read,
            projectId: runtime.ProjectId, ct: ct);
        if (!access.Success)
            return Result.Failure<RuntimeDiagnostics>("Runtime not found.", ErrorKind.NotFound);

        var device = await db.DaemonDevices.IgnoreQueryFilters()
            .FirstOrDefaultAsync(d => d.Id == runtime.DeviceId, ct);
        if (device is null)
            return Result.Failure<RuntimeDiagnostics>("Runtime not found.", ErrorKind.NotFound);

        var isDeviceOwner = device.UserId == userId;
        var manage = await _authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Administer,
            projectId: runtime.ProjectId, ct: ct);
        if (!isDeviceOwner && !manage.Success)
            return Result.Forbidden<RuntimeDiagnostics>();

        return Result.Ok(AttachRuntimeHandler.MapDiagnostics(runtime, device, DateTime.UtcNow));
    }
}
/// <summary>
/// Renders the device model configuration from the user's backends: the structured model list
/// every client consumes, with each row carrying its engine key and processed launch command.
/// </summary>
public class GetModelRuntimeConfigHandler : ICommandHandler<GetModelRuntimeConfigCommand, Result<ModelRuntimeConfigDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IModelCatalog _catalog;

    public GetModelRuntimeConfigHandler(IBeaconDbFactory dbFactory, IModelCatalog catalog)
    {
        _dbFactory = dbFactory;
        _catalog = catalog;
    }

    public async Task<Result<ModelRuntimeConfigDto>> HandleAsync(GetModelRuntimeConfigCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var device = await db.DaemonDevices.FirstOrDefaultAsync(d => d.Id == command.Request.DeviceId, ct);
        if (device is null || device.IsRevoked)
            return Result.Failure<ModelRuntimeConfigDto>("Device not found.");

        // Inlined on purpose: EF cannot translate the IsLocalEngine extension inside a query.
        var backends = await db.LocalModelBackends
            .Where(b => b.UserId == device.UserId
                && (b.BackendType == ModelBackendType.LlamaCpp
                    || b.BackendType == ModelBackendType.Basalt
                    || b.BackendType == ModelBackendType.Strata))
            .OrderBy(b => b.Name)
            .ThenBy(b => b.BackendType)
            .ToListAsync(ct);
        var duplicate = backends
            .GroupBy(b => $"{b.BackendType.EngineKey()}/{b.Name.Trim()}", StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            return Result.Failure<ModelRuntimeConfigDto>(
                $"Local model runtime identity '{duplicate.Key}' is duplicated. Rename one backend before starting local agents.",
                ErrorKind.Conflict);

        var models = backends
            .Select(b => new DeviceModelConfigDto(
                b.Name,
                _catalog.BuildLaunchSpec(b.Name, b.LaunchCommand, b.ContextSize, b.Ttl, b.ExtraFlags, b.BackendType.EngineKey()),
                b.ContextSize,
                b.Ttl,
                b.ExtraFlags,
                b.Concurrent,
                b.BackendType.EngineKey(),
                $"{b.BackendType.EngineKey()}/{b.Name.Trim()}"))
            .ToList();
        return Result.Ok(new ModelRuntimeConfigDto(_catalog.Port, models));
    }
}
/// <summary>
/// Returns recent CPU, memory, and GPU samples reported by the user's devices.
/// </summary>
public class ListHostSamplesHandler : ICommandHandler<ListHostSamplesCommand, Result<IList<DeviceHostSampleDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListHostSamplesHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<DeviceHostSampleDto>>> HandleAsync(ListHostSamplesCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var devices = db.DaemonDevices.Where(d => d.UserId == command.Request.UserId && d.RevokedAt == null);
        if (command.Request.DeviceId is { } deviceId)
            devices = devices.Where(d => d.Id == deviceId);
        var deviceIds = await devices.Select(d => d.Id).ToListAsync(ct);
        if (deviceIds.Count == 0)
            return Result.Ok((IList<DeviceHostSampleDto>)[]);

        var samples = await db.DeviceHostSamples
            .Where(s => deviceIds.Contains(s.DeviceId))
            .OrderBy(s => s.SampledAt)
            .ToListAsync(ct);
        return Result.Ok((IList<DeviceHostSampleDto>)samples.Select(s => new DeviceHostSampleDto(
            s.Id, s.DeviceId, s.SampledAt, s.CpuPercent, s.RamUsedBytes, s.RamTotalBytes,
            s.GpuName, s.GpuUtilizationPercent, s.GpuMemoryUsedBytes, s.GpuMemoryTotalBytes)).ToList());
    }
}

/// <summary>
/// Returns recent runtime-metric samples reported by the user's devices, with the parsed
/// provider-failure categories and switch events.
/// </summary>
public class ListRuntimeMetricSamplesHandler : ICommandHandler<ListRuntimeMetricSamplesCommand, Result<IList<DeviceRuntimeMetricSampleDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListRuntimeMetricSamplesHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<DeviceRuntimeMetricSampleDto>>> HandleAsync(ListRuntimeMetricSamplesCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var devices = db.DaemonDevices.Where(d => d.UserId == command.Request.UserId && d.RevokedAt == null);
        if (command.Request.DeviceId is { } deviceId)
            devices = devices.Where(d => d.Id == deviceId);
        var deviceIds = await devices.Select(d => d.Id).ToListAsync(ct);
        if (deviceIds.Count == 0)
            return Result.Ok((IList<DeviceRuntimeMetricSampleDto>)[]);

        var samples = await db.DeviceRuntimeMetricSamples
            .Where(s => deviceIds.Contains(s.DeviceId))
            .OrderBy(s => s.SampledAt)
            .ToListAsync(ct);
        return Result.Ok((IList<DeviceRuntimeMetricSampleDto>)samples.Select(s => new DeviceRuntimeMetricSampleDto(
            s.Id, s.DeviceId, s.SampledAt,
            s.ModelSwitchDurationMs, s.RuntimeStartDurationMs, s.RuntimeStopDurationMs,
            s.RuntimeModelReadyDurationMs, s.SchedulerQueueWaitMs,
            s.ActiveRequests, s.ResidentModels, s.VramUsedBytes,
            s.AdmissionRejectedTotal, s.StartFailuresTotal, s.RecoveryTotal,
            s.ProviderFirstTokenLatencyMs,
            ParseProviderFailures(s.ProviderFailuresJson),
            ParseSwitchEvents(s.RecentSwitchesJson))).ToList());
    }

    private static IReadOnlyDictionary<string, long> ParseProviderFailures(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return new Dictionary<string, long>(StringComparer.Ordinal);
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var value))
                    result[property.Name] = value;
            }
            return result;
        }
        catch (JsonException)
        {
            return new Dictionary<string, long>(StringComparer.Ordinal);
        }
    }

    private static IReadOnlyList<DeviceRuntimeSwitchEventDto> ParseSwitchEvents(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return [];
            var result = new List<DeviceRuntimeSwitchEventDto>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var model = item.TryGetProperty("model", out var modelValue) && modelValue.ValueKind == JsonValueKind.String
                    ? modelValue.GetString()
                    : null;
                if (string.IsNullOrEmpty(model))
                    continue;
                var from = item.TryGetProperty("from", out var fromValue) && fromValue.ValueKind == JsonValueKind.String
                    ? fromValue.GetString()
                    : null;
                var durationMs = item.TryGetProperty("duration_ms", out var durationValue) && durationValue.ValueKind == JsonValueKind.Number
                    ? durationValue.GetDouble()
                    : 0;
                var outcome = item.TryGetProperty("outcome", out var outcomeValue) && outcomeValue.ValueKind == JsonValueKind.String
                    ? outcomeValue.GetString() ?? "ready"
                    : "ready";
                var atUtc = item.TryGetProperty("at", out var atValue) && atValue.ValueKind == JsonValueKind.String
                    && DateTime.TryParse(
                        atValue.GetString(),
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind,
                        out var parsed)
                        ? parsed.ToUniversalTime()
                        : default;
                result.Add(new DeviceRuntimeSwitchEventDto(model, from, durationMs, outcome, atUtc));
            }
            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }
}


internal static class ProjectRuntimeMutationGate
{
    private static readonly WorkstationCommandKind[] RepositoryUsingCommands =
    [
        WorkstationCommandKind.InitProject,
        WorkstationCommandKind.ChatEnsureSession,
        WorkstationCommandKind.ChatPrompt,
        WorkstationCommandKind.RunEvalTurn,
        WorkstationCommandKind.RunReviewCheck,
        WorkstationCommandKind.RunPipelineSession,
        WorkstationCommandKind.GitSync,
        WorkstationCommandKind.ApplyProposalPatch,
        WorkstationCommandKind.GitLand,
        WorkstationCommandKind.ReleasePrepare
    ];

    private static readonly WorkstationCommandKind[] RuntimeScopedCommands =
        Enum.GetValues<WorkstationCommandKind>().Where(CommandSandbox.IsProjectKind).ToArray();

    public static async Task<bool> TryLockProjectAsync(
        IBeaconDb db,
        Guid projectId,
        CancellationToken ct)
    {
        // This is the common mutation gate for Pipeline, runtime, workstation command,
        // Git and Release operations. A retained Project row is not an active project:
        // never let an IgnoreQueryFilters callsite use the row lock to start new work.
        var locked = await db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == projectId && project.DeletedAtUtc == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(project => project.Revision, project => project.Revision), ct);
        return locked == 1;
    }

    /// <summary>
    /// Serializes a device callback with project mutations while requiring both the
    /// Project and its owning Organization to remain active. Device callbacks cannot
    /// use AuthorizationService as a human/API-token actor, so this is their canonical
    /// active-tenant gate before any IgnoreQueryFilters write.
    /// </summary>
    public static async Task<bool> TryLockActiveProjectAsync(
        IBeaconDb db,
        Guid projectId,
        CancellationToken ct)
    {
        var locked = await db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == projectId
                && project.DeletedAtUtc == null
                && project.Org.LifecycleStatus == OrganizationLifecycleStatus.Active)
            .ExecuteUpdateAsync(update => update
                .SetProperty(project => project.Revision, project => project.Revision), ct);
        return locked == 1;
    }

    /// <summary>
    /// Lifecycle-only row lock. Delete/restore must also lock an already deleted Project,
    /// so this overload is intentionally separate from the active-project mutation gate.
    /// Callers must already be using the bounded, explicitly unscoped lifecycle context and
    /// perform the owner/System Admin authorization before changing state.
    /// </summary>
    public static async Task<bool> TryLockProjectLifecycleAsync(
        IBeaconDb db,
        Guid projectId,
        CancellationToken ct)
    {
        var locked = await db.Projects.IgnoreQueryFilters()
            .Where(project => project.Id == projectId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(project => project.Revision, project => project.Revision), ct);
        return locked == 1;
    }

    public static async Task<int> LockRuntimeBindingsAsync(
        IBeaconDb db,
        Guid projectId,
        IReadOnlyCollection<Guid> runtimeIds,
        CancellationToken ct)
    {
        if (runtimeIds.Count == 0)
            return 0;

        // Harness-token issuance takes the same row lock before storing a new credential.
        // Lock all exact bindings before revoking tokens so issuance either commits first
        // (and is then revoked) or observes that the runtime has already been removed.
        return await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(runtime => runtime.ProjectId == projectId && runtimeIds.Contains(runtime.Id))
            .ExecuteUpdateAsync(update => update
                .SetProperty(runtime => runtime.LocalRoot, runtime => runtime.LocalRoot), ct);
    }

    public static async Task<int> CancelPendingRuntimeCommandsAsync(
        IBeaconDb db,
        Guid projectId,
        IReadOnlyCollection<Guid> deviceIds,
        DateTime cancelledAtUtc,
        string reason,
        CancellationToken ct)
    {
        if (deviceIds.Count == 0)
            return 0;

        var activeCommandIds = await db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
            .Where(command => command.ProjectId == projectId
                && deviceIds.Contains(command.DeviceId)
                && RuntimeScopedCommands.Contains(command.Kind)
                && (command.Status == WorkstationCommandStatus.Pending
                    || command.Status == WorkstationCommandStatus.Running))
            .Select(command => command.Id)
            .ToListAsync(ct);

        // A running local process may outlive access revocation, but it must no longer
        // authenticate to project APIs with its command-bound harness credential.
        if (activeCommandIds.Count > 0)
        {
            var harnessTokens = await db.ApiTokens.IgnoreQueryFilters()
                .Where(token => token.ClientKind == ApiTokenClientKind.Harness
                    && token.CommandId.HasValue
                    && activeCommandIds.Contains(token.CommandId.Value)
                    && token.RevokedAt == null)
                .ToListAsync(ct);
            foreach (var token in harnessTokens)
                token.Revoke();
        }

        var pendingCommands = await db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
            .Where(command => command.ProjectId == projectId
                && deviceIds.Contains(command.DeviceId)
                && RuntimeScopedCommands.Contains(command.Kind)
                && command.Status == WorkstationCommandStatus.Pending)
            .ToListAsync(ct);

        var cancelled = 0;
        foreach (var pending in pendingCommands)
        {
            // Keep the terminal transition guarded. A concurrent claim/completion that
            // advanced the row wins; it is still covered by the token-revocation query above.
            var updated = await db.WorkstationCommands.IgnoreQueryFilters()
                .Where(command => command.Id == pending.Id
                    && command.Status == WorkstationCommandStatus.Pending)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(command => command.Status, WorkstationCommandStatus.Cancelled)
                    .SetProperty(command => command.PendingSince, (DateTime?)null)
                    .SetProperty(command => command.CompletedAt, cancelledAtUtc)
                    .SetProperty(command => command.LeaseExpiresAt, (DateTime?)null)
                    .SetProperty(command => command.Error, reason), ct);
            if (updated != 1)
                continue;

            cancelled++;
            // Run the same failure-side effects as a normal failed command so pending
            // pipeline sessions/subtasks, evaluations, reviews and proposals are not stranded.
            await CommandCompletions.ApplyAsync(db, pending, false, null, reason, ct);
        }

        return cancelled;
    }

    public static async Task<bool> HasActiveRepositoryOperationAsync(
        IBeaconDb db,
        Guid projectId,
        CancellationToken ct)
    {
        var hasActiveCommand = await db.WorkstationCommands.AsNoTracking()
            .AnyAsync(command => command.ProjectId == projectId
                && RepositoryUsingCommands.Contains(command.Kind)
                && (command.Status == WorkstationCommandStatus.Pending
                    || command.Status == WorkstationCommandStatus.Running), ct);
        if (hasActiveCommand)
            return true;

        var hasActivePipelineSession = await db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(session => session.ProjectId == projectId
                && (session.Status == SessionStatus.Ready
                    || session.Status == SessionStatus.Active
                    || session.Status == SessionStatus.WaitingForUser), ct);
        if (hasActivePipelineSession)
            return true;

        return await db.ChatSessions.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(session => session.ProjectId == projectId
                && session.Status == ChatSessionStatus.Streaming, ct);
    }
}

internal static class ProjectRuntimeAccessRevocation
{
    public static async Task<bool> RevokeIfNoEffectiveAccessAsync(
        IBeaconDb db,
        Guid projectId,
        Guid userId,
        IAuditWriter? auditWriter,
        ActorContext actor,
        string reasonCode,
        CancellationToken ct,
        bool projectLockAlreadyHeld = false)
    {
        if (!projectLockAlreadyHeld
            && !await ProjectRuntimeMutationGate.TryLockProjectAsync(db, projectId, ct))
            return false;

        var project = await db.Projects.IgnoreQueryFilters()
            .Where(item => item.Id == projectId)
            .Select(item => new { item.OrgId })
            .FirstOrDefaultAsync(ct);
        if (project is null)
            return false;

        // Org-scoped routes (role change and membership removal) may enter this handler
        // without a selected project. Project-scoped rows and their RLS policies still
        // require the exact ProjectId, so temporarily bind that GUC on the existing
        // transaction/connection while retaining the already-authorized OrgId.
        var previousProjectScope = db.FilterProjectId;
        var rebindProjectScope = db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL"
            && previousProjectScope != projectId;
        if (rebindProjectScope)
        {
            await db.Database.ExecuteSqlAsync(
                $"SELECT set_config('app.tenant_project_id', {projectId.ToString()}, false)", ct);
        }

        try
        {
            // EF query filters read the current AsyncLocal scope when the factory-created
            // context has no explicit ProjectId (the org-only route case). Switch both
            // the EF scope and PostgreSQL RLS GUC so completion handlers see the exact
            // project while access revocation is processed.
            using var projectTenantScope = rebindProjectScope
                ? db.EnterProjectScope(projectId)
                : null;

            // This mirrors AuthorizationService.CanUseProject: direct project membership,
            // inherited Org Owner/Admin, or system-administrator scope preserves access.
            var isSystemAdmin = await db.Users.IgnoreQueryFilters()
                .AnyAsync(user => user.Id == userId && user.IsAdmin, ct);
            if (isSystemAdmin)
                return true;

            var hasDirectProjectAccess = await db.ProjectMembers.IgnoreQueryFilters()
                .AnyAsync(member => member.ProjectId == projectId && member.UserId == userId, ct);
            if (hasDirectProjectAccess)
                return true;

            var hasInheritedOrgAccess = await db.OrgMembers.IgnoreQueryFilters()
                .AnyAsync(member => member.OrgId == project.OrgId
                    && member.UserId == userId
                    && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin), ct);
            if (hasInheritedOrgAccess)
                return true;

            var deviceIds = await db.DaemonDevices.IgnoreQueryFilters()
                .Where(device => device.UserId == userId)
                .Select(device => device.Id)
                .ToListAsync(ct);
            if (deviceIds.Count == 0)
                return true;

            var runtimes = await db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId && deviceIds.Contains(runtime.DeviceId))
                .ToListAsync(ct);
            if (runtimes.Count == 0)
                return true;

            var lockedRuntimeCount = await ProjectRuntimeMutationGate.LockRuntimeBindingsAsync(
                db, projectId, runtimes.Select(runtime => runtime.Id).ToArray(), ct);
            if (lockedRuntimeCount != runtimes.Count)
                return false;

            await ProjectRuntimeMutationGate.CancelPendingRuntimeCommandsAsync(
                db,
                projectId,
                runtimes.Select(runtime => runtime.DeviceId).Distinct().ToArray(),
                DateTime.UtcNow,
                "Project access was revoked before the command could be claimed.",
                ct);

            foreach (var runtime in runtimes)
            {
                auditWriter?.Stage(db, AuditEventFactory.ForActor(
                    actor,
                    "project.runtime.detached",
                    "ProjectRuntime",
                    runtime.Id.ToString(),
                    project.OrgId,
                    projectId,
                    detailsJson: System.Text.Json.JsonSerializer.Serialize(new
                    {
                        newState = "Detached",
                        reasonCode
                    })));
            }

            // Persist while the exact project RLS scope is active; the caller owns the transaction.
            // Local directories and worktrees are user-owned; only the Beacon binding is removed.
            db.ProjectRuntimes.RemoveRange(runtimes);
            await db.SaveChangesAsync(ct);
            return true;
        }
        finally
        {
            if (rebindProjectScope)
            {
                var restoreProjectId = previousProjectScope?.ToString() ?? string.Empty;
                await db.Database.ExecuteSqlAsync(
                    $"SELECT set_config('app.tenant_project_id', {restoreProjectId}, false)", ct);
            }
        }
    }
}
