namespace ProjectBeacon.Cli.Mcp;

using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Common;
/// <summary>
/// Enforces a subtask allowlist on MCP tools. An empty tool list does not restrict tools. An empty path list does not restrict paths. Several limited in-progress subtasks require an explicit subtask id.
/// </summary>
public static class SubtaskScopeGuard
{
    /// <summary>
    /// One subtask's id, status, allowed MCP tools, and allowed path prefixes.
    /// </summary>
    public readonly record struct Allowlist(Guid Id, string Status, IReadOnlyList<string> Tools, IReadOnlyList<string> Paths);

    private static readonly HashSet<string> PathTools = new(StringComparer.OrdinalIgnoreCase)
    {
        McpToolNames.ReadFile, McpToolNames.WriteFile, McpToolNames.ApplyPatch, McpToolNames.GetTree,
        McpToolNames.SearchCode, McpToolNames.GetChangedScope, McpToolNames.GetSignatures,
        McpToolNames.GetCallers, McpToolNames.HashRange, McpToolNames.HashFile,
        McpToolNames.TaskAttachFile, McpToolNames.ContextCompile, McpToolNames.ExportAgentsMd,
        McpToolNames.VersionCheck
    };

    public static bool UsesPath(string tool) => PathTools.Contains(tool);

    /// <summary>
    /// Verifies the complete task subtask-scope payload before a task-bound chat relies on it.
    /// ParsePipeline intentionally tolerates malformed rows for legacy generic clients; a
    /// task-bound chat must not turn a malformed grant/path list into an unrestricted scope.
    /// </summary>
    public static bool HasValidPipelineScope(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("subtasks", out var subtasks)
                || subtasks.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var item in subtasks.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("id", out var id)
                    || id.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(id.GetString(), out var parsedId)
                    || parsedId == Guid.Empty
                    || !item.TryGetProperty("status", out var status)
                    || status.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(status.GetString())
                    || !IsStringArray(item, "allowedMcpTools")
                    || !IsStringArray(item, "allowedPaths"))
                    return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsStringArray(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
            return false;
        return value.EnumerateArray().All(item =>
            item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()));
    }

    public static IReadOnlyList<Allowlist> ParsePipeline(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("subtasks", out var subtasks) || subtasks.ValueKind != JsonValueKind.Array)
                return [];

            var lists = new List<Allowlist>();
            foreach (var item in subtasks.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idElement) || !Guid.TryParse(idElement.GetString(), out var id))
                    continue;
                var status = item.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String
                    ? statusElement.GetString() ?? ""
                    : "";
                lists.Add(new Allowlist(id, status, ReadStrings(item, "allowedMcpTools"), ReadStrings(item, "allowedPaths")));
            }
            return lists;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static JsonArray FilterTools(JsonArray tools, IReadOnlyList<Allowlist> subtasks, Guid? explicitSubtaskId)
    {
        var active = Resolve(subtasks, explicitSubtaskId, out var error);
        if (error is not null)
            return [];

        var filtered = new JsonArray();
        foreach (var tool in tools)
        {
            if (tool is null)
                continue;
            var name = tool["name"]?.GetValue<string>();
            // version_check reads every configured version source itself and has no path
            // argument that can be constrained by the model. Hide it whenever this subtask
            // has path limits; direct calls are rejected by Reject/UsesPath below as well.
            if (active is { Paths.Count: > 0 }
                && string.Equals(name, McpToolNames.VersionCheck, StringComparison.OrdinalIgnoreCase))
                continue;
            if (active is null || active.Value.Tools.Count == 0
                || (name is not null && ToolAllowed(active.Value.Tools, name)))
                filtered.Add(tool.DeepClone());
        }
        return filtered;
    }

    public static string? Reject(
        string tool,
        IReadOnlyList<string>? requestedPaths,
        IReadOnlyList<Allowlist> subtasks,
        Guid? explicitSubtaskId,
        IReadOnlyList<string>? alwaysAllowedTools = null)
    {
        var active = Resolve(subtasks, explicitSubtaskId, out var error);
        if (error is not null)
            return error;
        if (active is null)
            return null;

        if (active.Value.Tools.Count > 0 && !ToolAllowed(active.Value.Tools, tool)
            && (alwaysAllowedTools is null
                || !alwaysAllowedTools.Contains(tool, StringComparer.OrdinalIgnoreCase)))
            return $"tool '{tool}' is not allowed for this subtask";

        if (active.Value.Paths.Count == 0 || !UsesPath(tool))
            return null;

        if (requestedPaths is null || requestedPaths.Count == 0)
            return "path is outside the subtask allowlist";

        foreach (var path in requestedPaths)
        {
            if (!PathAllowed(active.Value.Paths, path))
                return $"path '{path}' is outside the subtask allowlist";
        }
        return null;
    }

    private static Allowlist? Resolve(IReadOnlyList<Allowlist> subtasks, Guid? explicitSubtaskId, out string? error)
    {
        error = null;
        if (explicitSubtaskId is Guid id)
        {
            var named = subtasks.FirstOrDefault(s => s.Id == id);
            if (named.Id == Guid.Empty)
            {
                error = "subtask not found";
                return null;
            }
            return named.Tools.Count == 0 && named.Paths.Count == 0 ? null : named;
        }

        var restricted = subtasks.Where(InProgress).Where(s => s.Tools.Count > 0 || s.Paths.Count > 0).ToList();
        if (restricted.Count == 1)
            return restricted[0];
        if (restricted.Count > 1)
        {
            error = "multiple in-progress subtasks have tool or path limits; pass subtaskId";
            return null;
        }
        return null;
    }

    private static bool InProgress(Allowlist subtask)
        => string.Equals(subtask.Status, "InProgress", StringComparison.OrdinalIgnoreCase);

    private static bool ToolAllowed(IReadOnlyList<string> tools, string tool)
    {
        if (PipelineToolPolicy.LegacyWorkspaceGrantCovers(tools, tool))
            return true;
        var aliases = McpToolCatalog.TryGet(tool, out var descriptor)
            ? descriptor!.Aliases
            : [$"beacon_{tool}"];
        return tools.Any(entry =>
            string.Equals(entry, tool, StringComparison.OrdinalIgnoreCase)
            || aliases.Any(alias => string.Equals(entry, alias, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool PathAllowed(IReadOnlyList<string> prefixes, string path)
    {
        var normalized = path.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Contains("..", StringComparison.Ordinal))
            return false;
        return prefixes.Any(prefix =>
        {
            var root = prefix.Replace('\\', '/').Trim().Trim('/');
            return normalized.Equals(root, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
        });
    }

    private static IReadOnlyList<string> ReadStrings(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        return value.EnumerateArray()
            .Where(entry => entry.ValueKind == JsonValueKind.String)
            .Select(entry => entry.GetString() ?? "")
            .Where(entry => entry.Length > 0)
            .ToList();
    }
}
