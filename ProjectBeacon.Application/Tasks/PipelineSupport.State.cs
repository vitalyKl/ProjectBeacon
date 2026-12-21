namespace ProjectBeacon.Application.Tasks;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Domain.Entities.Agents;
using Domain.Entities.Devices;
using Domain.Entities.Evals;
using Domain.Common;
using Application.Common;
using Application.Devices;
using Domain.Entities.Tasks;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;

internal static partial class PipelineSupport
{
    public static async Task<PipelineStateDto> StateAsync(IBeaconDb db, TaskItem task, CancellationToken ct)
    {
        var subtasks = await db.Subtasks
            .Where(s => s.TaskId == task.Id)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .ToListAsync(ct);
        var sessions = await db.PipelineSessions
            .Where(s => s.TaskId == task.Id)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);
        var verdicts = await db.ReviewVerdicts
            .Where(v => v.TaskId == task.Id)
            .OrderBy(v => v.CreatedAt).ThenBy(v => v.Id)
            .ToListAsync(ct);

        var queuedSessionIds = new HashSet<Guid>();
        var pendingPipelinePayloads = await db.WorkstationCommands.IgnoreQueryFilters()
            .Where(c => c.ProjectId == task.ProjectId
                && c.Kind == WorkstationCommandKind.RunPipelineSession
                && c.Status == WorkstationCommandStatus.Pending)
            .Select(c => c.PayloadJson)
            .ToListAsync(ct);
        foreach (var payload in pendingPipelinePayloads)
        {
            try
            {
                using var command = JsonDocument.Parse(payload);
                if (command.RootElement.ValueKind == JsonValueKind.Object
                    && command.RootElement.TryGetProperty("sessionId", out var value)
                    && value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(value.GetString(), out var queuedId))
                    queuedSessionIds.Add(queuedId);
            }
            catch (JsonException)
            {
                // Malformed legacy commands are not displayed as queued sessions.
            }
        }

        var runtimeDeviceIds = await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(r => r.ProjectId == task.ProjectId)
            .Select(r => r.DeviceId)
            .Distinct()
            .ToListAsync(ct);
        var devices = runtimeDeviceIds.Count == 0
            ? new List<Domain.Entities.Devices.DaemonDevice>()
            : await db.DaemonDevices.IgnoreQueryFilters()
                .Where(d => runtimeDeviceIds.Contains(d.Id))
                .ToListAsync(ct);
        var supportedDevices = devices.Where(d => ProjectGitSyncPreflight.IsSupportedAgentRuntime(d.WorkstationJson)).ToList();
        var hasSupportedWorkstation = supportedDevices.Count > 0;
        var hasOnlineSupportedWorkstation = supportedDevices.Any(d => d.IsOnline(DateTime.UtcNow));

