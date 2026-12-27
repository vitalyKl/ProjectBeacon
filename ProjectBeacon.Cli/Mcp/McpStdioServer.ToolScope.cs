namespace ProjectBeacon.Cli.Mcp;

using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Common;

public static partial class McpStdioServer
{
    private static async Task<JsonObject> ListToolsAsync(JsonNode id, BeaconApiClient? api, McpEnvironment env)
    {
        var tools = Tools();
        var role = env.Get("BEACON_PIPELINE_ROLE");
        if (string.Equals(role, "Eval", StringComparison.OrdinalIgnoreCase))
            return Result(id, new JsonObject { ["tools"] = FilterToolsByName(tools, EvalAllowedTools) });

        var hasBoundTask = Guid.TryParse(env.Get("BEACON_TASK_ID"), out var taskId) && taskId != Guid.Empty;
        var isInteractiveChat = string.Equals(
            env.Get("BEACON_INTERACTIVE_CHAT"), "true", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(role) && hasBoundTask && !isInteractiveChat)
            return Result(id, new JsonObject { ["tools"] = new JsonArray() });
        if (string.IsNullOrWhiteSpace(role) && isInteractiveChat && hasBoundTask && api is null)
            return Result(id, new JsonObject { ["tools"] = new JsonArray() });
        if (api is null || !hasBoundTask)
        {
            if (IsPipelineRole(role))
                return Result(id, new JsonObject { ["tools"] = new JsonArray() });
            return Result(id, new JsonObject { ["tools"] = tools });
        }

        var (ok, _, body) = await api.SendAsync(
            HttpMethod.Get, $"v1/tasks/{taskId:D}/pipeline", null, CancellationToken.None);
        if (!ok || !HasSubtasksArray(body))
            return Result(id, new JsonObject { ["tools"] = new JsonArray() });

        var allowlists = SubtaskScopeGuard.ParsePipeline(body);
        if (string.Equals(role, "Planner", StringComparison.OrdinalIgnoreCase))
            return Result(id, new JsonObject { ["tools"] = FilterToolsByName(tools, PipelineToolPolicy.ToolsForRole("Planner")) });
        if (string.Equals(role, "Review", StringComparison.OrdinalIgnoreCase))
            return Result(id, new JsonObject { ["tools"] = FilterToolsByName(tools, PipelineToolPolicy.ToolsForRole("Review")) });

        if (string.IsNullOrWhiteSpace(role) && isInteractiveChat)
        {
            // This is a human-directed chat bound to a task, not a pipeline Actor turn.
            // Its explicit task allowlist is narrower than the project catalog, while
            // server-side API authorization pins every task operation to BEACON_TASK_ID.
            // Pipeline SubtaskScopeGuard remains exclusive to actual pipeline roles.
            var taskTools = FilterToolsByName(tools, TaskBoundChatTools);
            return Result(id, new JsonObject { ["tools"] = taskTools });
        }

        if (allowlists.Count == 0)
        {
            // A task-bound interactive chat is human-directed, not a pipeline Actor.
            // It receives a deliberately bounded task toolbox; every task API call is
            // still pinned to the server-issued BEACON_TASK_ID by McpApiWire and the API.
            if (string.IsNullOrWhiteSpace(role)
                && string.Equals(env.Get("BEACON_INTERACTIVE_CHAT"), "true", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(env.Get("BEACON_TASK_ID"), out var boundTaskId)
                && boundTaskId != Guid.Empty)
                return Result(id, new JsonObject { ["tools"] = FilterToolsByName(tools, TaskBoundChatTools) });

            // Pipeline roles must have a readable server-authorized task/subtask scope.
            return Result(id, new JsonObject { ["tools"] = new JsonArray() });
        }

        Guid? explicitSubtaskId = Guid.TryParse(env.Get("BEACON_SUBTASK_ID"), out var subtaskId)
            ? subtaskId
            : null;
        if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase))
        {
            if (explicitSubtaskId is not { } actorSubtaskId)
                return Result(id, new JsonObject { ["tools"] = new JsonArray() });

            var actorSubtask = allowlists.FirstOrDefault(s => s.Id == actorSubtaskId);
            if (actorSubtask.Id == Guid.Empty
                || !string.Equals(actorSubtask.Status, "InProgress", StringComparison.OrdinalIgnoreCase))
                return Result(id, new JsonObject { ["tools"] = new JsonArray() });
        }

