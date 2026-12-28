namespace ProjectBeacon.Cli.Mcp;

using System.Text.Json.Nodes;
using Application.CodeIndex;
using Application.Mcp;
using Domain.Common;
using Domain.Enums;

public static partial class McpStdioServer
{
    private static JsonObject[] SessionTools() =>
    [
        Tool(McpToolNames.ModelBind, "Bind a pipeline role (planner, actor, review) to a local model backend. Requires Beacon API credentials and BEACON_PROJECT_ID.",
            Props(("role", "string", true), ("modelBackendId", "string", true))),
        Tool(McpToolNames.ModelStatus, "Show local model backends, role bindings and local model runtime status. Requires Beacon API credentials and BEACON_PROJECT_ID.",
            Props()),
        Tool(McpToolNames.TaskCreateSubtask, "Create a subtask on the session task; works only while the task pipeline is in the Planning or Executing stage. profile selects a built-in agent profile (explorer, implementer, bugfixer, test-writer, refactorer, docs-writer, build-config, verifier, knowledge-curator); optionalMcpTools requires profile. allowedMcpTools and optionalMcpTools are arrays of built-in tool names; allowedMcpTools can only narrow the profile's default grants and the API rejects expansion. allowedPaths is an array of safe repository-relative paths; some profiles require explicit allowedPaths or restrict them to their default subtree, and the error lists the allowed paths. wakePlannerAfter resumes the planner when this subtask completes.",
            Props(("instructions", "string", true), ("profile", "string", false), ("allowedMcpTools", "array", false), ("allowedPaths", "array", false), ("wakePlannerAfter", "boolean", false), ("optionalMcpTools", "array", false))),
        Tool(McpToolNames.SubtaskReportResult, "Report the result of an in-progress subtask. In Actor sessions, subtaskId defaults to the assigned subtask; a supplied ID must match. Requires Beacon API credentials, BEACON_PROJECT_ID and BEACON_TASK_ID.",
            Props(("subtaskId", "string", false), ("diffRef", "string", false), ("summary", "string", true), ("abstract", "string", false))),
        Tool(McpToolNames.TaskReviewVerdict, "Record a review verdict (approve, reopen_subtask) on the session task; only valid in the Reviewing stage with an existing review session. reopen_subtask requires subtaskId. Requires Beacon API credentials, BEACON_PROJECT_ID and BEACON_TASK_ID.",
            Props(("verdict", "string", true), ("note", "string", true), ("subtaskId", "string", false))),
        Tool(McpToolNames.TaskPipelineStatus, "Show the pipeline state (subtasks, sessions, verdicts) for the task linked to this chat. A task created during this chat becomes the active task automatically; no BEACON_TASK_ID setup or manual GUID copy is needed.",
            Props())
    ];

    private static JsonObject? RequireApi(JsonNode id, BeaconApiClient? api, McpEnvironment env)
    {
        var hasUrl = !string.IsNullOrWhiteSpace(env.Get("BEACON_API_URL"));
        var hasToken = !string.IsNullOrWhiteSpace(env.Get("BEACON_API_TOKEN"));
        if (hasUrl != hasToken)
            return ToolError(id, "BEACON_API_URL and BEACON_API_TOKEN must both be set, or both be unset.");
        if (api is not null)
            return null;
        if (hasUrl)
            return ToolError(id, "BEACON_API_URL must be a valid absolute HTTP(S) URL.");
        return ToolError(id, "BEACON_API_URL and BEACON_API_TOKEN are required for ProjectBeacon control-plane tools. File tools remain available without them.");
    }

    private static bool TryParseScope(McpEnvironment env, out Guid projectId, out Guid? taskId, out string? error)
    {
        projectId = Guid.Empty;
        taskId = null;
        var projectRaw = env.Get("BEACON_PROJECT_ID");
        if (string.IsNullOrWhiteSpace(projectRaw) || !Guid.TryParse(projectRaw, out projectId))
        {
            error = "BEACON_PROJECT_ID is not set (or is not a GUID). Set it to the project GUID for this MCP session.";
            return false;
        }

        var taskRaw = env.Get("BEACON_TASK_ID");
        if (string.IsNullOrWhiteSpace(taskRaw))
        {
            taskId = null;
            error = null;
            return true;
        }
        if (!Guid.TryParse(taskRaw, out var task))
        {
            taskId = null;
            error = "BEACON_TASK_ID is set but is not a GUID.";
            return false;
        }
        taskId = task;
        error = null;
        return true;
    }

