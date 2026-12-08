namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// A single MAF-visible function that delegates a batch of real project tools to Beacon's
/// existing policy, ordering, caching, approval and transcript pipeline.
/// MAF never receives direct filesystem, process, Git or MCP executors.
/// </summary>
internal sealed class MafBeaconToolBatchFunction : AIFunction
{
    private const int MaxCallsPerBatch = 32;
    private const int MaxModelResultCharacters = 64 * 1024;

    private readonly NativeAgentToolCoordinator _toolCoordinator;
    private readonly NativeAgentSessionState _session;
    private readonly int _turnNumber;
    private readonly string _messageId;
    private readonly string _agentMode;
    private readonly AgentPromptControls? _controls;
    private readonly IMcpToolClient? _mcpClient;
    private readonly NativeAgentToolCatalogResult _toolCatalog;
    private readonly IModelTaskLease _taskLease;
    private readonly NativeAgentToolLoopState _loopState = new();
    private readonly HashSet<string> _allowedNames;
    private readonly HashSet<string> _reportedToolPartIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _invocationGate = new(1, 1);
    private readonly JsonElement _schema;
    private bool _terminal;

    public MafBeaconToolBatchFunction(
        NativeAgentToolCoordinator toolCoordinator,
        NativeAgentSessionState session,
        int turnNumber,
        string messageId,
        string agentMode,
        AgentPromptControls? controls,
        IMcpToolClient? mcpClient,
        NativeAgentToolCatalogResult toolCatalog,
        IModelTaskLease taskLease)
    {
        _toolCoordinator = toolCoordinator;
        _session = session;
        _turnNumber = turnNumber;
        _messageId = messageId;
        _agentMode = agentMode;
        _controls = controls;
        _mcpClient = mcpClient;
        _toolCatalog = toolCatalog;
        _taskLease = taskLease;

        _allowedNames = toolCatalog.Tools
            .Select(tool => tool?["function"]?["name"]?.GetValue<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.Ordinal);

        _schema = BuildSchema(toolCatalog.Tools);
    }

    public override string Name => "beacon_execute_tool_batch";

    public override string Description =>
        "Execute an ordered batch of ProjectBeacon tools. Each item names one available Beacon tool " +
        "and supplies its arguments. The batch is checked and executed by Beacon for the current " +
        "project, task, pipeline role, isolated worktree, command policy and MCP grants. " +
        "Use this for all project operations; do not invent tool names.";

    public override JsonElement JsonSchema => _schema;

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        await _invocationGate.WaitAsync(cancellationToken);
        try
        {
            return await InvokeBatchAsync(arguments, cancellationToken);
        }
        finally
        {
            _invocationGate.Release();
        }
    }

    private async ValueTask<object?> InvokeBatchAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_terminal)
        {
            return "A terminal ProjectBeacon pipeline action has already completed. Do not issue more tool calls.";
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
        }
        catch (JsonException)
        {
            return "Tool error: the batch arguments were not valid JSON.";
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("calls", out var calls)
                || calls.ValueKind != JsonValueKind.Array
                || calls.GetArrayLength() is < 1 or > MaxCallsPerBatch)
            {
                return $"Tool error: calls must contain between 1 and {MaxCallsPerBatch} entries.";
            }

            var parsedCalls = new List<NativeToolCallAccumulator>(calls.GetArrayLength());
            var index = 0;
            foreach (var item in calls.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("name", out var nameElement)
                    || nameElement.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("arguments", out var argumentElement)
                    || argumentElement.ValueKind != JsonValueKind.Object)
                {
                    return "Tool error: each call must contain a tool name and an object-valued arguments field.";
                }

                var name = nameElement.GetString();
                if (string.IsNullOrWhiteSpace(name) || !_allowedNames.Contains(name))
                    return $"Tool error: '{name}' is not in this session's advertised Beacon tool catalog.";

                var accumulator = new NativeToolCallAccumulator(index);
                accumulator.Append(
                    "maf-" + _turnNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + "-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + "-" + Guid.NewGuid().ToString("N"),
                    name,
                    argumentElement.GetRawText());
                parsedCalls.Add(accumulator);
                index++;
            }

            var duplicateMutation = parsedCalls
                .GroupBy(call => (call.Name, Arguments: call.Arguments.ToString()))
                .FirstOrDefault(group => group.Count() > 1
                    && !NativeAgentToolPolicy.IsCacheableTool(group.First().Name));
            if (duplicateMutation is not null)
                return $"Tool error: the batch contains duplicate mutating calls to '{duplicateMutation.Key.Name}'. Submit each state-changing operation once.";

            var step = new NativeAgentModelStepResult(
                string.Empty,
                parsedCalls,
                "tool_calls",
                Stopwatch.GetTimestamp(),
                EmittedContent: true);

            var result = await _toolCoordinator.ExecuteBatchAsync(
                _session,
                _turnNumber,
                _messageId,
                step,
                _agentMode,
                _controls,
                _mcpClient,
                _toolCatalog,
                _taskLease,
                _loopState,
                cancellationToken);

            _terminal |= result.IsTerminal;

            AgentMessagePart[] toolParts;
            lock (_session.Sync)
            {
                toolParts = _session.Parts
                    .Where(part => part.Kind == "tool"
                        && part.ExternalId is not null
                        && part.ExternalId.StartsWith(_messageId + ":tool:", StringComparison.Ordinal)
                        && _reportedToolPartIds.Add(part.ExternalId))
                    .ToArray();
            }

            var executed = toolParts.Select(part => new
            {
                tool = part.Tool,
                arguments = part.ToolInput,
                result = part.ToolResult,
                error = string.Equals(part.ToolStatus, "error", StringComparison.Ordinal),
                durationMs = part.DurationMs
            }).ToArray();

            var output = JsonSerializer.Serialize(new
            {
                terminal = _terminal,
                coordinatorError = result.Error,
                calls = executed
            });

            if (output.Length > MaxModelResultCharacters)
                output = output[..MaxModelResultCharacters] + "\n[Beacon tool batch result truncated for the model.]";

            return output;
        }
    }

    private static JsonElement BuildSchema(JsonArray tools)
    {
        var names = tools
            .Select(tool => tool?["function"]?["name"]?.GetValue<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .Select(name => JsonValue.Create(name))
            .ToArray();

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["calls"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["maxItems"] = MaxCallsPerBatch,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["name"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray(names)
                            },
                            ["arguments"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["additionalProperties"] = true
                            }
                        },
                        ["required"] = new JsonArray
                        {
                            JsonValue.Create("name"),
                            JsonValue.Create("arguments")
                        },
                        ["additionalProperties"] = false
                    }
                }
            },
            ["required"] = new JsonArray { JsonValue.Create("calls") },
            ["additionalProperties"] = false
        };

        using var document = JsonDocument.Parse(schema.ToJsonString());
        return document.RootElement.Clone();
    }
}
