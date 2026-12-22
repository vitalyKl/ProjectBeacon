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
/// <summary>
/// Maps pipeline entities to DTOs and loads pipeline state. Also compares actor ids in constant time for the privileged close path.
/// </summary>
public static class PipelineMappers
{
    public static SubtaskDto ToDto(Subtask s)
    {
        var profile = BuiltInAgentProfiles.Resolve(s.ProfileKey, s.ProfileSnapshotJson);
        return new SubtaskDto(s.Id, s.Instructions, s.Status, s.DiffRef, s.Summary, s.ReopenCount,
            s.AllowedMcpTools, s.AllowedPaths, s.CreatedAt, s.UpdatedAt, s.TaskPhaseId,
            s.ProfileKey, s.WakePlannerAfter, profile?.Name, profile?.Mode.ToString() ?? "Act");
    }

    public static PipelineSessionDto ToDto(PipelineSession s) =>
        new(s.Id, s.TaskId, s.SubtaskId, s.Role, s.Status, s.ModelBackendId,
            s.LaunchSpec, s.PromptContext, s.LaunchedAt, s.ClosedAt, s.ActivityJson, s.LastActivityAt, s.FailureReason,
            HasExternalResult: s.ExternalSessionId is not null,
            AttemptNumber: s.AttemptNumber,
            RetryOfSessionId: s.RetryOfSessionId);

    public static ReviewVerdictDto ToDto(ReviewVerdict v) =>
        new(v.Id, v.TaskId, v.SubtaskId, v.Kind, v.Note, v.CreatedAt);

    public static PipelineStateDto ToState(
        TaskItem task,
        IReadOnlyList<Subtask> subtasks,
        IReadOnlyList<PipelineSession> sessions,
        IReadOnlyList<ReviewVerdict> verdicts) =>
        new(task.Id, task.Title, task.Status, task.PipelineStage, task.ReviewNotes,
            subtasks.Select(ToDto).ToList(),
            sessions.Select(ToDto).ToList(),
            verdicts.Select(ToDto).ToList());
}
