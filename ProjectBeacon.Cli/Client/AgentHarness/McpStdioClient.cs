namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using static HarnessContextLimits;

/// <summary>
/// Minimal MCP stdio client for the existing <c>beacon mcp</c> server. The child receives a
/// short-lived token through its environment, never through argv. Its inherited environment is
/// reduced to OS/runtime variables plus the explicitly scoped Beacon credentials.
/// </summary>
internal sealed class McpStdioClient : IMcpToolClient
{
    private const string RequestedProtocolVersion = "2024-11-05";
    private readonly Process _process;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly Task _readerTask;
    private readonly Action<string>? _log;
    private Exception? _readerFailure;
    private int _nextId;
    private volatile bool _disposed;

    private McpStdioClient(Process process, Action<string>? log = null)
    {
        _process = process;
        _log = log;
        _readerTask = ReadResponsesAsync();
        _ = DrainStandardErrorAsync(process);
    }

    public JsonArray OpenAiTools { get; private set; } = [];

    public static async Task<McpStdioClient> StartAsync(
        AgentHarnessAuthorization authorization,
        CancellationToken ct,
        Action<string>? log = null)
    {
        if (authorization.ExpiresAt <= DateTime.UtcNow)
            throw new InvalidOperationException("The native harness authorization has expired.");
        if (string.IsNullOrWhiteSpace(authorization.WorkingDirectory)
            || !Directory.Exists(authorization.WorkingDirectory))
            throw new DirectoryNotFoundException("The selected project directory does not exist.");

        var startInfo = CreateStartInfo(authorization.WorkingDirectory, authorization);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("The local Beacon MCP process could not be started.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            process.Dispose();
            throw new InvalidOperationException(
                "Could not launch the local Beacon MCP server. Check that the installed beacon client executable is available.",
                ex);
        }

        var client = new McpStdioClient(process, log);
        try
        {
            await client.InitializeAsync(ct);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        var response = await RequestAsync("tools/call", new JsonObject
        {
            ["name"] = name,
            ["arguments"] = arguments.DeepClone()
        }, ct);

        var isError = response["isError"]?.GetValue<bool>() == true;
        var content = response["content"] as JsonArray;
        var output = new StringBuilder();
        if (content is not null)
        {
            foreach (var item in content)
            {
                if (item is null)
                    continue;
                var type = item["type"]?.GetValue<string>();
                if (type == "text" && item["text"]?.GetValue<string>() is { } text)
                {
                    if (output.Length > 0)
                        output.Append('\n');
                    output.Append(text);
                }
                else if (type is not null)
                {
                    if (output.Length > 0)
                        output.Append('\n');
                    output.Append(item.ToJsonString());
                }

                if (output.Length > MaxToolResultCharacters)
                {
                    output.Length = MaxToolResultCharacters;
                    output.Append("\n[tool result truncated by ProjectBeacon]");
                    break;
                }
            }
        }

        if (output.Length == 0 && response["structuredContent"] is { } structured)
            output.Append(structured.ToJsonString());

        return new McpToolResult(isError, output.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _process.StandardInput.Close(); } catch { }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
            try { await _process.WaitForExitAsync(CancellationToken.None); } catch { }
        }
        try { await _readerTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        _process.Dispose();
        _write.Dispose();
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        var init = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = RequestedProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "projectbeacon-native",
                ["version"] = "1"
            }
        }, ct);
        EnsureProtocolVersion(init);

        await WriteNotificationAsync("notifications/initialized", new JsonObject(), ct);
        var listed = await RequestAsync("tools/list", new JsonObject(), ct);
        if (listed["tools"] is not JsonArray tools)
            throw new InvalidDataException("The local MCP server did not return a tools list.");

        var converted = new JsonArray();
        foreach (var tool in tools)
        {
            if (tool is null || tool["name"]?.GetValue<string>() is not { Length: > 0 } name)
                continue;

            var fn = new JsonObject
            {
                ["name"] = name,
                ["description"] = tool["description"]?.GetValue<string>() ?? ""
            };
            fn["parameters"] = tool["inputSchema"]?.DeepClone() ?? new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject()
            };
            converted.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = fn
            });
        }
        OpenAiTools = converted;
    }

    /// <summary>
    /// Verifies that the server negotiated the exact protocol version this client speaks. A
    /// server answering with any other version is rejected with explicit diagnostics instead of
    /// being silently accepted as compatible.
    /// </summary>
    internal static void EnsureProtocolVersion(JsonObject init)
    {
        var negotiated = init["protocolVersion"]?.GetValue<string>();
        if (negotiated is not { Length: > 0 })
            throw new InvalidDataException("The local MCP server did not return a protocol version.");
        if (!string.Equals(negotiated, RequestedProtocolVersion, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"The local MCP server negotiated protocol version '{negotiated}', but this client only speaks '{RequestedProtocolVersion}'. Update the beacon client or the MCP server so the two versions match.");
    }

    private async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        ThrowIfUnavailable();
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
            throw new InvalidOperationException("Could not reserve an MCP request id.");

        try
        {
            await _write.WaitAsync(ct);
            try
            {
                ThrowIfUnavailable();
                var request = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = method,
                    ["params"] = parameters
                };
                await _process.StandardInput.WriteLineAsync(request.ToJsonString().AsMemory(), ct);
                await _process.StandardInput.FlushAsync(ct);
            }
            finally
            {
                _write.Release();
            }

            // One stdout reader correlates responses by JSON-RPC id. Requests can therefore
            // overlap without consuming one another's responses or blocking behind a tool call.
            return await completion.Task.WaitAsync(ct);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadResponsesAsync()
    {
        Exception? terminalError = null;
        try
        {
            while (true)
            {
                var line = await _process.StandardOutput.ReadLineAsync();
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                JsonObject? response;
                try
                {
                    response = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException("The local MCP server returned invalid JSON-RPC data.", ex);
                }

                if (response is not null
                    && response["id"] is null
                    && response["method"] is JsonValue methodValue
                    && methodValue.TryGetValue<string>(out var method)
                    && string.Equals(method, "notifications/tools/list_changed", StringComparison.Ordinal))
                {
                    // The session keeps the catalog it initialized with by design; log the fact
                    // so an operator can tell a stale catalog from a server that changed tools.
                    _log?.Invoke("The local MCP server reported notifications/tools/list_changed; this session keeps the tool catalog it initialized with. Changes apply from the next session.");
                }

                if (response is null
                    || response["id"] is not JsonValue idValue
                    || !idValue.TryGetValue<int>(out var id)
                    || !_pending.TryRemove(id, out var completion))
                    continue; // Ignore notifications and responses for cancelled requests.

                if (response["error"] is { } error)
                {
                    completion.TrySetException(
                        new InvalidDataException(McpJsonRpcErrorDiagnostics.Describe(error)));
                    continue;
                }

                if (response["result"] is JsonObject result)
                    completion.TrySetResult(result);
                else
                    completion.TrySetException(new InvalidDataException("The local MCP request returned no result."));
            }

            terminalError = new EndOfStreamException("The local MCP server closed its output stream.");
        }
        catch (Exception ex)
        {
            terminalError = ex;
        }
        finally
        {
            var failure = terminalError ?? new IOException("The local MCP response stream stopped.");
            _readerFailure = failure;
            foreach (var pending in _pending)
            {
                if (_pending.TryRemove(pending.Key, out var completion))
                    completion.TrySetException(failure);
            }
        }
    }

    private async Task WriteNotificationAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            ThrowIfUnavailable();
            var notification = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = parameters
            };
            await _process.StandardInput.WriteLineAsync(notification.ToJsonString().AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
        }
        finally
        {
            _write.Release();
        }
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process.HasExited)
            throw new InvalidOperationException("The local MCP server exited before finishing the request.");
        if (_readerTask.IsCompleted)
            throw new InvalidOperationException(
                "The local MCP response reader has stopped; restart the harness session.",
                _readerFailure);
    }

    internal static ProcessStartInfo CreateStartInfo(string workingDirectory, AgentHarnessAuthorization authorization)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            throw new InvalidOperationException("Could not determine the current beacon executable path.");

        var start = new ProcessStartInfo
        {
            FileName = processPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var executableName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(executableName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entryAssembly = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrWhiteSpace(entryAssembly) || !File.Exists(entryAssembly))
                throw new InvalidOperationException("Could not locate the Beacon CLI assembly for the MCP child process.");
            start.ArgumentList.Add(entryAssembly);
        }

        start.ArgumentList.Add("mcp");
        start.ArgumentList.Add("--root");
        start.ArgumentList.Add(Path.GetFullPath(workingDirectory));

        var inherited = ClientConfiguration.CaptureAllowedEnvironment(
            ClientConfiguration.McpSubprocessEnvironmentNames,
            Environment.GetEnvironmentVariable);
        start.Environment.Clear();
        foreach (var pair in inherited)
            start.Environment[pair.Key] = pair.Value;

        start.Environment["BEACON_API_URL"] = authorization.ApiBaseUrl;
        start.Environment["BEACON_API_TOKEN"] = authorization.ApiToken;
        start.Environment["BEACON_PROJECT_ID"] = authorization.ProjectId.ToString("D");
        start.Environment["BEACON_INTERACTIVE_CHAT"] = authorization.IsInteractiveChat ? "true" : "false";
        if (authorization.TaskId is { } taskId && taskId != Guid.Empty)
            start.Environment["BEACON_TASK_ID"] = taskId.ToString("D");
        if (authorization.SubtaskId is { } subtaskId && subtaskId != Guid.Empty)
            start.Environment["BEACON_SUBTASK_ID"] = subtaskId.ToString("D");
        if (!string.IsNullOrWhiteSpace(authorization.PipelineRole))
            start.Environment["BEACON_PIPELINE_ROLE"] = authorization.PipelineRole;
        return start;
    }

    private static async Task DrainStandardErrorAsync(Process process)
    {
        try
        {
            // Never forward child stderr to logs: provider/tool errors must not leak env values.
            while (await process.StandardError.ReadLineAsync() is not null) { }
        }
        catch { }
    }
}

