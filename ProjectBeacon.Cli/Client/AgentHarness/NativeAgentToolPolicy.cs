namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Common;
using ProjectBeacon.Application.Runtime;

/// <summary>Centralized policy decisions for native tool exposure, authorization, and caching.</summary>
internal static class NativeAgentToolPolicy
{
    public static bool IsPlanToolAllowed(string name) =>
        PipelineToolPolicy.InteractivePlanTools.Contains(name, StringComparer.Ordinal);

    public static bool IsPlanModeCommandExecutionBlocked(string agentMode, string? toolName)
        => string.Equals(agentMode, "plan", StringComparison.Ordinal)
            && toolName is "run_command" or "service_start" or "service_stop"
                or PipelineToolPolicy.GitCommit or PipelineToolPolicy.GitIntegrate
                or PipelineToolPolicy.GitPublish or PipelineToolPolicy.GitPullRequest;

    public static JsonArray FilterPlanTools(JsonArray tools) =>
        FilterToolsByPolicy(tools, PipelineToolPolicy.InteractivePlanTools, allowList: true);

    public static JsonArray FilterDeniedTools(JsonArray tools, IReadOnlyList<string> deniedTools) =>
        FilterToolsByPolicy(tools, deniedTools, allowList: false);

    private static JsonArray FilterToolsByPolicy(JsonArray tools, IReadOnlyList<string> names, bool allowList)
    {
        var selected = names.ToHashSet(StringComparer.Ordinal);
        var filtered = new JsonArray();
        foreach (var tool in tools)
        {
            var name = tool?["function"]?["name"]?.GetValue<string>();
            if (name is not null && (selected.Contains(name) == allowList))
                filtered.Add(tool!.DeepClone());
        }
        return filtered;
    }

    public static bool IsSuccessfulTerminalTool(string? role, string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(toolName)) return false;
        if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase))
            return toolName is McpToolNames.SubtaskReportResult or McpToolNames.PipelineFailSubtask;
        if (string.Equals(role, "Planner", StringComparison.OrdinalIgnoreCase))
            return toolName == McpToolNames.PipelineStartReview;
        if (!string.Equals(role, "Review", StringComparison.OrdinalIgnoreCase)) return false;
        // pipeline_approve requires a verified human session; it is not a reviewer terminal tool.
        if (toolName != McpToolNames.TaskReviewVerdict || string.IsNullOrWhiteSpace(argumentsJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (!document.RootElement.TryGetProperty("verdict", out var verdict) || verdict.ValueKind != JsonValueKind.String) return false;
            var normalized = new string((verdict.GetString() ?? string.Empty).Where(char.IsLetterOrDigit).ToArray());
            return string.Equals(normalized, "reopensubtask", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

    public static bool IsAdvertisedMcpTool(JsonArray tools, string name)
    {
        foreach (var tool in tools)
        {
            if (string.Equals(
                tool?["function"]?["name"]?.GetValue<string>(),
                name,
                StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static readonly HashSet<string> CacheableReadOnlyTools = new(StringComparer.Ordinal)
    {
        McpToolNames.ReadFile, McpToolNames.GetProject, McpToolNames.GetTask, McpToolNames.ListTasks,
        McpToolNames.GetMilestone, McpToolNames.ListMilestones, McpToolNames.ListLabels, McpToolNames.ContextCompile,
        McpToolNames.SearchCode
    };

    internal static bool MayRequestUserInput(string? tool)
        => string.Equals(tool, "ask_user", StringComparison.Ordinal)
            || string.Equals(tool, "suggest_command_prefixes", StringComparison.Ordinal)
            || string.Equals(tool, "run_command", StringComparison.Ordinal)
            || string.Equals(tool, "service_start", StringComparison.Ordinal);

    /// <summary>Workspace writes and repository mutations run alone so file edits cannot race commits or publication.</summary>
    internal static bool RequiresExclusiveWorktreeExecution(string? tool) =>
        string.Equals(tool, "repo_sync", StringComparison.Ordinal)
        || string.Equals(tool, McpToolNames.WriteFile, StringComparison.Ordinal)
        || string.Equals(tool, McpToolNames.ApplyPatch, StringComparison.Ordinal)
        || string.Equals(tool, "git_commit", StringComparison.Ordinal)
        || string.Equals(tool, "git_integrate", StringComparison.Ordinal)
        || string.Equals(tool, "git_publish", StringComparison.Ordinal)
        || string.Equals(tool, "git_pr", StringComparison.Ordinal);

    /// <summary>
    /// A mutation in a model-emitted batch makes order observable (for example write_file then
    /// read_file). Execute all non-interactive calls in that batch sequentially in model order.
    /// </summary>
    internal static bool RequiresOrderedBatchExecution(IEnumerable<string?> toolNames) =>
        toolNames.Any(RequiresExclusiveWorktreeExecution);

    public static bool IsCacheableTool(string? name)
        => name is not null && CacheableReadOnlyTools.Contains(name);

    internal static string CreateToolCacheKey(string tool, JsonObject arguments)
    {
        var canonical = CanonicalizeJson(arguments);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(tool + "\0" + canonical)));
    }

    private static string CanonicalizeJson(JsonNode? node) => node switch
    {
        JsonObject obj => "{" + string.Join(",", obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => JsonSerializer.Serialize(pair.Key) + ":" + CanonicalizeJson(pair.Value))) + "}",
        JsonArray array => "[" + string.Join(",", array.Select(CanonicalizeJson)) + "]",
        _ => node?.ToJsonString() ?? "null"
    };

    internal static string CreateToolCallFingerprint(IEnumerable<NativeToolCallAccumulator> calls)
    {
        var signature = string.Join("\n", calls
            .OrderBy(call => call.Index)
            .Select(call => $"{call.Name ?? "unknown_tool"}\0{call.Arguments}"));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(signature)));
    }

    public static bool IsInteractiveChatAuthorization(AgentHarnessAuthorization authorization)
        => authorization.IsInteractiveChat
            && authorization.PipelineRole is null
            && authorization.SubtaskId is null;

    /// <summary>Repository synchronization is available to isolated interactive chats and pipeline Actor/Planner sessions.</summary>
    public static bool IsRepositorySyncAuthorized(AgentHarnessAuthorization authorization)
        => authorization.IsolatedWorkspace
            && (IsInteractiveChatAuthorization(authorization)
                || authorization.PipelineRole is "Actor" or "Planner");

    public static bool IsRunCommandAuthorized(AgentHarnessAuthorization authorization)
    {
        if (!authorization.CommandsEnabled)
            return false;

        // Command execution is never advertised outside an isolated worktree. Interactive
        // sessions are governed by workstation policy; only Actor pipeline sessions may execute.
        if (!authorization.IsolatedWorkspace)
            return false;
        if (IsInteractiveChatAuthorization(authorization))
            return true;
        return string.Equals(authorization.PipelineRole, "Actor", StringComparison.OrdinalIgnoreCase)
            && authorization.TaskId is not null
            && authorization.SubtaskId is not null;
    }

}
