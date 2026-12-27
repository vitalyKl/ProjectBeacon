namespace ProjectBeacon.Cli.Mcp;

using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Application.CodeIndex;
using Application.Mcp;
using Domain.Common;
using ProjectBeacon.Cli.Client;
/// <summary>
/// Stdio MCP server. File tools stay inside --root. Every control-plane tool goes through the authenticated /v1 API; no direct database path is available.
/// </summary>
public static partial class McpStdioServer
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static Task<int> RunAsync(string root)
    {
        var env = McpEnvironment.Process;
        var resolved = BeaconApiClient.Resolve(env);
        Console.Error.WriteLine(ClientConfiguration.McpStartupDiagnostic(
            resolved.Misconfigured, configured: resolved.Client is not null));
        return RunAsync(root, Console.OpenStandardInput(), Console.OpenStandardOutput(), resolved.Client, env);
    }

    public static Task<int> RunAsync(string root, Stream input, Stream output)
    {
        return RunAsync(root, input, output, null, McpEnvironment.Empty);
    }

    internal static async Task<int> RunAsync(string root, Stream input, Stream output, BeaconApiClient? api, McpEnvironment env)
    {
        env.Set("BEACON_WORKSPACE_ROOT", Path.GetFullPath(root));
        const int maxConcurrentRequests = 32;
        using var requestSlots = new SemaphoreSlim(maxConcurrentRequests, maxConcurrentRequests);
        using var outputGate = new SemaphoreSlim(1, 1);
        using var reader = new StreamReader(
            input, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: false,
            bufferSize: 1024, leaveOpen: true);
        var pending = new List<Task>();

        while (true)
        {
            var message = await ReadMessageAsync(reader, output, outputGate);
            if (message is null)
                break;

            pending.RemoveAll(static task => task.IsCompleted);
            await requestSlots.WaitAsync();
            pending.Add(ProcessRequestAsync(message, root, output, api, env, outputGate, requestSlots));
        }

        await Task.WhenAll(pending);
        return 0;
    }

    private static async Task ProcessRequestAsync(
        JsonNode message,
        string root,
        Stream output,
        BeaconApiClient? api,
        McpEnvironment env,
        SemaphoreSlim outputGate,
        SemaphoreSlim requestSlots)
    {
        try
        {
            // Keep request-local workspace/index state so concurrent tools do not race over
            // mutable caches. MCP responses are correlated by id and can be written as soon
            // as each independent request completes.
            var response = await HandleAsync(
                message,
                new FileWorkspace(root),
                new CodeIndex(root),
                api,
                env);
            if (response is null)
                return;

            await outputGate.WaitAsync();
            try
            {
                await WriteMessageAsync(output, response);
            }
            finally
            {
                outputGate.Release();
            }
        }
        catch (Exception ex)
        {
            var id = message["id"]?.DeepClone();
            if (id is not null)
            {
                var error = Error(id, -32603, "Internal error: " + ex.Message);
                await outputGate.WaitAsync();
                try
                {
                    await WriteMessageAsync(output, error);
                }
                finally
                {
                    outputGate.Release();
                }
            }
        }
        finally
        {
            requestSlots.Release();
        }
    }

    private static async Task<JsonNode?> HandleAsync(JsonNode message, FileWorkspace workspace, CodeIndex index, BeaconApiClient? api, McpEnvironment env)
    {
        var method = message["method"]?.GetValue<string>();
        var id = message["id"];

        if (method is null)
            return id is null ? null : Error(id, -32600, "Invalid Request");

        if (method == "notifications/initialized" || method.StartsWith("notifications/", StringComparison.Ordinal))
            return null;

        if (id is null)
            return null;

        return method switch
        {
            "initialize" => Result(id, new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "beacon", ["version"] = AssemblyVersion() }
            }),
            "tools/list" => await ListToolsAsync(id, api, env),
            "tools/call" => await CallToolAsync(id, message["params"], workspace, index, api, env),
            "ping" => Result(id, new JsonObject()),
            _ => Error(id, -32601, $"Unknown method: {method}")
        };
    }

    internal static JsonArray Tools()
    {
        var tools = new JsonArray();
        foreach (var tool in LocalTools())
            tools.Add(tool);
        foreach (var tool in SessionTools())
            tools.Add(tool);
        foreach (var tool in McpApiTools.Definitions())
            tools.Add(tool);
        return tools;
    }


    private static async Task<JsonObject> CallToolAsync(JsonNode id, JsonNode? args, FileWorkspace workspace, CodeIndex index, BeaconApiClient? api, McpEnvironment env)
    {
        string? name;
        JsonObject? arguments;
        try
        {
            name = args?["name"]?.GetValue<string>();
            arguments = args?["arguments"] as JsonObject;
            if (arguments is null && args?["arguments"] is JsonValue raw && raw.GetValueKind() == JsonValueKind.String)
                arguments = JsonNode.Parse(raw.GetValue<string>() ?? "{}") as JsonObject;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException)
        {
            return ToolError(id, ex.Message);
        }

        if (string.IsNullOrEmpty(name))
            return ToolError(id, "malformed path");

        BindActorSubtaskId(name, arguments, env);
        var denied = await EnforceSubtaskScopeAsync(name, arguments, api, env);
        if (denied is not null)
            return ToolError(id, denied);

        try
        {
            if (IsControlPlaneTool(name) && RequireApi(id, api, env) is { } apiError)
                return apiError;

            if (name is McpToolNames.WriteFile or McpToolNames.ApplyPatch)
            {
                var protectedPathError = await RejectVersionSourceMutationAsync(name, arguments, api, env);
                if (protectedPathError is not null)
                    return ToolError(id, protectedPathError);
            }

            return name switch
            {
                McpToolNames.ReadFile => TextResult(id,
                    workspace.ReadFilePage(
                        Arg(arguments, "path"),
                        OptInt(arguments, "offset") ?? 0,
                        OptInt(arguments, "limit") ?? FileWorkspace.DefaultReadPageSize),
                    page => FormatFileReadPage(Arg(arguments, "path"), page)),
                McpToolNames.WriteFile => BoolResult(id, workspace.WriteFile(Arg(arguments, "path"), Arg(arguments, "content"))),
                McpToolNames.ApplyPatch => BoolResult(id, workspace.ApplyPatch(
                    Arg(arguments, "path"),
                    Arg(arguments, "oldText"),
                    Arg(arguments, "newText"))),
                McpToolNames.GetTree => TextResult(id, index.GetTree(
                    OptArg(arguments, "path"),
                    OptInt(arguments, "maxEntries") ?? CodeIndex.DefaultMaxEntries), FormatTree),
                McpToolNames.SearchCode => TextResult(id, index.Search(
                    Arg(arguments, "query"),
                    SplitPrefixes(OptArg(arguments, "path")),
                    OptInt(arguments, "maxMatches") ?? CodeIndex.DefaultMaxMatches), FormatSearch),
                McpToolNames.GetChangedScope => TextResult(id, index.GetChangedScope(
                    SplitPrefixes(OptArg(arguments, "path")),
                    OptInt(arguments, "maxFiles") ?? CodeIndex.DefaultMaxFiles), FormatFileList),
                McpToolNames.GetSignatures => TextResult(id, index.GetSignatures(
                    OptArg(arguments, "path") is { Length: > 0 } p ? SplitPrefixes(p) : null,
                    OptInt(arguments, "maxFiles") ?? CodeIndex.DefaultMaxFiles), FormatSignatures),
                McpToolNames.GetCallers => TextResult(id, index.GetCallers(
                    Arg(arguments, "path"),
                    Arg(arguments, "symbolName"),
                    OptInt(arguments, "line") ?? 1), FormatCallers),
                McpToolNames.HashFile => TextResult(id, workspace.HashFile(Arg(arguments, "path")), hash => hash),
                McpToolNames.HashText => Result(id, Content(HashText(Arg(arguments, "content")))),
                McpToolNames.HashRange => TextResult(id, index.HashRange(
                    Arg(arguments, "path"),
                    OptInt(arguments, "startLine") ?? 0,
                    OptInt(arguments, "endLine") ?? 0), h => h),
                McpToolNames.ModelBind => await ModelBindAsync(id, arguments, api, env),
                McpToolNames.ModelStatus => await ModelStatusAsync(id, api, env),
                McpToolNames.TaskCreateSubtask => await TaskCreateSubtaskAsync(id, arguments, api, env),
                McpToolNames.SubtaskReportResult => await SubtaskReportResultAsync(id, arguments, api, env),
                McpToolNames.TaskReviewVerdict => await TaskReviewVerdictAsync(id, arguments, api, env),
                McpToolNames.TaskPipelineStatus => await TaskPipelineStatusAsync(id, api, env),
                McpToolNames.ContextCompile => api is not null ? await ContextCompileAsync(id, arguments, workspace, index, api, env) : await ApiTextAsync(id, await McpApiTools.CallAsync(name, arguments, api, env)),
                _ when McpApiTools.IsApiTool(name) => await ApiTextAsync(id, await McpApiTools.CallAsync(name, arguments, api, env)),
                _ => ToolError(id, $"Unknown tool: {name}")
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException)
        {
            return ToolError(id, ex.Message);
        }
    }

    private static async Task<string?> RejectVersionSourceMutationAsync(
        string tool, JsonObject? arguments, BeaconApiClient? api, McpEnvironment env)
    {
        var path = arguments?["path"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(path))
            return "A workspace-relative path is required.";

        var root = env.Get("BEACON_WORKSPACE_ROOT");
        if (string.IsNullOrWhiteSpace(root))
            return "Workspace root is unavailable; refusing to modify a file until version-file protection is verified.";

        try
        {
            var fullRoot = Path.GetFullPath(root);
            var fullPath = Path.GetFullPath(path, fullRoot);
            var relativePath = Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');
            if (relativePath == ".." || relativePath.StartsWith("../", StringComparison.Ordinal)
                || Path.IsPathRooted(relativePath))
                return null; // FileWorkspace will report the workspace boundary violation.

            // The Beacon release manifest is an immutable server projection. Even an
            // ordinary project with no enabled Release Management policy cannot edit it.
            if (string.Equals(relativePath, ".beacon/release.json", StringComparison.OrdinalIgnoreCase))
                return "'.beacon/release.json' is a Beacon-managed release manifest. Ordinary agent sessions cannot create or modify it; use the authorized ReleasePrepare operation.";

            if (!Guid.TryParse(env.Get("BEACON_PROJECT_ID"), out var projectId)
                || projectId == Guid.Empty)
                return null; // No Beacon project scope: there is no project policy to consult.

            if (api is null)
                return $"Version-file protection could not be verified because the Beacon API is unavailable. Refusing {tool}.";

            var response = await api.SendAsync(
                HttpMethod.Get, $"v1/projects/{projectId:D}/version-policy", null, CancellationToken.None);
            if (!response.Ok)
                return $"Version-file protection could not be verified (HTTP {response.Status}). Refusing {tool}.";

            var policy = JsonNode.Parse(response.Body) as JsonObject
                ?? throw new JsonException("Version policy is not an object.");
            var sources = policy["sources"] as JsonArray ?? [];
            foreach (var source in sources)
            {
                if (source?["path"]?.GetValue<string>() is not { } sourcePath)
                    return "Version policy contains an invalid source entry; refusing file modification.";
                var normalizedSource = sourcePath.Replace('\\', '/');
                if (string.Equals(relativePath, normalizedSource, StringComparison.OrdinalIgnoreCase))
                    return $"'{relativePath}' is configured as a protected version source. Ordinary agent sessions cannot modify official version files; use the authorized ReleasePrepare operation.";
            }
            return null;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException
            or InvalidOperationException or NotSupportedException or PathTooLongException)
        {
            return "Version-file protection could not be evaluated safely: " + exception.Message;
        }
    }

    private static void BindActorSubtaskId(string tool, JsonObject? arguments, McpEnvironment env)
    {
        if (arguments is null
            || !IsActorTerminalTool(tool)
            || !string.Equals(env.Get("BEACON_PIPELINE_ROLE"), "Actor", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(env.Get("BEACON_SUBTASK_ID"), out var subtaskId)
            || subtaskId == Guid.Empty)
            return;

        var supplied = arguments["subtaskId"];
        var omitted = supplied is null
            || (supplied is JsonValue value
                && value.TryGetValue<string>(out var text)
                && string.IsNullOrWhiteSpace(text));
        if (omitted)
            arguments["subtaskId"] = subtaskId.ToString("D");
    }

    private static bool IsControlPlaneTool(string name) =>
        McpToolCatalog.IsControlPlaneTool(name);

    private static async Task<string?> EnforceSubtaskScopeAsync(string tool, JsonObject? arguments, BeaconApiClient? api, McpEnvironment env)
    {
        var roleError = ValidatePipelineRoleTool(tool, env);
        if (roleError is not null)
            return roleError;

        var role = env.Get("BEACON_PIPELINE_ROLE");
        var hasBoundChatTask = Guid.TryParse(env.Get("BEACON_TASK_ID"), out var boundChatTaskId)
            && boundChatTaskId != Guid.Empty;
        var isTaskBoundChat = string.IsNullOrWhiteSpace(role)
            && string.Equals(env.Get("BEACON_INTERACTIVE_CHAT"), "true", StringComparison.OrdinalIgnoreCase)
            && hasBoundChatTask;
        if (isTaskBoundChat
            && (api is null
                || !TryParseScope(env, out _, out var resolvedTaskId, out _)
                || resolvedTaskId != boundChatTaskId))
            return "task-bound chat subtask scope could not be loaded.";

        // A task-bound human chat is not assigned to a subtask. The active grants are
        // resolved from the task state, and a model-supplied subtaskId must never choose
        // a different grant set (including an otherwise unrestricted sibling subtask).
        if (isTaskBoundChat && arguments?.ContainsKey("subtaskId") == true)
            return "Task-bound chat cannot select an explicit subtask scope.";

        if (string.Equals(role, "Planner", StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, "Review", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(role, "Eval", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase))
        {
            if (api is null
                || !TryParseScope(env, out _, out var actorTaskId, out _)
                || actorTaskId is null)
                return "pipeline scope could not be loaded.";

            if (IsActorTerminalTool(tool))
            {
                if (!Guid.TryParse(env.Get("BEACON_SUBTASK_ID"), out var ownedSubtaskId)
                    || ownedSubtaskId == Guid.Empty)
                    return "Actor pipeline sessions require an explicit subtask scope.";
                if (!Guid.TryParse(OptArg(arguments, "subtaskId"), out var requestedSubtaskId)
                    || requestedSubtaskId != ownedSubtaskId)
                    return "Actor lifecycle tools can only report the current subtask.";
            }
            else if (McpApiTools.IsApiTool(tool) && !ActorWorkspaceTools.Contains(tool, StringComparer.OrdinalIgnoreCase))
            {
                return $"Tool '{tool}' is not allowed for the Actor pipeline role.";
            }
        }

        if (api is null || !TryParseScope(env, out _, out var taskId, out _) || taskId is null)
            return null;

        var (ok, _, body) = await api.GetPipelineForAuthorizationAsync(taskId.Value);
        if (!ok || (isTaskBoundChat && !SubtaskScopeGuard.HasValidPipelineScope(body)))
            return "pipeline scope could not be loaded.";

        Guid? explicitId = null;
        var fromEnv = env.Get("BEACON_SUBTASK_ID");
        if (isTaskBoundChat)
        {
            // Human chat resolves only the unambiguous active-task grant set.
            explicitId = null;
        }
        else if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase))
        {
            // Never let a tool argument pick the Actor's security scope. It must come
            // from the immutable authorization created for this pipeline command.
            if (!Guid.TryParse(fromEnv, out var actorSubtaskId) || actorSubtaskId == Guid.Empty)
                return "Actor pipeline sessions require an explicit subtask scope.";
            explicitId = actorSubtaskId;
        }
        else if (Guid.TryParse(fromEnv, out var envId))
        {
            explicitId = envId;
        }
        else if (Guid.TryParse(OptArg(arguments, "subtaskId"), out var argId))
        {
            explicitId = argId;
        }

        var paths = SubtaskScopeGuard.UsesPath(tool) ? SplitPrefixes(OptArg(arguments, "path")) : null;
        var allowlists = SubtaskScopeGuard.ParsePipeline(body);
        if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase))
        {
            if (explicitId is not { } actorSubtaskId)
                return "Actor pipeline sessions require an explicit subtask scope.";

            var actorSubtask = allowlists.FirstOrDefault(s => s.Id == actorSubtaskId);
            if (actorSubtask.Id == Guid.Empty)
                return "subtask not found";
            if (!string.Equals(actorSubtask.Status, "InProgress", StringComparison.OrdinalIgnoreCase))
                return "Actor subtask is no longer active.";
        }

        // tools/list always advertises ActorReadOnlyAlwaysTools to an Actor; call-time
        // enforcement must match that advertisement instead of rejecting via the grant.
        var rejected = SubtaskScopeGuard.Reject(
            tool,
            paths,
            allowlists,
            explicitId,
            string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase)
                ? PipelineToolPolicy.ActorReadOnlyAlwaysTools
                : null);
        if (rejected is not null)
            return rejected;

        // Pipeline Actors may only call explicitly granted tools. This check applies
        // to local workspace and API-backed tools alike; hiding a tool from tools/list
        // is not an authorization boundary because clients can call names directly.
        if (string.Equals(role, "Actor", StringComparison.OrdinalIgnoreCase)
            && !IsActorTerminalTool(tool))
            return RejectActorToolGrant(tool, allowlists, explicitId);

        return null;
    }

    private static JsonObject Content(string text) => new()
    {
        ["content"] = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = text }
        }
    };

    private static JsonObject ToolError(JsonNode id, string message) =>
        Result(id, new JsonObject
        {
            ["isError"] = true,
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = message }
            }
        });


    private static JsonObject Tool(string name, string description, JsonObject schema) => McpSchema.Tool(name, description, schema);

    private static JsonObject Props(params (string Name, string Type, bool Required)[] fields) => McpSchema.Props(fields);

    private static JsonObject Result(JsonNode id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id.DeepClone(),
        ["result"] = result
    };

    private static JsonObject Error(JsonNode id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static async Task<JsonNode?> ReadMessageAsync(
        StreamReader reader, Stream output, SemaphoreSlim outputGate)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line is null)
                return null;
            if (line.Length == 0)
                continue;

            JsonNode? message;
            try
            {
                message = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                await WriteReadErrorAsync(output, outputGate, -32700, "Parse error");
                continue;
            }

            if (message is not JsonObject)
            {
                await WriteReadErrorAsync(output, outputGate, -32600, "Invalid Request");
                continue;
            }

            return message;
        }
    }

    private static async Task WriteReadErrorAsync(
        Stream output, SemaphoreSlim outputGate, int code, string message)
    {
        var error = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = null,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        await outputGate.WaitAsync();
        try
        {
            await WriteMessageAsync(output, error);
        }
        finally
        {
            outputGate.Release();
        }
    }

    private static async Task WriteMessageAsync(Stream stream, JsonNode message)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString(Json) + "\n");
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static string AssemblyVersion() =>
        typeof(McpStdioServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(McpStdioServer).Assembly.GetName().Version?.ToString()
        ?? "0";
}