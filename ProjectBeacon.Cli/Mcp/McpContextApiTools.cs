namespace ProjectBeacon.Cli.Mcp;

using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Common;
using Domain.Enums;

internal static partial class McpApiTools
{
    private static IEnumerable<McpTool> ContextTools() =>
    [
        new(McpToolNames.ContextCompile,
            "Compile project context for an optional repository-relative path and task. Pipeline sessions and task-bound chats are always pinned to BEACON_TASK_ID; a supplied taskId must match. Path requires repoId. In the stdio host, tree/changed-scope capsules default to the local CodeIndex when RepoId is omitted or matches BEACON_PROJECT_ID; disable both for another RepoId. Handoff capsules are not currently supported.",
            () => Props(("taskId", "string", false), ("path", "string", false), ("repoId", "string", false),
                ("budgetTokens", "integer", false), ("includeChangedScope", "boolean", false),
                ("includeTreeCapsule", "boolean", false), ("projectId", "string", false)), Compile),
        new(McpToolNames.ListContextNodes, "List Context sections for the project. Non-human ContextRead tokens see only Reviewed sections; NeedsReview drafts remain visible to the Human review inbox.",
            () => Props(("projectId", "string", false)), NodesList),
        new(McpToolNames.GetContextNode, "Get one Context section. Non-human ContextRead tokens cannot read a NeedsReview draft before Human approval.",
            () => Props(("nodeId", "string", true), ("projectId", "string", false)), NodeGet),
        new(McpToolNames.UpsertContextNode, "Create a context section or update an existing one. When updating, pass expectedRevision from get_context_node or list_context_nodes; stale or missing revisions are rejected. scopeType: Project, Repo, Path, Task. source defaults to Native.",
            () => Props(("title", "string", true), ("bodyMarkdown", "string", true), ("scopeType", "string", true),
                ("sectionId", "string", false), ("key", "string", false), ("path", "string", false),
                ("source", "string", false), ("sourcePath", "string", false), ("repoId", "string", false),
                ("taskId", "string", false), ("projectId", "string", false), ("expectedRevision", "integer", false)), NodeUpsert),
        new(McpToolNames.DeleteContextNode, "Delete a context section.",
            () => Props(("nodeId", "string", true), ("projectId", "string", false)), NodeDelete),
        new(McpToolNames.ContextCreateDraft, "Create or update a NeedsReview context draft. When updating an existing draft, pass expectedRevision from get_context_node or list_context_nodes; stale or missing revisions are rejected. A reviewed section cannot be overwritten by an agent.",
            () => Props(("title", "string", true), ("bodyMarkdown", "string", true), ("scopeType", "string", true),
                ("sectionId", "string", false), ("key", "string", false), ("path", "string", false),
                ("sourcePath", "string", false), ("repoId", "string", false), ("taskId", "string", false),
                ("projectId", "string", false), ("expectedRevision", "integer", false)), NodeDraft),
        new(McpToolNames.ExportAgentsMd, "Export AGENTS.md markdown for the project.",
            () => Props(("repoId", "string", false), ("path", "string", false), ("projectId", "string", false)), ExportAgents),
    ];