        var filtered = SubtaskScopeGuard.FilterTools(tools, allowlists, explicitSubtaskId);
        if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase))
            filtered = FilterActorTools(filtered, allowlists, explicitSubtaskId);

        // Lifecycle calls and task status are always available to an Actor.
        // The status tool is read-only; it does not grant queue or pipeline control.
        if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var tool in tools)
            {
                var name = tool?["name"]?.GetValue<string>();
                if (name is not null
                    && (ActorTerminalTools.Contains(name, StringComparer.OrdinalIgnoreCase)
                        || PipelineToolPolicy.ActorReadOnlyAlwaysTools.Contains(name, StringComparer.OrdinalIgnoreCase))
                    && !filtered.Any(existing => string.Equals(
                        existing?["name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)))
                    filtered.Add(tool!.DeepClone());
            }
        }

        return Result(id, new JsonObject { ["tools"] = filtered });
    }

    private static readonly IReadOnlyList<string> TaskBoundChatTools = Array.AsReadOnly(new[]
    {
        McpToolNames.GetProject, McpToolNames.GetTask, McpToolNames.ListTaskSteps,
        McpToolNames.UpdateTask, McpToolNames.SetTaskStatus, McpToolNames.SetTaskSubstage,
        McpToolNames.ClaimTask, McpToolNames.TaskAttachFile,
        McpToolNames.TaskListAttachments, McpToolNames.TaskReadAttachment, McpToolNames.SetTaskDependencies,
        McpToolNames.AddReviewNotes, McpToolNames.AddTaskStep,
        McpToolNames.FinishWork, McpToolNames.VersionCheck,
        McpToolNames.VersionImpact, McpToolNames.ReleaseContext, McpToolNames.GetTaskVersionImpact,
        McpToolNames.ContextCompile, McpToolNames.ListContextNodes,
        McpToolNames.GetContextNode, McpToolNames.ExportAgentsMd, McpToolNames.ListConstraints,
        McpToolNames.GetConstraint, McpToolNames.ListDecisions, McpToolNames.GetDecision,
        McpToolNames.TaskPipelineStatus, McpToolNames.WorkspaceIndex, McpToolNames.WorkspaceRead,
        McpToolNames.WorkspaceCreateNote, McpToolNames.WorkspaceAppendNote, McpToolNames.WorkspaceReplaceNote,
        McpToolNames.ReadFile, McpToolNames.WriteFile, McpToolNames.ApplyPatch, McpToolNames.GetTree,
        McpToolNames.SearchCode, McpToolNames.GetChangedScope, McpToolNames.GetSignatures,
        McpToolNames.GetCallers, McpToolNames.HashRange, McpToolNames.HashFile, McpToolNames.HashText
    });

    private static readonly IReadOnlyList<string> ReadOnlyWorkspaceTools = PipelineToolPolicy.ReadOnlyWorkspaceTools;
    private static readonly IReadOnlyList<string> PlannerSupervisorTools = PipelineToolPolicy.PlannerSupervisorTools;
    private static readonly IReadOnlyList<string> ReviewerSupervisorTools = PipelineToolPolicy.ReviewerSupervisorTools;
    private static readonly IReadOnlyList<string> PlannerTools = PipelineToolPolicy.PlannerTools;
    private static readonly IReadOnlyList<string> ReviewerTools = PipelineToolPolicy.ReviewerTools;
    private static readonly IReadOnlyList<string> ActorTerminalTools = PipelineToolPolicy.ActorTerminalTools;
    private static readonly IReadOnlyList<string> ActorWorkspaceTools = PipelineToolPolicy.ActorWorkspaceTools;
    private static readonly IReadOnlyList<string> ActorForbiddenTools = PipelineToolPolicy.ActorForbiddenTools;

    private static readonly string[] EvalAllowedTools =
    [
        ..ReadOnlyWorkspaceTools,
        McpToolNames.WriteFile, McpToolNames.ApplyPatch,
        McpToolNames.GetProject, McpToolNames.ListTasks, McpToolNames.GetTask, McpToolNames.ListTaskSteps,
        McpToolNames.ListContextNodes, McpToolNames.GetContextNode, McpToolNames.ExportAgentsMd,
        McpToolNames.ListConstraints, McpToolNames.GetConstraint,
        McpToolNames.ListDecisions, McpToolNames.GetDecision,
        McpToolNames.ListMilestones, McpToolNames.GetMilestone,
        McpToolNames.ListLabels, McpToolNames.MatchLabel, McpToolNames.ListReports, McpToolNames.GetReport
    ];

    private static JsonArray FilterToolsByName(JsonArray tools, IReadOnlyList<string> names)
    {
        var allowed = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new JsonArray();
        foreach (var tool in tools)
        {
            var name = tool?["name"]?.GetValue<string>();
            if (name is not null && allowed.Contains(name))
                result.Add(tool!.DeepClone());
        }
        return result;
    }

    private static JsonArray FilterActorTools(
        JsonArray tools,
        IReadOnlyList<SubtaskScopeGuard.Allowlist> allowlists,
        Guid? explicitSubtaskId)
    {
        var result = new JsonArray();
        if (explicitSubtaskId is not { } id)
            return result;

        var active = allowlists.FirstOrDefault(s => s.Id == id);
        if (active.Id == Guid.Empty)
            return result;

        foreach (var tool in tools)
        {
            var name = tool?["name"]?.GetValue<string>();
            if (name is null || !IsActorToolAllowed(name))
                continue;

            // Empty AllowedMcpTools has historically meant "unrestricted" for generic MCP
            // clients. Pipeline Actors have a stricter contract: only explicitly granted
            // workspace tools are exposed, while lifecycle tools are added below.
            if (!ActorTerminalTools.Contains(name, StringComparer.OrdinalIgnoreCase)
                && !IsGrantedToSubtask(active.Tools, name))
                continue;

            result.Add(tool!.DeepClone());
        }
        return result;
    }

    private static bool IsGrantedToSubtask(IReadOnlyList<string> grants, string tool)
    {
        if (PipelineToolPolicy.LegacyWorkspaceGrantCovers(grants, tool))
            return true;
        var aliases = McpToolCatalog.TryGet(tool, out var descriptor)
            ? descriptor!.Aliases
            : [$"beacon_{tool}"];
        return grants.Any(entry =>
            string.Equals(entry, tool, StringComparison.OrdinalIgnoreCase)
            || aliases.Any(alias => string.Equals(entry, alias, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? RejectActorToolGrant(
        string tool,
        IReadOnlyList<SubtaskScopeGuard.Allowlist> allowlists,
        Guid? explicitSubtaskId)
    {
        if (explicitSubtaskId is not { } id)
            return "Actor pipeline sessions require an explicit subtask scope.";

        var active = allowlists.FirstOrDefault(s => s.Id == id);
        if (active.Id == Guid.Empty)
            return "subtask not found";

        if (PipelineToolPolicy.ActorReadOnlyAlwaysTools.Contains(tool, StringComparer.OrdinalIgnoreCase))
            return null;

        return IsGrantedToSubtask(active.Tools, tool)
            ? null
            : $"tool '{tool}' is not allowed for this subtask";
    }

    private static bool IsActorToolAllowed(string tool)
    {
        if (ActorForbiddenTools.Contains(tool, StringComparer.OrdinalIgnoreCase))
            return false;
        if (PipelineToolPolicy.ToolsForRole("Actor").Contains(tool, StringComparer.OrdinalIgnoreCase))
            return true;
        // Non-API workstation tools (for example argv execution) are governed by their
        // own isolated-workspace and approval checks; they are not MCP control-plane grants.
        return !McpApiTools.IsApiTool(tool);
    }

    private static bool IsPipelineRole(string? role)
        => string.Equals(role, "Planner", StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, "Review", StringComparison.OrdinalIgnoreCase);

    private static string? ValidatePipelineRoleTool(string tool, McpEnvironment env)
    {
        var role = env.Get("BEACON_PIPELINE_ROLE");
        if (string.IsNullOrWhiteSpace(role)
            && Guid.TryParse(env.Get("BEACON_TASK_ID"), out var boundTaskId)
            && boundTaskId != Guid.Empty)
        {
            if (!string.Equals(env.Get("BEACON_INTERACTIVE_CHAT"), "true", StringComparison.OrdinalIgnoreCase))
                return "Task-scoped MCP tools require an explicitly authorized interactive chat.";
            if (!TaskBoundChatTools.Contains(tool, StringComparer.OrdinalIgnoreCase))
                return $"Tool '{tool}' is not available in a task-bound interactive chat.";
        }
        if (string.Equals(role, "Planner", StringComparison.OrdinalIgnoreCase))
            return PipelineToolPolicy.ToolsForRole("Planner").Contains(tool, StringComparer.OrdinalIgnoreCase)
                ? null
                : $"Tool '{tool}' is not allowed for the Planner pipeline role.";
        if (string.Equals(role, "Review", StringComparison.OrdinalIgnoreCase))
            return PipelineToolPolicy.ToolsForRole("Review").Contains(tool, StringComparer.OrdinalIgnoreCase)
                ? null
                : $"Tool '{tool}' is not allowed for the Reviewer pipeline role.";
        if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase))
            return IsActorToolAllowed(tool)
                ? null
                : $"Tool '{tool}' is not allowed for the Actor pipeline role.";
        if (string.Equals(role, "Eval", StringComparison.OrdinalIgnoreCase))
            return EvalAllowedTools.Contains(tool, StringComparer.OrdinalIgnoreCase)
                ? null
                : $"Tool '{tool}' is not allowed for the Eval runtime scope.";
        return null;
    }

    private static bool IsActorTerminalTool(string tool)
        => ActorTerminalTools.Contains(tool, StringComparer.OrdinalIgnoreCase);

    private static bool HasSubtasksArray(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("subtasks", out var subtasks)
                && subtasks.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

}