        var phases = await db.TaskPhases.Where(p => p.TaskId == task.Id).ToListAsync(ct);
        Guid? plannerBackendId = phases.Count > 0
            ? phases.FirstOrDefault(p => p.Key == "understand")?.ModelBackendId
            : await db.RoleBindings
                .Where(b => b.ProjectId == task.ProjectId && b.Role == PipelineRole.Planner)
                .Select(b => (Guid?)b.ModelBackendId)
                .FirstOrDefaultAsync(ct);
        var backendIds = sessions.Where(s => s.ModelBackendId is not null)
            .Select(s => s.ModelBackendId!.Value)
            .Append(plannerBackendId ?? Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        var modelBackends = await db.LocalModelBackends.AsNoTracking()
            .Where(b => backendIds.Contains(b.Id))
            .Select(b => new ModelBackendSummary(b.Id, b.Name, b.ContextSize))
            .ToListAsync(ct);
        var modelBackendsById = modelBackends.ToDictionary(backend => backend.Id);
        var existingBackendIds = modelBackendsById.Keys.ToHashSet();

        string? startBlockedReason = null;
        if (!hasSupportedWorkstation)
            startBlockedReason = "PipelineNoSupportedWorkstation";
        else if (!hasOnlineSupportedWorkstation)
            startBlockedReason = "PipelineWorkstationOffline";
        else if (plannerBackendId is null)
            startBlockedReason = "PipelineNoPlannerModelConfigured";
        else if (!existingBackendIds.Contains(plannerBackendId.Value))
            startBlockedReason = "PipelinePlannerModelMissing";
        else if (modelBackendsById[plannerBackendId.Value].ContextSize <= 0)
            startBlockedReason = "PipelineContextSizeInvalid";

        var state = PipelineMappers.ToState(task, subtasks, sessions, verdicts);
        var latestLanding = await db.LandingAttempts
            .Where(attempt => attempt.ProjectId == task.ProjectId && attempt.TaskId == task.Id)
            .OrderByDescending(attempt => attempt.CreatedAt)
            .ThenByDescending(attempt => attempt.Id)
            .FirstOrDefaultAsync(ct);

        var latestReviewRun = await db.ReviewRuns.AsNoTracking()
            .Where(run => run.ProjectId == task.ProjectId && run.TaskId == task.Id)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync(ct);
        var latestReviewRunDto = latestReviewRun is null
            ? null
            : new ReviewRunProofDto(
                latestReviewRun.Id,
                latestReviewRun.ReviewerType,
                latestReviewRun.Status,
                latestReviewRun.StartedAt,
                latestReviewRun.CompletedAt,
                latestReviewRun.IsCheckProof(),
                latestReviewRun.IsLandingProof(),
                latestReviewRun.CheckedSourceSha,
                latestReviewRun.CheckedTreeSha,
                latestReviewRun.CheckedBaseBranch);

        // A task can retain immutable proof after later task transitions. Bind the read
        // model to the exact latest attempt/review identity; never attach proof by TaskId alone.
        RemoteLandingProofDto? remoteLandingProof = null;
        if (latestLanding is not null)
        {
            remoteLandingProof = await db.RemoteLandingProofs.AsNoTracking()
                .Where(proof => proof.ProjectId == task.ProjectId
                    && proof.TaskId == task.Id
                    && proof.ReviewRunId == latestLanding.ReviewRunId
                    && proof.SourceSha == latestLanding.SourceSha
                    && proof.DeviceId == latestLanding.DeviceId
                    && proof.TargetBranch == latestLanding.TargetBranch)
                .Select(proof => new RemoteLandingProofDto(
                    proof.GitHubRepository,
                    proof.PullRequestNumber,
                    proof.PullRequestUrl,
                    proof.SourceBranch,
                    proof.TargetBranch,
                    proof.SourceSha,
                    proof.MergeCommitSha,
                    proof.RemoteBaseSha,
                    proof.MergedAtUtc,
                    proof.VerifiedAtUtc))
                .SingleOrDefaultAsync(ct);
        }
        else if (task.Status == TaskItemStatus.Done
            && task.PipelineStage == TaskPipelineStage.Closed
            && latestReviewRun is not null)
        {
            var latestVerdict = await db.ReviewVerdicts.AsNoTracking()
                .Where(verdict => verdict.ProjectId == task.ProjectId && verdict.TaskId == task.Id)
                .OrderByDescending(verdict => verdict.CreatedAt)
                .ThenByDescending(verdict => verdict.Id)
                .FirstOrDefaultAsync(ct);

            if (latestReviewRun.IsLandingProof()
                && latestVerdict?.Kind == ReviewVerdictKind.Approve
                && latestReviewRun.StartedAt >= latestVerdict.CreatedAt)
            {
                remoteLandingProof = await db.RemoteLandingProofs.AsNoTracking()
                    .Where(proof => proof.ProjectId == task.ProjectId
                        && proof.TaskId == task.Id
                        && proof.ReviewRunId == latestReviewRun.Id
                        && proof.SourceSha == latestReviewRun.CheckedSourceSha
                        && proof.DeviceId == latestReviewRun.CheckedDeviceId
                        && proof.TargetBranch == latestReviewRun.CheckedBaseBranch)
                    .Select(proof => new RemoteLandingProofDto(
                        proof.GitHubRepository,
                        proof.PullRequestNumber,
                        proof.PullRequestUrl,
                        proof.SourceBranch,
                        proof.TargetBranch,
                        proof.SourceSha,
                        proof.MergeCommitSha,
                        proof.RemoteBaseSha,
                        proof.MergedAtUtc,
                        proof.VerifiedAtUtc))
                    .SingleOrDefaultAsync(ct);
            }
        }

        return state with
        {
            LatestLandingAttempt = latestLanding is null ? null : RequestLandingHandler.ToDto(latestLanding),
            RemoteLandingProof = remoteLandingProof,
            LatestReviewRun = latestReviewRunDto,
            CanStart = startBlockedReason is null,
            StartBlockedReason = startBlockedReason,
            Sessions = sessions.Select(session =>
            {
                string? blockedReason = null;
                if (session.Status == SessionStatus.Ready)
                {
                    if (!hasSupportedWorkstation)
                        blockedReason = "PipelineNoSupportedWorkstation";
                    else if (!hasOnlineSupportedWorkstation)
                        blockedReason = "PipelineWorkstationOffline";
                    else if (session.ModelBackendId is null)
                        blockedReason = "PipelineNoModelConfigured";
                    else if (!existingBackendIds.Contains(session.ModelBackendId.Value))
                        blockedReason = "PipelineModelMissing";
                }

                ModelBackendSummary? backend = session.ModelBackendId is { } modelId
                    && modelBackendsById.TryGetValue(modelId, out var foundBackend)
                        ? foundBackend
                        : null;
                if (session.Status == SessionStatus.Ready && blockedReason is null)
                {
                    if (session.ModelBackendId is null)
                        blockedReason = "PipelineNoModelConfigured";
                    else if (backend is null)
                        blockedReason = "PipelineModelMissing";
                    else if (backend.ContextSize <= 0)
                        blockedReason = "PipelineContextSizeInvalid";
                }
                var subtask = session.SubtaskId is { } subtaskId
                    ? subtasks.FirstOrDefault(item => item.Id == subtaskId)
                    : null;
                return PipelineMappers.ToDto(session) with
                {
                    CanLaunch = session.Status == SessionStatus.Ready && blockedReason is null,
                    LaunchBlockedReason = blockedReason,
                    IsQueued = queuedSessionIds.Contains(session.Id),
                    ModelName = backend?.Name,
                    AgentMode = session.Role == PipelineRole.Actor && subtask is not null
                        ? PipelineMappers.ToDto(subtask).AgentMode
                        : "Act"
                };
            }).ToList()
        };
    }

    private sealed record ModelBackendSummary(Guid Id, string Name, int ContextSize);

}
