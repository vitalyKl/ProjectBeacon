namespace ProjectBeacon.Application.Evals;

using Application.Common;
using Application.Context;
using Application.Authorization;
using Application.Devices;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;

/// <summary>
/// Pins the existing with/without-brief evaluation pair for a supported Native or MAF workstation runtime.
/// </summary>
public record EvalPairRequest(
    Guid ProjectId,
    Guid TaskId,
    Guid DeviceId,
    string Prompt,
    string? Path = null,
    string? Model = null,
    int? BudgetTokens = null,
    string? CheckCommand = null,
    double? Temperature = null,
    string? ReasoningEffort = null,
    string? ToolPermissions = null,
    int? TimeoutSeconds = null,
    string? RepoRevision = null,
    int? ContextLimit = null);

/// <summary>Command for creating paired eval runs.</summary>
public record EvalPairCommand(EvalPairRequest Request, ActorContext Actor = default) : ICommand<Result<EvalPairResult>>;

/// <summary>
/// Identifiers for the two evaluation variants and their workstation commands.
/// </summary>
public record EvalPairResult(
    string PairId,
    Guid WithBriefRunId,
    Guid WithoutBriefRunId,
    Guid WithBriefCommandId,
    Guid WithoutBriefCommandId)
{
}

/// <summary>
/// Enqueues a with/without-brief pair on an online device.
/// All model, sampling, permission, repository, check, and timeout controls are pinned.
/// </summary>
public class EvalPairHandler : ICommandHandler<EvalPairCommand, Result<EvalPairResult>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly CompileBriefHandler _compileBrief;
    private readonly RecordEvalRunHandler _recordEvalRun;
    private readonly EnqueueCommandHandler _enqueueCommand;
    private readonly IAuthorizationService _authorization;

    public EvalPairHandler(
        IBeaconDbFactory dbFactory,
        CompileBriefHandler compileBrief,
        RecordEvalRunHandler recordEvalRun,
        EnqueueCommandHandler enqueueCommand,
        IAuthorizationService? authorization = null)
    {
        _dbFactory = dbFactory;
        _compileBrief = compileBrief;
        _recordEvalRun = recordEvalRun;
        _enqueueCommand = enqueueCommand;
        _authorization = authorization ?? new AuthorizationService();
    }

    public async Task<Result<EvalPairResult>> HandleAsync(EvalPairCommand command, CancellationToken ct = default)
    {
        var request = command.Request;

        // Eval pairs are human-operated. Caller identity comes only from the trusted ActorContext.
        if (!command.Actor.IsHuman
            || command.Actor.UserId is not { } callerId
            || callerId == Guid.Empty)
            return Result.Forbidden<EvalPairResult>();

        if (string.IsNullOrWhiteSpace(request.Prompt))
            return Result.Failure<EvalPairResult>("Prompt is required.");
        if (request.ContextLimit is <= 0)
            return Result.Failure<EvalPairResult>("Context limit must be a positive integer when supplied.");
        if (string.IsNullOrWhiteSpace(request.Model)
            || request.Temperature is null
            || string.IsNullOrWhiteSpace(request.ReasoningEffort)
            || string.IsNullOrWhiteSpace(request.ToolPermissions)
            || string.IsNullOrWhiteSpace(request.RepoRevision)
            || string.IsNullOrWhiteSpace(request.CheckCommand)
            || request.TimeoutSeconds is not int timeout || timeout is <= 0 or > 3600)
            return Result.Failure<EvalPairResult>("Eval controls must pin model, temperature, reasoning, tools, revision, check, and timeout.");

        string? taskTitle;
        string runtime;
        await using (var db = _dbFactory.CreateDbContext())
        {
            // Use the canonical EvalRun/Create policy: direct project members and
            // inherited Organization Owner/Admin can run an eval, but Org Members cannot.
            // Keep this check before resolving the task id to prevent existence probing.
            var access = await _authorization.CanAsync(
                db, command.Actor, ResourceType.EvalRun, AuthAction.Create,
                projectId: request.ProjectId, ct: ct);
            if (!access.Success)
                return Result.Failure<EvalPairResult>(access);

            taskTitle = await db.Tasks.IgnoreQueryFilters()
                .Where(t => t.Id == request.TaskId && t.ProjectId == request.ProjectId)
                .Select(t => t.Title)
                .FirstOrDefaultAsync(ct);

            if (taskTitle is null)
                return Result.Failure<EvalPairResult>("Task not found.");

            var device = await db.DaemonDevices.FirstOrDefaultAsync(d => d.Id == request.DeviceId, ct);
            if (device is null || device.IsRevoked || device.UserId != callerId)
                return Result.Failure<EvalPairResult>("Device not found.");

            if (!device.IsOnline(DateTime.UtcNow))
                return Result.Failure<EvalPairResult>("Device is not connected.", ErrorKind.Conflict);

            var configuredRuntime = ProjectGitSyncPreflight.ReadAgentRuntime(device.WorkstationJson);
            var activeRuntime = ProjectGitSyncPreflight.ReadActiveAgentRuntime(device.ProbeJson);
            if (configuredRuntime is null
                || activeRuntime is null
                || !string.Equals(configuredRuntime, activeRuntime, StringComparison.Ordinal))
            {
                return Result.Failure<EvalPairResult>(
                    $"Eval requires the configured and active workstation runtimes to match. Configured: '{configuredRuntime ?? "unknown"}'; active: '{activeRuntime ?? "unknown"}'. Restart the workstation client after changing its runtime.",
                    ErrorKind.Conflict);
            }
            if (!ProjectGitSyncPreflight.IsActiveAgentRuntimeReady(device.ProbeJson))
                return Result.Failure<EvalPairResult>(
                    $"The active '{activeRuntime}' workstation runtime reports that it is unavailable or unhealthy. Check runtime diagnostics and retry after it becomes ready.",
                    ErrorKind.Conflict);
            runtime = configuredRuntime;
        }

        var briefResult = await _compileBrief.HandleAsync(
            new CompileBriefCommand(new CompileBriefRequest(
                request.ProjectId, null, request.Path, request.TaskId,
                request.BudgetTokens, false, false, false), command.Actor), ct);
        if (!briefResult.Success)
            return Result.Failure<EvalPairResult>(briefResult.Error ?? "Failed to compile brief.");

        var briefText = briefResult.Value!.BriefMarkdown;
        var trimmedPrompt = request.Prompt.Trim();
        var withBriefPrompt = string.IsNullOrWhiteSpace(briefText)
            ? trimmedPrompt
            : $"{briefText.Trim()}\n\n## Task request\n\n{trimmedPrompt}";
        var withoutBriefPrompt = trimmedPrompt;
        var pairId = Guid.NewGuid().ToString("n");

        var variants = new (EvalCondition Condition, string Runtime, string Prompt)[]
        {
            (EvalCondition.WithBrief, runtime, withBriefPrompt),
            (EvalCondition.WithoutBrief, runtime, withoutBriefPrompt)
        };

        var completed = new List<(EvalCondition Condition, string Runtime, Guid RunId, Guid CommandId)>(2);
        foreach (var variant in variants)
        {
            var recorded = await _recordEvalRun.HandleAsync(new RecordEvalRunCommand(
                new RecordEvalRunRequest(request.ProjectId, request.TaskId, pairId, variant.Condition)), ct);
            if (!recorded.Success)
                return Result.Failure<EvalPairResult>(recorded.Error ?? "Failed to record eval run.");

            await using (var pinDb = _dbFactory.CreateDbContext())
            {
                var run = await pinDb.EvalRuns.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(item => item.Id == recorded.Value!.Id, ct);
                if (run is null)
                    return Result.Failure<EvalPairResult>("The newly recorded eval run could not be reloaded.");
                run.Pin(
                    request.Model!.Trim(),
                    request.Temperature!.Value,
                    request.ReasoningEffort!.Trim(),
                    request.ToolPermissions!.Trim(),
                    request.TimeoutSeconds!.Value,
                    request.RepoRevision!.Trim(),
                    request.CheckCommand!.Trim(),
                    variant.Runtime);
                await pinDb.SaveChangesAsync(ct);
            }

            var enqueued = await _enqueueCommand.HandleAsync(new EnqueueCommandCommand(new EnqueueCommandRequest(
                request.DeviceId,
                callerId,
                WorkstationCommandKind.RunEvalTurn,
                BuildPayload(recorded.Value!.Id, request.TaskId, taskTitle!, variant.Prompt, variant.Runtime, request),
                request.ProjectId)), ct);
            if (!enqueued.Success)
                return Result.Failure<EvalPairResult>(enqueued.Error ?? "Failed to enqueue eval command.");

            completed.Add((variant.Condition, variant.Runtime, recorded.Value.Id, enqueued.Value!.Id));
        }

        return Result.Ok(new EvalPairResult(
            pairId,
            completed[0].RunId,
            completed[1].RunId,
            completed[0].CommandId,
            completed[1].CommandId));
    }

    private static string BuildPayload(Guid runId, Guid taskId, string taskTitle, string prompt, string runtime, EvalPairRequest request)
    {
        var payload = new JsonObject
        {
            ["evalRunId"] = runId.ToString("D"),
            ["taskId"] = taskId.ToString("D"),
            ["runtime"] = runtime,
            ["contextLimit"] = request.ContextLimit,
            ["title"] = $"Beacon eval: {taskTitle}",
            ["prompt"] = prompt,
            ["model"] = request.Model,
            ["checkCommand"] = request.CheckCommand,
            ["controls"] = new JsonObject
            {
                ["model"] = request.Model,
                ["temperature"] = JsonValue.Create(request.Temperature),
                ["reasoningEffort"] = request.ReasoningEffort,
                ["toolPermissions"] = request.ToolPermissions,
                ["timeoutSeconds"] = request.TimeoutSeconds,
                ["repoRevision"] = request.RepoRevision,
                ["checkCommand"] = request.CheckCommand
            }
        };

        if (!string.IsNullOrWhiteSpace(request.Path))
            payload["path"] = request.Path;

        return payload.ToJsonString();
    }
}