    private static PipelineRole? ParseRole(JsonObject? args)
    {
        var raw = OptArg(args, "role");
        if (string.Equals(raw, "planner", StringComparison.OrdinalIgnoreCase))
            return PipelineRole.Planner;
        if (string.Equals(raw, "actor", StringComparison.OrdinalIgnoreCase))
            return PipelineRole.Actor;
        if (string.Equals(raw, "review", StringComparison.OrdinalIgnoreCase))
            return PipelineRole.Review;
        return null;
    }

    private static ReviewVerdictKind? ParseVerdict(JsonObject? args)
    {
        var raw = OptArg(args, "verdict");
        if (string.Equals(raw, "approve", StringComparison.OrdinalIgnoreCase))
            return ReviewVerdictKind.Approve;
        if (string.Equals(raw, "reopen_subtask", StringComparison.OrdinalIgnoreCase))
            return ReviewVerdictKind.ReopenSubtask;
        return null;
    }

    private static Guid? ParseGuid(JsonObject? args, string key)
    {
        var raw = OptArg(args, key);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return Guid.TryParse(raw, out var value) ? value : null;
    }

    private static bool TrySessionTask(McpEnvironment env, out Guid taskId, out string error)
    {
        if (!TryParseScope(env, out _, out var parsed, out var scopeError))
        {
            taskId = Guid.Empty;
            error = scopeError!;
            return false;
        }

        if (parsed is null)
        {
            taskId = Guid.Empty;
            error = "No task is linked to this chat session yet. Create a task with create_task first, or open the chat from an existing task.";
            return false;
        }

        taskId = parsed.Value;
        error = "";
        return true;
    }

    private static Task<JsonObject> ApiTextAsync(JsonNode id, McpToolText text) =>
        Task.FromResult(text.IsError
            ? ToolError(id, text.Text)
            : Result(id, text.ContentBlocks is { } blocks
                ? new JsonObject { ["content"] = blocks.DeepClone() }
                : Content(text.Text)));

    private static async Task<JsonObject> ContextCompileAsync(
        JsonNode id,
        JsonObject? args,
        FileWorkspace workspace,
        CodeIndex index,
        BeaconApiClient api,
        McpEnvironment env)
    {
        if (!TryParseScope(env, out var projectId, out var environmentTaskId, out var error))
            return ToolError(id, error!);

        var requestedProjectId = ReadCompileString(args, "projectId", out var projectError);
        if (projectError is not null)
            return ToolError(id, projectError);
        if (!string.IsNullOrWhiteSpace(requestedProjectId)
            && (!Guid.TryParse(requestedProjectId, out var parsedProjectId) || parsedProjectId != projectId))
            return ToolError(id, "projectId must match BEACON_PROJECT_ID for the current MCP workspace.");

        var requestedTaskId = ReadCompileString(args, "taskId", out var taskError);
        if (taskError is not null)
            return ToolError(id, taskError);

        var role = env.Get("BEACON_PIPELINE_ROLE");
        var isPipelineSession =
            string.Equals(role, PipelineRole.Planner.ToString(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, PipelineRole.Actor.ToString(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, PipelineRole.Review.ToString(), StringComparison.OrdinalIgnoreCase);
        var isTaskBoundInteractiveChat =
            string.IsNullOrWhiteSpace(role)
            && string.Equals(env.Get("BEACON_INTERACTIVE_CHAT"), "true", StringComparison.OrdinalIgnoreCase)
            && environmentTaskId is not null;
        Guid? taskId;
        if (isPipelineSession || isTaskBoundInteractiveChat)
        {
            if (environmentTaskId is null)
                return ToolError(id, "The session has no valid BEACON_TASK_ID scope.");
            if (!string.IsNullOrWhiteSpace(requestedTaskId)
                && (!Guid.TryParse(requestedTaskId, out var requestedId) || requestedId != environmentTaskId.Value))
                return ToolError(id, isPipelineSession
                    ? "taskId must match BEACON_TASK_ID for the current pipeline session."
                    : "taskId must match BEACON_TASK_ID for the current task-bound chat.");
            taskId = environmentTaskId;
        }
        else if (!string.IsNullOrWhiteSpace(requestedTaskId))
        {
            if (!Guid.TryParse(requestedTaskId, out var requestedId) || requestedId == Guid.Empty)
                return ToolError(id, "taskId must be a non-empty GUID.");
            taskId = requestedId;
        }
        else
        {
            taskId = environmentTaskId;
        }

        var requestedRepoId = ReadCompileString(args, "repoId", out var repoError);
        if (repoError is not null)
            return ToolError(id, repoError);
        Guid? repoId = null;
        if (!string.IsNullOrWhiteSpace(requestedRepoId))
        {
            if (!Guid.TryParse(requestedRepoId, out var parsedRepoId) || parsedRepoId == Guid.Empty)
                return ToolError(id, "repoId must be a non-empty GUID.");
            repoId = parsedRepoId;
        }

        var path = ReadCompileString(args, "path", out var pathError);
        if (pathError is not null)
            return ToolError(id, pathError);
        if (!string.IsNullOrWhiteSpace(path) && repoId is null)
            return ToolError(id, "path requires repoId because Context paths are repository-relative.");
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (!TryNormalizeCompilePath(path, out var normalizedPath, out var pathValidationError))
                return ToolError(id, pathValidationError!);
            path = normalizedPath;
        }

        var budgetTokens = ReadCompileInt(args, "budgetTokens", out var budgetError);
        if (budgetError is not null)
            return ToolError(id, budgetError);
        if (budgetTokens is <= 0)
            return ToolError(id, "budgetTokens must be greater than zero.");

        var handoff = ReadCompileFlag(args, "includeHandoff", false, out var handoffError);
        if (handoffError is not null)
            return ToolError(id, handoffError);
        if (handoff)
            return ToolError(id, "includeHandoff is not supported yet; no handoff capsule source is available.");

        var localIndexMatchesTarget = repoId is null || repoId == projectId;
        var includeTree = ReadCompileFlag(args, "includeTreeCapsule", localIndexMatchesTarget, out var treeError);
        if (treeError is not null)
            return ToolError(id, treeError);
        var includeChanged = ReadCompileFlag(args, "includeChangedScope", localIndexMatchesTarget, out var changedError);
        if (changedError is not null)
            return ToolError(id, changedError);
        if (!localIndexMatchesTarget && (includeTree || includeChanged))
            return ToolError(id, "The local CodeIndex is bound to this MCP workspace, not the selected RepoId. Set includeTreeCapsule and includeChangedScope to false for a different RepoId.");

        var result = await BriefPatcher.PatchCompileAsync(
            projectId.ToString("D"),
            taskId?.ToString("D"),
            repoId,
            string.IsNullOrWhiteSpace(path) ? null : path,
            budgetTokens,
            includeTree,
            includeChanged,
            index,
            api,
            CancellationToken.None);
        return result.IsError ? ToolError(id, result.Text) : Result(id, Content(result.Text));
    }

    private static bool TryNormalizeCompilePath(string path, out string normalizedPath, out string? error)
    {
        normalizedPath = string.Empty;
        error = null;
        var value = path.Trim().Replace('\\', '/');
        if (value.Length == 0)
            return true;
        if (value.StartsWith("/", StringComparison.Ordinal)
            || (value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':'))
        {
            error = "path must be relative to the selected repository.";
            return false;
        }

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0
            || segments.Any(segment => segment is "." or ".." || segment.Any(char.IsControl)))
        {
            error = "path contains an invalid path segment.";
            return false;
        }

        normalizedPath = string.Join('/', segments);
        return true;
    }