    private static async Task<McpToolText> Compile(JsonObject? args, BeaconApiClient api, McpEnvironment env, CancellationToken ct)
    {
        if (args?.ContainsKey("projectId") == true && Text(args, "projectId") is null)
            return new McpToolText(true, "projectId must be a GUID string.");
        if (!TryProject(env, args, out var projectId, out var error))
            return new McpToolText(true, error);

        var environmentProject = env.Get("BEACON_PROJECT_ID");
        if (!string.IsNullOrWhiteSpace(environmentProject)
            && (!Guid.TryParse(environmentProject, out var boundProjectId) || boundProjectId != projectId))
            return new McpToolText(true, "projectId must match BEACON_PROJECT_ID for the current MCP workspace.");

        if (args is not null && args.TryGetPropertyValue("includeHandoff", out var handoffNode) && handoffNode is not null)
        {
            var handoffFlag = Flag(args, "includeHandoff");
            if (handoffFlag is null)
                return new McpToolText(true, "includeHandoff must be a boolean.");
            if (handoffFlag.Value)
                return new McpToolText(true, "includeHandoff is not supported yet; no handoff capsule source is available.");
        }

        var role = env.Get("BEACON_PIPELINE_ROLE");
        var isPipelineSession =
            string.Equals(role, PipelineRole.Planner.ToString(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, PipelineRole.Actor.ToString(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, PipelineRole.Review.ToString(), StringComparison.OrdinalIgnoreCase);

        if (args?.ContainsKey("taskId") == true && Text(args, "taskId") is null)
            return new McpToolText(true, "taskId must be a GUID string.");

        var environmentTask = env.Get("BEACON_TASK_ID");
        var requestedTask = Text(args, "taskId");
        string? taskId;
        if (isPipelineSession)
        {
            if (!Guid.TryParse(environmentTask, out var pinnedTaskId) || pinnedTaskId == Guid.Empty)
                return new McpToolText(true, "The pipeline session has no valid BEACON_TASK_ID scope.");
            if (!string.IsNullOrWhiteSpace(requestedTask)
                && (!Guid.TryParse(requestedTask, out var requestedTaskId) || requestedTaskId != pinnedTaskId))
                return new McpToolText(true, "taskId must match BEACON_TASK_ID for the current pipeline session.");
            taskId = pinnedTaskId.ToString("D");
        }
        else
        {
            if (Guid.TryParse(environmentTask, out var boundTaskId) && boundTaskId != Guid.Empty)
            {
                if (!string.IsNullOrWhiteSpace(requestedTask)
                    && (!Guid.TryParse(requestedTask, out var requestedTaskId) || requestedTaskId != boundTaskId))
                    return new McpToolText(true, "taskId must match BEACON_TASK_ID for the current task-bound chat.");
                taskId = boundTaskId.ToString("D");
            }
            else
            {
                taskId = requestedTask ?? environmentTask;
                if (!string.IsNullOrWhiteSpace(taskId)
                    && (!Guid.TryParse(taskId, out var parsedTaskId) || parsedTaskId == Guid.Empty))
                    return new McpToolText(true, "taskId must be a non-empty GUID.");
            }
        }

        if (args?.ContainsKey("repoId") == true && Text(args, "repoId") is null)
            return new McpToolText(true, "repoId must be a GUID string.");

        var requestedRepo = Text(args, "repoId");
        Guid? repoId = null;
        if (!string.IsNullOrWhiteSpace(requestedRepo))
        {
            if (!Guid.TryParse(requestedRepo, out var parsedRepoId) || parsedRepoId == Guid.Empty)
                return new McpToolText(true, "repoId must be a non-empty GUID.");
            repoId = parsedRepoId;
        }

        var path = Text(args, "path");
        if (args?.ContainsKey("path") == true && path is null)
            return new McpToolText(true, "path must be a string.");
        if (!string.IsNullOrWhiteSpace(path) && repoId is null)
            return new McpToolText(true, "path requires repoId because Context paths are repository-relative.");

        var budget = IntArg(args, "budgetTokens");
        if (args?.ContainsKey("budgetTokens") == true && budget is null)
            return new McpToolText(true, "budgetTokens must be an integer.");
        if (budget is <= 0)
            return new McpToolText(true, "budgetTokens must be greater than zero.");

        bool? changedFlag = Flag(args, "includeChangedScope");
        if (args?.ContainsKey("includeChangedScope") == true && changedFlag is null)
            return new McpToolText(true, "includeChangedScope must be a boolean.");
        bool? treeFlag = Flag(args, "includeTreeCapsule");
        if (args?.ContainsKey("includeTreeCapsule") == true && treeFlag is null)
            return new McpToolText(true, "includeTreeCapsule must be a boolean.");

        var body = new JsonObject
        {
            ["includeHandoff"] = false,
            ["includeChangedScope"] = changedFlag ?? false,
            ["includeTreeCapsule"] = treeFlag ?? false
        };
        Put(body, "path", path);
        if (repoId is { } selectedRepoId)
            body["repoId"] = selectedRepoId.ToString("D");
        Put(body, "taskId", taskId);
        if (budget is not null)
            body["budgetTokens"] = budget.Value;

        return await SendAsync(api, HttpMethod.Post, $"v1/projects/{projectId:D}/context/compile", body, ct);
    }

    private static async Task<McpToolText> NodesList(JsonObject? args, BeaconApiClient api, McpEnvironment env, CancellationToken ct)
    {
        if (!TryProject(env, args, out var projectId, out var error))
            return new McpToolText(true, error);
        return await SendAsync(api, HttpMethod.Get, $"v1/projects/{projectId:D}/context/nodes", null, ct);
    }

    private static async Task<McpToolText> NodeGet(JsonObject? args, BeaconApiClient api, McpEnvironment env, CancellationToken ct)
    {
        if (!TryProject(env, args, out var projectId, out var error))
            return new McpToolText(true, error);
        if (!TryGuid(args, "nodeId", out var nodeId))
            return new McpToolText(true, "missing or invalid 'nodeId'");
        return await SendAsync(api, HttpMethod.Get, $"v1/projects/{projectId:D}/context/nodes/{nodeId:D}", null, ct);
    }

    private static async Task<McpToolText> NodeUpsert(JsonObject? args, BeaconApiClient api, McpEnvironment env, CancellationToken ct)
    {
        if (!TryProject(env, args, out var projectId, out var error))
            return new McpToolText(true, error);
        var title = Text(args, "title");
        var bodyMarkdown = Text(args, "bodyMarkdown");
        var scopeType = Text(args, "scopeType");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(bodyMarkdown) || string.IsNullOrWhiteSpace(scopeType))
            return new McpToolText(true, "title, bodyMarkdown, and scopeType are required");
        var body = new JsonObject
        {
            ["title"] = title,
            ["bodyMarkdown"] = bodyMarkdown,
            ["scopeType"] = scopeType,
            ["source"] = Text(args, "source") ?? "Native"
        };
        Put(body, "sectionId", Text(args, "sectionId"));
        Put(body, "key", Text(args, "key"));
        Put(body, "path", Text(args, "path"));
        Put(body, "sourcePath", Text(args, "sourcePath"));
        Put(body, "repoId", Text(args, "repoId"));
        Put(body, "taskId", Text(args, "taskId"));
        var expectedRevision = IntArg(args, "expectedRevision");
        if (expectedRevision is not null)
            body["expectedRevision"] = expectedRevision.Value;
        return await SendAsync(api, HttpMethod.Post, $"v1/projects/{projectId:D}/context/nodes", body, ct);
    }

    private static async Task<McpToolText> NodeDraft(
        JsonObject? args, BeaconApiClient api, McpEnvironment env, CancellationToken ct)
    {
        if (!TryProject(env, args, out var projectId, out var error))
            return new McpToolText(true, error);
        var title = Text(args, "title");
        var bodyMarkdown = Text(args, "bodyMarkdown");
        var scopeType = Text(args, "scopeType");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(bodyMarkdown)
            || string.IsNullOrWhiteSpace(scopeType))
            return new McpToolText(true, "title, bodyMarkdown, and scopeType are required");
        var body = new JsonObject
        {
            ["title"] = title,
            ["bodyMarkdown"] = bodyMarkdown,
            ["scopeType"] = scopeType
        };
        Put(body, "sectionId", Text(args, "sectionId"));
        Put(body, "key", Text(args, "key"));
        Put(body, "path", Text(args, "path"));
        Put(body, "sourcePath", Text(args, "sourcePath"));
        Put(body, "repoId", Text(args, "repoId"));
        Put(body, "taskId", Text(args, "taskId"));
        var expectedRevision = IntArg(args, "expectedRevision");
        if (expectedRevision is not null)
            body["expectedRevision"] = expectedRevision.Value;
        return await SendAsync(api, HttpMethod.Post, $"v1/projects/{projectId:D}/context/drafts", body, ct);
    }

