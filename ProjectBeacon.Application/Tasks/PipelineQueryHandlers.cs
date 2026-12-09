namespace ProjectBeacon.Application.Tasks;

using System.Security.Cryptography;
using System.Text;
using Domain.Entities.Agents;
using Domain.Entities.Devices;
using Domain.Common;
using Application.Devices;
using Application.Common;
using Application.Authorization;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>Returns the task that has an active or waiting pipeline session.</summary>
public sealed class GetLivePipelineTaskHandler : ICommandHandler<GetLivePipelineTaskCommand, Result<Guid?>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public GetLivePipelineTaskHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<Guid?>> HandleAsync(GetLivePipelineTaskCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var taskId = await db.PipelineSessions.AsNoTracking()
            .Where(s => s.ProjectId == command.Request.ProjectId
                && (s.Status == SessionStatus.Active || s.Status == SessionStatus.WaitingForUser))
            .OrderByDescending(s => s.LastActivityAt ?? s.LaunchedAt)
            .Select(s => (Guid?)s.TaskId)
            .FirstOrDefaultAsync(ct);
        return Result.Ok(taskId);
    }
}

/// <summary>
/// Returns subtasks, sessions, and verdicts for a task.
/// </summary>
public class GetPipelineHandler : ICommandHandler<GetPipelineCommand, Result<PipelineStateDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public GetPipelineHandler(IBeaconDbFactory dbFactory, IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<PipelineStateDto>> HandleAsync(GetPipelineCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var task = await PipelineSupport.FindTaskAsync(db, command.Request.TaskId, ct);
        if (task is null)
            return Result.Failure<PipelineStateDto>("Task not found.");

        var permission = await _authorization.CanAsync(
            db, command.Actor, ResourceType.Pipeline, AuthAction.Read,
            projectId: task.ProjectId, ct: ct);
        if (!permission.Success)
            return Result.Failure<PipelineStateDto>(permission);

        var state = await PipelineSupport.StateAsync(db, task, ct);
        var preflight = await BuildPreflightAsync(db, task, command.Request.DeviceId, ct);
        var repositorySyncInProgress = preflight.RepositorySyncInProgress;
        var selectionRequired = preflight.PipelineWorkstationBlockedReason == "PipelineWorkstationSelectionRequired";
        var hasWorkstationBlock = preflight.PipelineWorkstationBlockedReason is not null;
        var blocksPipelineStart = hasWorkstationBlock && !selectionRequired;
        var sessions = state.Sessions.Select(session =>
            session.Status == SessionStatus.Ready && hasWorkstationBlock
                ? session with
                {
                    CanLaunch = false,
                    LaunchBlockedReason = preflight.PipelineWorkstationBlockedReason
                }
                : session).ToList();
        return Result.Ok(state with
        {
            Preflight = preflight,
            Sessions = sessions,
            // Selection is a separate user input, not a missing pipeline prerequisite.
            // Keep CanStart true when the only remaining step is choosing one of the
            // listed workstations; StartPipeline still enforces the explicit DeviceId.
            CanStart = state.CanStart && preflight.HasOnlineSupportedWorkstation
                && !repositorySyncInProgress && !blocksPipelineStart,
            StartBlockedReason = blocksPipelineStart
                ? preflight.PipelineWorkstationBlockedReason
                : repositorySyncInProgress ? "PipelineRepositorySyncInProgress" : state.StartBlockedReason
        });
    }

    private static async Task<PipelinePreflightDto> BuildPreflightAsync(
        IBeaconDb db,
        Domain.Entities.Tasks.TaskItem task,
        Guid? requestedDeviceId,
        CancellationToken ct)
    {
        var workstation = await ProjectGitSyncPreflight.ResolveTaskWorkstationAsync(
            db, task, DateTime.UtcNow, ct, requestedDeviceId);
        var selectedPipelineDevice = workstation.Device;
        var repositorySync = await ProjectGitSyncPreflight.EvaluateAsync(
            db, task.ProjectId, selectedPipelineDevice, ct);

        var phases = await db.TaskPhases.Where(p => p.TaskId == task.Id).ToListAsync(ct);
        var roleBindings = await db.RoleBindings.Where(b => b.ProjectId == task.ProjectId).ToListAsync(ct);
        var backendIds = (phases.Count > 0
                ? phases.Where(p => p.ModelBackendId.HasValue).Select(p => p.ModelBackendId!.Value)
                : roleBindings.Select(b => b.ModelBackendId))
            .Distinct().ToArray();
        var configuredBackends = await db.LocalModelBackends
            .Where(b => backendIds.Contains(b.Id)).Select(b => b.Id).ToListAsync(ct);
        var configured = configuredBackends.ToHashSet();

        bool HasModel(PipelineRole role)
        {
            if (phases.Count > 0)
            {
                var key = role switch
                {
                    PipelineRole.Planner => "understand",
                    PipelineRole.Actor => "do",
                    PipelineRole.Review => "check",
                    _ => string.Empty
                };
                var phase = phases.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));
                return phase?.ModelBackendId is { } id && configured.Contains(id);
            }

            var binding = roleBindings.FirstOrDefault(b => b.Role == role);
            return binding is not null && configured.Contains(binding.ModelBackendId);
        }

        return new PipelinePreflightDto(
            workstation.HasNativeWorkstation,
            workstation.HasOnlineNativeWorkstation,
            HasModel(PipelineRole.Planner),
            HasModel(PipelineRole.Actor),
            HasModel(PipelineRole.Review),
            repositorySync.Behind,
            repositorySync.Branch,
            repositorySync.CheckedAt,
            selectedPipelineDevice?.Id,
            repositorySync.Supported,
            repositorySync.InProgress,
            repositorySync.Blocked,
            repositorySync.ReasonCode,
            workstation.BlockedReason,
            workstation.AvailableWorkstations.Select(option => new PipelineWorkstationOptionDto(
                option.DeviceId,
                option.DeviceName,
                option.IsOnline)).ToArray(),
            workstation.IsWorkstationFixed,
            workstation.HasSupportedWorkstation,
            workstation.HasOnlineSupportedWorkstation);
    }


}
