namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Adapts Beacon's existing provider abstraction to Microsoft.Extensions.AI.
/// Provider selection, credentials, local-model swapping, request scheduling and SSE parsing
/// remain owned by Beacon.
/// </summary>
internal sealed record MafChatClientMetrics(
    int ProviderRequestCount,
    double? FirstOutputLatencyMilliseconds,
    IReadOnlyList<double> ProviderRequestDurationsMilliseconds);

internal sealed class MafChatClient(NativeAgentProviderSession providerSession) : IChatClient
{
    internal const int MaxBufferedUpdates = 64;

    private readonly NativeAgentProviderSession _providerSession = providerSession;
    private readonly object _usageLock = new();
    private readonly UsageDetails _usage = new();
    private readonly object _metricsLock = new();
    private readonly List<double> _providerRequestDurationsMilliseconds = [];
    private int _providerRequestCount;
    private long _firstProviderRequestStartedAt;
    private long _firstOutputTimestamp;

    internal long FirstOutputTimestamp => Interlocked.Read(ref _firstOutputTimestamp);

    internal MafChatClientMetrics ReadMetrics()
    {
        lock (_metricsLock)
        {
            var firstOutputTimestamp = Interlocked.Read(ref _firstOutputTimestamp);
            var firstOutputLatency = _firstProviderRequestStartedAt > 0 && firstOutputTimestamp > 0
                ? Stopwatch.GetElapsedTime(_firstProviderRequestStartedAt, firstOutputTimestamp).TotalMilliseconds
                : (double?)null;
            return new MafChatClientMetrics(
                _providerRequestCount,
                firstOutputLatency,
                _providerRequestDurationsMilliseconds.ToArray());
        }
    }

    private void MarkFirstOutput()
        => Interlocked.CompareExchange(ref _firstOutputTimestamp, Stopwatch.GetTimestamp(), 0);

    public UsageDetails ReadUsage()
    {
        lock (_usageLock)
        {
            return new UsageDetails
            {
                InputTokenCount = _usage.InputTokenCount,
                OutputTokenCount = _usage.OutputTokenCount,
                TotalTokenCount = _usage.TotalTokenCount,
                ReasoningTokenCount = _usage.ReasoningTokenCount,
                CachedInputTokenCount = _usage.CachedInputTokenCount
            };
        }
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var contents = new List<AIContent>();
        var usage = new UsageDetails();
        ChatFinishReason? finishReason = null;

        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken)
            .ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
            {
                if (content is UsageContent usageContent)
                    usage.Add(usageContent.Details);
                else
                    contents.Add(content);
            }

