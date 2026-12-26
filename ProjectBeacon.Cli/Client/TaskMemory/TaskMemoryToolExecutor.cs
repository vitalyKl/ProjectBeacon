namespace ProjectBeacon.Cli.Client.TaskMemory;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

/// <summary>Result of one Task Memory tool call: model-facing content plus an error flag.</summary>
internal sealed record TaskMemoryToolResult(string Content, bool IsError);

/// <summary>
/// Dispatches Task Memory tool calls to the contract/plan/journal/checkpoint and knowledge services.
/// Identity (project/task/subtask) is supplied by the caller from the authorized session, never from
/// tool arguments. Domain conflicts and validation failures become model-facing tool errors rather
/// than exceptions, so a bad argument never aborts the turn.
/// </summary>
internal sealed class TaskMemoryToolExecutor
{
    private static readonly JsonSerializerOptions SerializeOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Prefix marking a checkpoint worktree state captured from the real git HEAD.</summary>
    internal const string WorktreeHeadStatePrefix = "head=";

    /// <summary>Bound on how many differing files one drift report enumerates per direction.</summary>
    private const int MaxDriftFileReport = 10;

    private readonly TaskMemoryService _plan;
    private readonly TaskMemoryKnowledgeService _knowledge;
    private readonly Action<string>? _log;
    private readonly Func<string, CancellationToken, Task<WorktreeStateSnapshot?>>? _worktreeProbe;

    internal TaskMemoryToolExecutor(
        TaskMemoryService plan,
        TaskMemoryKnowledgeService knowledge,
        Action<string>? log = null,
        Func<string, CancellationToken, Task<WorktreeStateSnapshot?>>? worktreeProbe = null)
    {
        _plan = plan;
        _knowledge = knowledge;
        _log = log;
        _worktreeProbe = worktreeProbe;
    }