    private static string? ReadCompileString(JsonObject? args, string name, out string? error)
    {
        error = null;
        if (args is null || !args.TryGetPropertyValue(name, out var node) || node is null)
            return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return text;
        error = $"{name} must be a string.";
        return null;
    }

    private static int? ReadCompileInt(JsonObject? args, string name, out string? error)
    {
        error = null;
        if (args is null || !args.TryGetPropertyValue(name, out var node) || node is null)
            return null;
        if (node is JsonValue value && value.TryGetValue<int>(out var number))
            return number;
        error = $"{name} must be an integer.";
        return null;
    }

    private static bool ReadCompileFlag(JsonObject? args, string name, bool defaultValue, out string? error)
    {
        error = null;
        if (args is null || !args.TryGetPropertyValue(name, out var node) || node is null)
            return defaultValue;
        if (node is JsonValue value && value.TryGetValue<bool>(out var flag))
            return flag;
        error = $"{name} must be a boolean.";
        return defaultValue;
    }

    private static async Task<JsonObject> ModelBindAsync(JsonNode id, JsonObject? args, BeaconApiClient? api, McpEnvironment env)
    {
        if (RequireApi(id, api, env) is { } apiError)
            return apiError;
        var role = ParseRole(args);
        if (role is null)
            return ToolError(id, "missing or invalid 'role' (expected planner, actor or review)");
        var modelId = ParseGuid(args, "modelBackendId");
        if (modelId is null)
            return ToolError(id, "missing or invalid 'modelBackendId' (expected a GUID)");
        if (!TryParseScope(env, out _, out _, out var error))
            return ToolError(id, error!);
        return await ApiTextAsync(id, await McpApiTools.BindRoleAsync(role.Value, modelId.Value, api!));
    }

    private static async Task<JsonObject> ModelStatusAsync(JsonNode id, BeaconApiClient? api, McpEnvironment env)
    {
        if (RequireApi(id, api, env) is { } apiError)
            return apiError;
        if (!TryParseScope(env, out _, out _, out var error))
            return ToolError(id, error!);
        return await ApiTextAsync(id, await McpApiTools.ModelStatusAsync(api!));
    }