            if (update.FinishReason is { } reason)
                finishReason = reason;
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            FinishReason = finishReason,
            ModelId = _providerSession.Model,
            Usage = usage
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(messages, options);
        // Transcript persistence and Harness orchestration can be slower than provider token
        // delivery. Keep a bounded queue so a fast local model cannot accumulate an unbounded
        // number of pending text/reasoning updates in memory.
        var channel = Channel.CreateBounded<ChatResponseUpdate>(
            new BoundedChannelOptions(MaxBufferedUpdates)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true
            });
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var requestTask = _providerSession.RunModelRequestAsync(async () =>
        {
            var requestStartedAt = Stopwatch.GetTimestamp();
            lock (_metricsLock)
            {
                _providerRequestCount++;
                if (_firstProviderRequestStartedAt == 0)
                    _firstProviderRequestStartedAt = requestStartedAt;
            }

            try
            {
                var provider = _providerSession.CreateProvider();
                var toolCalls = new SortedDictionary<int, NativeToolCallAccumulator>();
                string? finishReason = null;
                var streamCompleted = false;

                await foreach (var item in provider.StreamAsync(request, requestCts.Token)
                    .WithCancellation(requestCts.Token).ConfigureAwait(false))
                {
                    requestCts.Token.ThrowIfCancellationRequested();

                    switch (item.Kind)
                    {
                        case ChatProviderEventKind.TextDelta when !string.IsNullOrEmpty(item.Text):
                            MarkFirstOutput();
                            await channel.Writer.WriteAsync(
                                new ChatResponseUpdate(ChatRole.Assistant, item.Text),
                                requestCts.Token);
                            break;

                        case ChatProviderEventKind.ReasoningDelta when !string.IsNullOrEmpty(item.Text):
                            MarkFirstOutput();
                            await channel.Writer.WriteAsync(
                                new ChatResponseUpdate(
                                    ChatRole.Assistant,
                                    new List<AIContent> { new TextReasoningContent(item.Text) }),
                                requestCts.Token);
                            break;

                        case ChatProviderEventKind.ToolCallDelta:
                            {
                                MarkFirstOutput();
                                var index = item.ToolIndex ?? 0;
                                if (!toolCalls.TryGetValue(index, out var accumulator))
                                {
                                    accumulator = new NativeToolCallAccumulator(index);
                                    toolCalls.Add(index, accumulator);
                                }

                                accumulator.Append(item.ToolCallId, item.ToolName, item.ToolArguments);
                                break;
                            }

                        case ChatProviderEventKind.Usage:
                            {
                                var details = new UsageDetails
                                {
                                    InputTokenCount = item.PromptTokens,
                                    OutputTokenCount = item.CompletionTokens,
                                    TotalTokenCount = item.PromptTokens is { } input
                                        && item.CompletionTokens is { } output
                                            ? input + output
                                            : null
                                };
                                lock (_usageLock)
                                    _usage.Add(details);

                                await channel.Writer.WriteAsync(
                                    new ChatResponseUpdate(
                                        ChatRole.Assistant,
                                        new List<AIContent> { new UsageContent(details) }),
                                    requestCts.Token);
                                break;
                            }

                        case ChatProviderEventKind.Finished:
                            if (string.Equals(item.FinishReason, "done", StringComparison.OrdinalIgnoreCase))
                                streamCompleted = true;
                            else if (!string.IsNullOrWhiteSpace(item.FinishReason))
                                finishReason = item.FinishReason;
                            break;
                    }
                }

                // Do not hand incomplete text or tool-call state to MAF. Built-in providers
                // enforce their own wire terminators; this adapter guard keeps the IChatProvider
                // contract fail-closed for alternate and test providers as well.
                if (!streamCompleted)
                    throw new InvalidDataException("Chat provider stream ended before its completion marker.");

                if (toolCalls.Count > 0)
                {
                    var functionCalls = new List<AIContent>();
                    foreach (var call in toolCalls.Values)
                    {
                        if (!call.TryReadArguments(out var parsedArguments)
                            || string.IsNullOrWhiteSpace(call.Id)
                            || string.IsNullOrWhiteSpace(call.Name))
                        {
                            throw new InvalidDataException(
                                "The model returned an incomplete or malformed tool call.");
                        }

                        var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                            parsedArguments!.ToJsonString()) ?? new Dictionary<string, object?>();
                        functionCalls.Add(new FunctionCallContent(call.Id!, call.Name!, arguments));
                    }

                    await channel.Writer.WriteAsync(
                        new ChatResponseUpdate(ChatRole.Assistant, functionCalls)
                        {
                            FinishReason = ChatFinishReason.ToolCalls
                        },
                        requestCts.Token);
                }
                else if (!string.IsNullOrWhiteSpace(finishReason))
                {
                    await channel.Writer.WriteAsync(
                        new ChatResponseUpdate(ChatRole.Assistant, (string?)null)
                        {
                            FinishReason = MapFinishReason(finishReason)
                        },
                        requestCts.Token);
                }

                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
                throw;
            }
            finally
            {
                var duration = Stopwatch.GetElapsedTime(requestStartedAt).TotalMilliseconds;
                lock (_metricsLock)
                    _providerRequestDurationsMilliseconds.Add(duration);
            }
        }, requestCts.Token);

        try
        {
            await foreach (var update in channel.Reader.ReadAllAsync(cancellationToken)
                .ConfigureAwait(false))
            {
                yield return update;
            }

            await requestTask.ConfigureAwait(false);
        }
        finally
        {
            requestCts.Cancel();
            try
            {
                await requestTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (requestCts.IsCancellationRequested)
            {
                // Consumer cancellation is propagated by the channel reader.
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
        // NativeAgentProviderSession owns and disposes its HTTP resources.
    }

    private ChatProviderRequest BuildRequest(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var requestMessages = new JsonArray();
        var inputMessages = messages.ToList();
        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            var systemMessage = inputMessages.FirstOrDefault(message => message.Role == ChatRole.System);
            if (systemMessage is null)
            {
                requestMessages.Add(new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = options.Instructions
                });
            }
            else
            {
                var instructions = new StringBuilder(options.Instructions);
                if (!string.IsNullOrWhiteSpace(systemMessage.Text))
                    instructions.AppendLine().AppendLine().Append(systemMessage.Text);
                requestMessages.Add(new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = instructions.ToString()
                });
                inputMessages.Remove(systemMessage);
            }
        }

        foreach (var message in inputMessages)
        {
            var role = message.Role.Value;
            var text = new StringBuilder();
            var reasoning = new StringBuilder();
            var functionCalls = new JsonArray();
            var functionResults = new List<JsonObject>();

            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent textContent:
                        text.Append(textContent.Text);
                        break;

                    case TextReasoningContent reasoningContent:
                        reasoning.Append(reasoningContent.Text);
                        break;

                    case FunctionCallContent functionCall:
                        functionCalls.Add(new JsonObject
                        {
                            ["id"] = functionCall.CallId,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = functionCall.Name,
                                ["arguments"] = JsonSerializer.Serialize(functionCall.Arguments ?? new Dictionary<string, object?>())
                            }
                        });
                        break;

                    case FunctionResultContent functionResult:
                        functionResults.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = functionResult.CallId,
                            ["content"] = FormatToolResult(functionResult.Result)
                        });
                        break;

                    case UsageContent:
                        // Usage metadata is not part of the model prompt.
                        break;

                    default:
                        if (!string.IsNullOrWhiteSpace(content.ToString()))
                            text.Append(content);
                        break;
                }
            }

            if (functionResults.Count > 0)
            {
                foreach (var result in functionResults)
                    requestMessages.Add(result);
                continue;
            }

            var requestMessage = new JsonObject
            {
                ["role"] = role,
                ["content"] = text.Length == 0 ? null : text.ToString()
            };

            if (reasoning.Length > 0)
                requestMessage["reasoning_content"] = reasoning.ToString();
            if (functionCalls.Count > 0)
                requestMessage["tool_calls"] = functionCalls;

            requestMessages.Add(requestMessage);
        }

        var tools = new JsonArray();
        if (options?.Tools is { Count: > 0 } declaredTools)
        {
            foreach (var tool in declaredTools)
            {
                if (tool is not AIFunctionDeclaration function)
                    continue;

                JsonNode? parameters;
                try
                {
                    parameters = JsonNode.Parse(function.JsonSchema.GetRawText());
                }
                catch (JsonException)
                {
                    parameters = new JsonObject { ["type"] = "object" };
                }

                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = function.Name,
                        ["description"] = function.Description,
                        ["parameters"] = parameters
                    }
                });
            }
        }

        var effort = options?.Reasoning?.Effort;
        var reasoningEffort = effort switch
        {
            ReasoningEffort.None => null,
            ReasoningEffort.Low => "low",
            ReasoningEffort.Medium => "medium",
            ReasoningEffort.High => "high",
            ReasoningEffort.ExtraHigh => "xhigh",
            _ => null
        };

        return new ChatProviderRequest(
            options?.ModelId ?? _providerSession.Model,
            requestMessages,
            tools,
            options?.Temperature,
            reasoningEffort,
            options?.MaxOutputTokens);
    }

    private static string FormatToolResult(object? result)
    {
        if (result is null)
            return "null";
        if (result is string text)
            return text;
        return JsonSerializer.Serialize(result);
    }

    private static ChatFinishReason MapFinishReason(string finishReason)
        => finishReason.Trim().ToLowerInvariant() switch
        {
            "tool_calls" => ChatFinishReason.ToolCalls,
            "length" or "max_tokens" or "max_output_tokens" => ChatFinishReason.Length,
            "content_filter" => ChatFinishReason.ContentFilter,
            _ => ChatFinishReason.Stop
        };
}
