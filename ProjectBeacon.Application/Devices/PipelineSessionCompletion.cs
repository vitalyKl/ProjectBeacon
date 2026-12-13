namespace ProjectBeacon.Application.Devices;

using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Application.Audit;
using Application.Authorization;
using Domain.Entities.Content;
using Domain.Entities.Audit;
using Domain.Entities.Chat;
using Domain.Entities.Devices;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Entities.Roadmap;
using Domain.Enums;
using Application.Persistence;
using Application.Proposals;
using Application.Projects;
using Application.Releases;
using Application.Tasks;
using Microsoft.EntityFrameworkCore;

internal sealed class PipelineSessionCompletion : ICommandCompletion
{
    private static string ClipFailureReason(string value) => value.Length <= 4000 ? value : value[..4000];

    public async Task ApplyAsync(IBeaconDb db, WorkstationCommand row, bool success, string? resultJson, string? error, CancellationToken ct)
    {
        if (row.Kind != WorkstationCommandKind.RunPipelineSession || row.ProjectId is not { } projectId)
            return;

        Guid? sessionId = DevicePayloadReader.ReadGuid(row.PayloadJson, "sessionId");
        var sessionInfo = await db.PipelineSessions.IgnoreQueryFilters()
            .Where(s => s.Id == (sessionId ?? Guid.Empty) && s.ProjectId == projectId)
            .Select(s => new { s.Role, s.SubtaskId, s.Id, s.TaskId })
            .FirstOrDefaultAsync(ct);
        string? externalSessionId = null;
        var commitSha = success ? ReadCommitSha(resultJson) : null;
        if (success && !string.IsNullOrWhiteSpace(resultJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(resultJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("pipelineSessionId", out var rawId)
                    && rawId.ValueKind == JsonValueKind.String
                    && Guid.TryParse(rawId.GetString(), out var returnedId)
                    && sessionId == returnedId
                    && root.TryGetProperty("externalSessionId", out var rawExternal)
                    && rawExternal.ValueKind == JsonValueKind.String)
                    externalSessionId = rawExternal.GetString();
            }
            catch (JsonException)
            {
                // Malformed results fall through to the guarded failure transition below.
            }
        }

        if (success && !string.IsNullOrWhiteSpace(externalSessionId) && sessionId is { } completedId)
        {
            var completedAt = DateTime.UtcNow;
            var closed = await db.PipelineSessions.IgnoreQueryFilters()
                .Where(s => s.Id == completedId && s.ProjectId == projectId
                    && (s.Status == SessionStatus.Active || s.Status == SessionStatus.WaitingForUser))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.ExternalSessionId, externalSessionId)
                    .SetProperty(x => x.Status, SessionStatus.Closed)
                    .SetProperty(x => x.ClosedAt, completedAt)
                    .SetProperty(x => x.LastActivityAt, completedAt)
                    .SetProperty(x => x.FailureReason, (string?)null), ct);
            if (closed == 1 && sessionInfo?.Role == PipelineRole.Actor)
            {
                if (commitSha is not null && sessionInfo.SubtaskId is { } completedSubtaskId)
                {
                    await db.Subtasks
                        .Where(subtask => subtask.Id == completedSubtaskId
                            && subtask.TaskId == sessionInfo.TaskId
                            && subtask.ProjectId == projectId
                            && subtask.Status == SubtaskStatus.Done)
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(subtask => subtask.DiffRef, commitSha), ct);
                }

                // A clean turn that skipped subtask_report_result must not strand InProgress.
                await FailActorSubtaskAsync(db, projectId, sessionInfo.TaskId, sessionInfo.SubtaskId,
                    sessionInfo.Id, completedAt, "Actor session ended without reporting a subtask result.", ct);
            }
            return;
        }

        // A confirmed failure and a malformed success payload both mean the pipeline
        // has no usable external session to continue. Do not strand it in Active.
        if (sessionId is { } failedId)
        {
            var now = DateTime.UtcNow;
            var reason = ClipFailureReason(success
                ? "Pipeline command completed without a usable external session id."
                : error ?? "Pipeline command failed.");
            var failed = await db.PipelineSessions.IgnoreQueryFilters()
                .Where(s => s.Id == failedId && s.ProjectId == projectId && (s.Status == SessionStatus.Active || s.Status == SessionStatus.WaitingForUser))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, SessionStatus.Failed)
                    .SetProperty(x => x.ClosedAt, now)
                    .SetProperty(x => x.LastActivityAt, now)
                    .SetProperty(x => x.FailureReason, reason), ct);
            if (failed == 1 && sessionInfo?.Role == PipelineRole.Actor)
                await FailActorSubtaskAsync(db, projectId, sessionInfo.TaskId, sessionInfo.SubtaskId, sessionInfo.Id, now, reason, ct);
        }
    }

    private static string? ReadCommitSha(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
            return null;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (!document.RootElement.TryGetProperty("commitSha", out var value)
                || value.ValueKind != JsonValueKind.String)
                return null;
            var sha = value.GetString()?.Trim();
            return sha is { Length: 40 or 64 } && sha.All(Uri.IsHexDigit) ? sha : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<int> FailActorSubtaskAsync(
        IBeaconDb db, Guid projectId, Guid taskId, Guid? subtaskId, Guid sessionId,
        DateTime now, string reason, CancellationToken ct)
    {
        if (subtaskId is not { } id)
            return 0;

        var subtask = await db.Subtasks.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == id && s.TaskId == taskId && s.ProjectId == projectId
                && (s.Status == SubtaskStatus.InProgress || s.Status == SubtaskStatus.WaitingForUser))
            .Select(s => new { s.ProfileKey, s.Status })
            .FirstOrDefaultAsync(ct);
        if (subtask is null)
            return 0;

        var failed = await db.Subtasks.IgnoreQueryFilters()
            .Where(s => s.Id == id && s.ProjectId == projectId
                && (s.Status == SubtaskStatus.InProgress || s.Status == SubtaskStatus.WaitingForUser))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, SubtaskStatus.Failed)
                .SetProperty(x => x.Summary, reason)
                .SetProperty(x => x.UpdatedAt, now), ct);
        if (failed == 0)
            return 0;

        var attempt = await db.TaskWorkspaceSections.IgnoreQueryFilters().CountAsync(section =>
            section.TaskId == taskId && section.ProjectId == projectId
            && section.AuthorSubtaskId == id && section.Kind == "Report", ct) + 1;
        db.TaskWorkspaceSections.Add(TaskWorkspaceReports.Create(
            taskId, projectId, id, attempt, reason, reason, sessionId, subtask.ProfileKey));
        return failed;
    }
}