    private static async Task<McpToolText> NodeDelete(JsonObject? args, BeaconApiClient api, McpEnvironment env, CancellationToken ct)
    {
        if (!TryProject(env, args, out var projectId, out var error))
            return new McpToolText(true, error);
        if (!TryGuid(args, "nodeId", out var nodeId))
            return new McpToolText(true, "missing or invalid 'nodeId'");
        return await SendAsync(api, HttpMethod.Delete, $"v1/projects/{projectId:D}/context/nodes/{nodeId:D}", null, ct);
    }

    private static async Task<McpToolText> ExportAgents(JsonObject? args, BeaconApiClient api, McpEnvironment env, CancellationToken ct)
    {
        if (!TryProject(env, args, out var projectId, out var error))
            return new McpToolText(true, error);
        var query = new List<string>();
        var repoId = Text(args, "repoId");
        var path = Text(args, "path");
        if (!string.IsNullOrWhiteSpace(repoId))
            query.Add("repoId=" + Uri.EscapeDataString(repoId));
        if (!string.IsNullOrWhiteSpace(path))
            query.Add("path=" + Uri.EscapeDataString(path));
        var suffix = query.Count == 0 ? "" : "?" + string.Join("&", query);
        return await SendAsync(api, HttpMethod.Get, $"v1/projects/{projectId:D}/context/export/agents-md{suffix}", null, ct);
    }

}