    internal async Task<TaskMemoryToolResult> ExecuteAsync(
        Guid projectId,
        Guid taskId,
        Guid? subtaskId,
        string toolName,
        JsonObject arguments,
        CancellationToken ct,
        string? worktreeRoot = null)
    {
        try
        {
            return await DispatchAsync(projectId, taskId, subtaskId, toolName, arguments, worktreeRoot, ct);
        }
        catch (TaskMemoryConflictException ex)
        {
            return Err($"Task Memory conflict: {ex.Message}");
        }
        catch (TaskMemoryValidationException ex)
        {
            return Err($"Task Memory validation: {ex.Message}");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"task memory tool '{toolName}' failed: {ex}");
            return Err($"Task Memory tool error: {ex.Message}");
        }
    }

    private async Task<TaskMemoryToolResult> DispatchAsync(
        Guid projectId, Guid taskId, Guid? subtaskId, string toolName, JsonObject args,
        string? worktreeRoot, CancellationToken ct)
        => toolName switch
        {
            TaskMemoryToolCatalog.PlanCreate => await PlanCreateAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.PlanRead => await PlanReadAsync(projectId, taskId, ct),
            TaskMemoryToolCatalog.PlanAddItem => await PlanAddItemAsync(projectId, taskId, subtaskId, args, ct),
            TaskMemoryToolCatalog.PlanUpdate => await PlanUpdateAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.PlanReorder => await PlanReorderAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.PlanComplete => await PlanCompleteAsync(projectId, taskId, subtaskId, args, worktreeRoot, ct),
            TaskMemoryToolCatalog.KnowledgeSave => await KnowledgeSaveAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.KnowledgeUpdate => await KnowledgeUpdateAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.KnowledgeSearch => await KnowledgeSearchAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.KnowledgeRead => await KnowledgeReadAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.KnowledgeLink => await KnowledgeLinkAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.KnowledgeArchive => await KnowledgeArchiveAsync(projectId, taskId, args, ct),
            TaskMemoryToolCatalog.Checkpoint => await CheckpointAsync(projectId, taskId, subtaskId, args, worktreeRoot, ct),
            TaskMemoryToolCatalog.CheckpointRead => await CheckpointReadAsync(projectId, taskId, ct),
            TaskMemoryToolCatalog.CheckpointHistory => await CheckpointHistoryAsync(projectId, taskId, ct),
            TaskMemoryToolCatalog.Recover => await RecoverAsync(projectId, taskId, worktreeRoot, ct),
            _ => Err($"Unknown Task Memory tool '{toolName}'.")
        };

    // ---- Plan tools ----

    private async Task<TaskMemoryToolResult> PlanCreateAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        await _plan.EnsureContractAsync(projectId, taskId, GetReqStr(args, "originalRequest"), ct);

        var constraints = GetStrArr(args, "constraints");
        var acceptance = GetStrArr(args, "acceptanceCriteria");
        if (constraints is not null || acceptance is not null)
            await _plan.UpdateContractAsync(projectId, taskId, acceptance, constraints, ct);

        var requirements = GetStrArr(args, "requirements");
        if (requirements is not null)
            foreach (var text in requirements)
                await _plan.UpsertRequirementAsync(projectId, taskId, null, text, ct);

        var clarifications = GetStrArr(args, "clarifications");
        if (clarifications is not null)
            foreach (var text in clarifications)
                await _plan.AddClarificationAsync(projectId, taskId, text, null, ct);

        var contract = await _plan.ReadContractAsync(projectId, taskId, ct);
        return Ok(JsonSerializer.Serialize(contract, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> PlanReadAsync(Guid projectId, Guid taskId, CancellationToken ct)
    {
        var items = await _plan.ReadPlanAsync(projectId, taskId, ct);
        var contract = await _plan.ReadContractAsync(projectId, taskId, ct);
        return Ok(JsonSerializer.Serialize(new { contract, plan = items }, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> PlanAddItemAsync(
        Guid projectId, Guid taskId, Guid? subtaskId, JsonObject args, CancellationToken ct)
    {
        var item = await _plan.AddPlanItemAsync(
            projectId, taskId,
            GetReqStr(args, "title"),
            GetStr(args, "description"),
            GetGuid(args, "parentId"),
            null,
            GetGuidArr(args, "dependencies"),
            GetStrArr(args, "acceptanceCriteria"),
            GetInt(args, "order"),
            GetStr(args, "justification"),
            subtaskId,
            ct);
        return Ok(JsonSerializer.Serialize(item, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> PlanUpdateAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        var status = GetStr(args, "status") is { } s && Enum.TryParse<TaskPlanItemStatus>(s, ignoreCase: true, out var parsed)
            ? parsed
            : (TaskPlanItemStatus?)null;
        var item = await _plan.UpdatePlanItemAsync(
            projectId, taskId,
            GetReqGuid(args, "itemId"),
            GetInt(args, "expectedRevision"),
            GetStr(args, "title"),
            GetStr(args, "description"),
            status,
            GetGuidArr(args, "dependencies"),
            null,
            GetStr(args, "justification"),
            null,
            null,
            ct);
        return Ok(JsonSerializer.Serialize(item, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> PlanReorderAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        var ordered = GetReqGuidArr(args, "orderedItemIds");
        var items = await _plan.ReorderPlanAsync(projectId, taskId, ordered, ct);
        return Ok(JsonSerializer.Serialize(items, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> PlanCompleteAsync(
        Guid projectId, Guid taskId, Guid? subtaskId, JsonObject args, string? worktreeRoot, CancellationToken ct)
    {
        var item = await _plan.CompletePlanItemAsync(
            projectId, taskId,
            GetReqGuid(args, "itemId"),
            GetInt(args, "expectedRevision"),
            GetStrArr(args, "evidenceRefs"),
            GetStr(args, "verificationNote"),
            ct);

        // A completed plan item is a significant moment (TZ §7): snapshot state so an interrupted
        // session can recover to this point without replaying the transcript. The observed git
        // state becomes the checkpoint baseline the recovery drift check compares against.
        var snapshot = await CaptureWorktreeSnapshotAsync(worktreeRoot, ct);
        await _plan.CreateCheckpointAsync(
            projectId, taskId,
            CheckpointTrigger.PlanItemCompleted,
            subtaskId,
            snapshot?.ChangedFiles,
            FormatWorktreeState(snapshot),
            null,
            ct);

        return Ok(JsonSerializer.Serialize(item, SerializeOptions));
    }

    // ---- Knowledge tools ----

    private async Task<TaskMemoryToolResult> KnowledgeSaveAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        var typeText = GetReqStr(args, "type");
        if (!Enum.TryParse<KnowledgeEntryType>(typeText, ignoreCase: true, out var type))
            throw new TaskMemoryValidationException($"Unknown knowledge type '{typeText}'.");
        var scope = GetStr(args, "scope") is { } sc && Enum.TryParse<TaskMemoryScope>(sc, ignoreCase: true, out var parsedScope)
            ? parsedScope
            : TaskMemoryScope.Task;
        var confidence = GetStr(args, "confidence") is { } c && Enum.TryParse<KnowledgeConfidence>(c, ignoreCase: true, out var parsedConf)
            ? parsedConf
            : KnowledgeConfidence.AgentConclusion;

        var entry = await _knowledge.SaveKnowledgeAsync(
            projectId, taskId, type, GetReqStr(args, "title"), GetReqStr(args, "content"),
            GetStrArr(args, "tags"), scope, GetGuid(args, "subtaskId"), confidence,
            GetStrArr(args, "sources"), GetStrArr(args, "planRefs"), null, ct);
        return Ok(JsonSerializer.Serialize(entry, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> KnowledgeUpdateAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        var confidence = GetStr(args, "confidence") is { } c && Enum.TryParse<KnowledgeConfidence>(c, ignoreCase: true, out var parsedConf)
            ? parsedConf
            : (KnowledgeConfidence?)null;
        var entry = await _knowledge.UpdateKnowledgeAsync(
            projectId, taskId, GetReqGuid(args, "entryId"), GetInt(args, "expectedVersion"),
            GetStr(args, "title"), GetStr(args, "content"), GetStrArr(args, "tags"), confidence,
            GetStrArr(args, "sources"), GetStrArr(args, "planRefs"), null, ct);
        return Ok(JsonSerializer.Serialize(entry, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> KnowledgeSearchAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        var type = GetStr(args, "type") is { } t && Enum.TryParse<KnowledgeEntryType>(t, ignoreCase: true, out var parsed)
            ? parsed
            : (KnowledgeEntryType?)null;
        var results = await _knowledge.SearchKnowledgeAsync(
            projectId, taskId, GetStr(args, "query"), type, GetStrArr(args, "tags"),
            GetGuid(args, "subtaskId"), GetBool(args, "includeArchived", false), GetInt(args, "take"), ct);
        return Ok(JsonSerializer.Serialize(results, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> KnowledgeReadAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        var entry = await _knowledge.ReadKnowledgeAsync(projectId, taskId, GetReqGuid(args, "entryId"), ct);
        return Ok(JsonSerializer.Serialize(entry, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> KnowledgeLinkAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        var entry = await _knowledge.LinkKnowledgeAsync(
            projectId, taskId, GetReqGuid(args, "entryId"),
            GetStrArr(args, "planRefs"), GetStrArr(args, "sources"), GetStrArr(args, "tags"), ct);
        return Ok(JsonSerializer.Serialize(entry, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> KnowledgeArchiveAsync(Guid projectId, Guid taskId, JsonObject args, CancellationToken ct)
    {
        var targetText = GetReqStr(args, "target");
        if (!Enum.TryParse<KnowledgeFreshness>(targetText, ignoreCase: true, out var target)
            || target is KnowledgeFreshness.Current)
            throw new TaskMemoryValidationException("Archive target must be 'outdated' or 'archived'.");
        var entry = await _knowledge.ArchiveKnowledgeAsync(projectId, taskId, GetReqGuid(args, "entryId"), target, ct);
        return Ok(JsonSerializer.Serialize(entry, SerializeOptions));
    }

    // ---- Checkpoint + recovery tools ----

    private async Task<TaskMemoryToolResult> CheckpointAsync(
        Guid projectId, Guid taskId, Guid? subtaskId, JsonObject args, string? worktreeRoot, CancellationToken ct)
    {
        var trigger = GetStr(args, "trigger") is { } t && Enum.TryParse<CheckpointTrigger>(t, ignoreCase: true, out var parsed)
            ? parsed
            : CheckpointTrigger.Manual;

        // Model-provided values win; anything the model left out is completed from the observed
        // git state so the checkpoint still carries a baseline the drift check can use.
        var snapshot = await CaptureWorktreeSnapshotAsync(worktreeRoot, ct);
        var checkpoint = await _plan.CreateCheckpointAsync(
            projectId, taskId,
            trigger,
            subtaskId,
            GetStrArr(args, "changedFiles") ?? snapshot?.ChangedFiles,
            GetStr(args, "worktreeState") ?? FormatWorktreeState(snapshot),
            GetStrArr(args, "testResults"),
            ct);
        return Ok(JsonSerializer.Serialize(checkpoint, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> CheckpointReadAsync(Guid projectId, Guid taskId, CancellationToken ct)
    {
        var checkpoint = await _plan.ReadCheckpointAsync(projectId, taskId, null, ct);
        return checkpoint is null
            ? Ok("No checkpoint has been saved for this task yet.")
            : Ok(JsonSerializer.Serialize(checkpoint, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> CheckpointHistoryAsync(Guid projectId, Guid taskId, CancellationToken ct)
    {
        var history = await _plan.CheckpointHistoryAsync(projectId, taskId, ct);
        return Ok(JsonSerializer.Serialize(history, SerializeOptions));
    }

    private async Task<TaskMemoryToolResult> RecoverAsync(
        Guid projectId, Guid taskId, string? worktreeRoot, CancellationToken ct)
    {
        var recovery = await _plan.RecoverAsync(projectId, taskId, ct);

        // TZ 13.5.7: report when the worktree no longer matches the checkpoint baseline, so a
        // recovered session reconciles real state instead of trusting a stale snapshot.
        var drift = await DescribeWorktreeDriftAsync(recovery.LastCheckpoint, worktreeRoot, ct);
        var payload = JsonSerializer.SerializeToNode(recovery, SerializeOptions) as JsonObject
            ?? throw new TaskMemoryValidationException("Task Memory recovery payload is not a JSON object.");
        payload["worktreeDrift"] = drift;
        return Ok(payload.ToJsonString());
    }

    // ---- Worktree observation ----

    private async Task<WorktreeStateSnapshot?> CaptureWorktreeSnapshotAsync(string? worktreeRoot, CancellationToken ct)
    {
        if (worktreeRoot is not { } root || _worktreeProbe is null)
            return null;

        try
        {
            return await _worktreeProbe(root, ct);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"task memory worktree probe failed: {ex.Message}");
            return null;
        }
    }

    private static string? FormatWorktreeState(WorktreeStateSnapshot? snapshot)
        => snapshot is null
            ? null
            : WorktreeHeadStatePrefix + (snapshot.HeadSha ?? string.Empty);

    private async Task<string?> DescribeWorktreeDriftAsync(
        TaskCheckpoint? checkpoint, string? worktreeRoot, CancellationToken ct)
    {
        if (checkpoint is null || worktreeRoot is not { } root || _worktreeProbe is null)
            return null;

        var recordedHead = checkpoint.WorktreeState is { } state
            && state.StartsWith(WorktreeHeadStatePrefix, StringComparison.Ordinal)
                ? state[WorktreeHeadStatePrefix.Length..]
                : null;

        // A checkpoint without any recorded worktree baseline asserts nothing to compare against.
        if (recordedHead is null && checkpoint.ChangedFiles.Count == 0)
            return null;

        var current = await CaptureWorktreeSnapshotAsync(root, ct);
        if (current is null)
            return null;

        var parts = new List<string>();
        if (recordedHead is not null
            && !string.Equals(recordedHead, current.HeadSha ?? string.Empty, StringComparison.Ordinal))
        {
            parts.Add($"head moved: checkpoint recorded {DisplayHead(recordedHead)}, " +
                      $"worktree is now at {DisplayHead(current.HeadSha)}");
        }

        var recordedFiles = checkpoint.ChangedFiles.ToHashSet(StringComparer.Ordinal);
        var currentFiles = current.ChangedFiles.ToHashSet(StringComparer.Ordinal);
        var added = currentFiles.Where(file => !recordedFiles.Contains(file)).Take(MaxDriftFileReport).ToList();
        var removed = recordedFiles.Where(file => !currentFiles.Contains(file)).Take(MaxDriftFileReport).ToList();
        if (added.Count > 0 || removed.Count > 0)
        {
            var details = new List<string>();
            if (added.Count > 0)
                details.Add("new: " + string.Join(", ", added));
            if (removed.Count > 0)
                details.Add("no longer reported: " + string.Join(", ", removed));
            parts.Add("changed files differ from the checkpoint (" + string.Join("; ", details) + ")");
        }

        if (parts.Count == 0)
            return null;

        return "worktree drift detected since the last checkpoint: " + string.Join("; ", parts)
            + ". Inspect and reconcile the worktree state before continuing; do not blindly repeat operations.";
    }

    private static string DisplayHead(string? headSha)
        => string.IsNullOrEmpty(headSha) ? "(no commit)" : headSha;

    // ---- Argument parsing helpers ----

    private static TaskMemoryToolResult Ok(string content) => new(content, false);

    private static TaskMemoryToolResult Err(string message) => new(message, true);

    private static string? GetStr(JsonObject args, string name) =>
        args.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue(out string? text)
            ? text
            : null;

    private static string GetReqStr(JsonObject args, string name) =>
        GetStr(args, name) is { } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw new TaskMemoryValidationException($"Missing required argument '{name}'.");

    private static IReadOnlyList<string>? GetStrArr(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is not JsonArray array)
            return null;
        var result = new List<string>();
        foreach (var item in array.OfType<JsonValue>())
            if (item.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                result.Add(text);
        return result.Count > 0 ? result : null;
    }

    private static int? GetInt(JsonObject args, string name) =>
        args.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue(out int number)
            ? number
            : null;

    private static bool GetBool(JsonObject args, string name, bool fallback) =>
        args.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue(out bool flag)
            ? flag
            : fallback;

    private static Guid? GetGuid(JsonObject args, string name) =>
        GetStr(args, name) is { } text && Guid.TryParse(text, out var guid) ? guid : null;

    private static Guid GetReqGuid(JsonObject args, string name) =>
        GetGuid(args, name) ?? throw new TaskMemoryValidationException($"Missing or invalid '{name}' (expected a Guid).");

    private static IReadOnlyList<Guid>? GetGuidArr(JsonObject args, string name)
    {
        var texts = GetStrArr(args, name);
        if (texts is null)
            return null;
        var result = new List<Guid>();
        foreach (var text in texts)
        {
            if (!Guid.TryParse(text, out var guid))
                throw new TaskMemoryValidationException($"'{name}' contains a non-Guid value '{text}'.");
            result.Add(guid);
        }
        return result;
    }

    private static IReadOnlyList<Guid> GetReqGuidArr(JsonObject args, string name) =>
        GetGuidArr(args, name) ?? throw new TaskMemoryValidationException($"Missing required argument '{name}'.");
}