    internal static bool TryReadStringListArg(
        JsonObject? args,
        string key,
        out IReadOnlyList<string> values,
        out string? error)
    {
        values = [];
        error = null;
        var node = args?[key];
        if (node is null)
            return true;

        if (node is JsonArray array)
        {
            var parsed = new List<string>(array.Count);
            foreach (var item in array)
            {
                if (item is not JsonValue valueNode
                    || !valueNode.TryGetValue<string>(out var value)
                    || string.IsNullOrWhiteSpace(value))
                {
                    error = $"'{key}' must contain only non-empty strings.";
                    return false;
                }

                parsed.Add(value.Trim());
            }

            values = parsed;
            return true;
        }

        // Keep accepting the previous comma-separated string format while older clients roll forward.
        if (node is JsonValue legacyValue && legacyValue.TryGetValue<string>(out var legacyText))
        {
            values = SplitPrefixes(legacyText);
            return true;
        }

        error = $"'{key}' must be an array of strings.";
        return false;
    }

    private static async Task<JsonObject> TaskCreateSubtaskAsync(JsonNode id, JsonObject? args, BeaconApiClient? api, McpEnvironment env)
    {
        if (RequireApi(id, api, env) is { } apiError)
            return apiError;
        var instructions = OptArg(args, "instructions");
        if (string.IsNullOrWhiteSpace(instructions))
            return ToolError(id, "missing 'instructions'");
        if (!TryReadStringListArg(args, "allowedMcpTools", out var allowedTools, out var toolsError))
            return ToolError(id, toolsError!);
        if (!TryReadStringListArg(args, "allowedPaths", out var allowedPaths, out var pathsError))
            return ToolError(id, pathsError!);
        if (!TryReadStringListArg(args, "optionalMcpTools", out var optionalTools, out var optionalToolsError))
            return ToolError(id, optionalToolsError!);
        if (!TrySessionTask(env, out var taskId, out var error))
            return ToolError(id, error);
        var wakePlannerAfter = args?["wakePlannerAfter"] is JsonValue wakeValue
            && wakeValue.TryGetValue<bool>(out var wake)
            && wake;
        return await ApiTextAsync(id, await McpApiTools.CreateSubtaskAsync(
            taskId, instructions, allowedTools, allowedPaths, api!, OptArg(args, "profile"), wakePlannerAfter,
            optionalTools));
    }

    private static async Task<JsonObject> SubtaskReportResultAsync(JsonNode id, JsonObject? args, BeaconApiClient? api, McpEnvironment env)
    {
        if (RequireApi(id, api, env) is { } apiError)
            return apiError;
        var subtaskId = ParseGuid(args, "subtaskId");
        if (subtaskId is null)
            return ToolError(id, "missing or invalid 'subtaskId' (expected a GUID)");
        var diffRef = OptArg(args, "diffRef") ?? string.Empty;
        var summary = OptArg(args, "summary");
        if (string.IsNullOrWhiteSpace(summary))
            return ToolError(id, "missing 'summary'");
        if (!TrySessionTask(env, out var taskId, out var error))
            return ToolError(id, error);
        return await ApiTextAsync(id, await McpApiTools.ReportResultAsync(taskId, subtaskId.Value, diffRef, summary, api!, abstractText: OptArg(args, "abstract")));
    }

    private static async Task<JsonObject> TaskReviewVerdictAsync(JsonNode id, JsonObject? args, BeaconApiClient? api, McpEnvironment env)
    {
        if (RequireApi(id, api, env) is { } apiError)
            return apiError;
        var kind = ParseVerdict(args);
        if (kind is null)
            return ToolError(id, "missing or invalid 'verdict' (expected approve or reopen_subtask)");
        var note = OptArg(args, "note");
        if (string.IsNullOrWhiteSpace(note))
            return ToolError(id, "missing 'note'");
        var subtaskId = ParseGuid(args, "subtaskId");
        if (!TrySessionTask(env, out var taskId, out var error))
            return ToolError(id, error);
        return await ApiTextAsync(id, await McpApiTools.ReviewVerdictAsync(taskId, kind.Value, note, subtaskId, api!));
    }

    private static async Task<JsonObject> TaskPipelineStatusAsync(JsonNode id, BeaconApiClient? api, McpEnvironment env)
    {
        if (RequireApi(id, api, env) is { } apiError)
            return apiError;
        if (!TrySessionTask(env, out var taskId, out var error))
            return ToolError(id, error);
        return await ApiTextAsync(id, await McpApiTools.PipelineStatusAsync(taskId, api!));
    }
}