internal interface IMcpToolClient : IAsyncDisposable
{
    JsonArray OpenAiTools { get; }
    Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct);
}

internal sealed record McpToolResult(bool IsError, string Text);


/// <summary>
/// Converts JSON-RPC error codes into safe diagnostics for the model. The remote message is
/// deliberately ignored because it may contain environment values, credentials, or request data.
/// </summary>
internal static class McpJsonRpcErrorDiagnostics
{
    internal static string Describe(JsonNode? error)
    {
        var code = error?["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var parsed)
            ? parsed
            : (int?)null;

        var (summary, action) = code switch
        {
            -32700 => (
                "The MCP server could not parse the JSON-RPC message.",
                "Check the request framing and retry."),
            -32600 => (
                "The MCP server rejected the JSON-RPC request envelope.",
                "Check the request method and JSON-RPC structure."),
            -32601 => (
                "The MCP method or tool is not supported by this server.",
                "Refresh the tool list and use an advertised method or tool."),
            -32602 => (
                "The MCP server rejected the tool arguments.",
                "Check required fields and argument types against the advertised schema."),
            -32603 => (
                "The MCP server encountered an internal error.",
                "Retry once; if it persists, inspect the local MCP server logs."),
            -32020 => (
                "MCP HTTP request metadata did not match the request body.",
                "Refresh the tool list and retry the request."),
            -32021 => (
                "The MCP request is missing a required client capability.",
                "Use a client that supports the server's required capability."),
            -32022 => (
                "The MCP protocol version is not supported by the server.",
                "Update the Beacon client or configure a compatible MCP server."),
            _ => (
                "The MCP server returned an unclassified JSON-RPC error.",
                "Inspect the local MCP server logs and check the tool configuration.")
        };

        var codeText = code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        return $"{summary} (JSON-RPC code {codeText}). {action} Raw server details were withheld to protect secrets.";
    }
}
