namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Collections.Concurrent;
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
    IReadOnlyList<double> ProviderRequestDurationsMilliseconds,
    IReadOnlyList<double> ProviderGenerationDurationsMilliseconds);

internal sealed class MafChatClient : IChatClient
{
    internal const int MaxBufferedUpdates = 64;

    /// <summary>Bound on the per-request context-guard diagnostic records so one turn cannot grow them without limit.</summary>
    internal const int MaxContextGuardDiagnostics = 16;

    private readonly NativeAgentProviderSession _providerSession;
    private readonly HarnessContextBudget? _contextBudget;
    private readonly HarnessTokenEstimator _tokenEstimator;
    private readonly Action<string>? _diagnosticLog;
    private readonly Func<int?>? _chatTurnRemainingSecondsProvider;
    private readonly CancellationToken _turnCancellationToken;
    private readonly CancellationTokenSource _turnCancellationSource = new();
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _activeRequestCancellationSources = new();
    private readonly object _usageLock = new();
    private readonly UsageDetails _usage = new();
    private readonly object _metricsLock = new();
    private readonly List<double> _providerRequestDurationsMilliseconds = [];
    private readonly List<double> _providerGenerationDurationsMilliseconds = [];
    private readonly object _diagnosticsLock = new();
    private readonly List<string> _contextGuardDiagnostics = [];
    private int _providerRequestCount;
    private long _firstProviderRequestStartedAt;
    private long _firstOutputTimestamp;
    private int _preflightCompactionCount;
    private int _contextRequestRetryCount;
    private int _disposed;

    internal MafChatClient(NativeAgentProviderSession providerSession)
        : this(providerSession, null)
    {
    }

    internal MafChatClient(
        NativeAgentProviderSession providerSession,
        HarnessContextBudget? contextBudget,
        HarnessTokenEstimator? tokenEstimator = null,
        Action<string>? diagnosticLog = null,
        CancellationToken turnCancellationToken = default,
        Func<int?>? chatTurnRemainingSecondsProvider = null)
    {
        _providerSession = providerSession;
        _contextBudget = contextBudget;
        _tokenEstimator = tokenEstimator ?? new HarnessTokenEstimator();
        _diagnosticLog = diagnosticLog;
        _chatTurnRemainingSecondsProvider = chatTurnRemainingSecondsProvider;
        // Link the runtime turn token directly into every provider request. MAF may stop
        // enumerating an IChatClient response without forwarding that token to the provider.
        // A direct link avoids a callback hop and remains effective if the iterator starts later.
        _turnCancellationToken = turnCancellationToken;
    }

    internal long FirstOutputTimestamp => Interlocked.Read(ref _firstOutputTimestamp);
    internal bool TurnCancellationRequested =>
        _turnCancellationToken.IsCancellationRequested || _turnCancellationSource.IsCancellationRequested;

    /// <summary>Requests shrunk by the preflight context guard before their first send.</summary>
    internal int PreflightCompactionCount => Volatile.Read(ref _preflightCompactionCount);

    /// <summary>Provider requests resent after a context-length rejection with no emitted content.</summary>
    internal int ContextRequestRetryCount => Volatile.Read(ref _contextRequestRetryCount);

    /// <summary>
    /// Bounded per-request records (oldest first) explaining why a context-guard request was
    /// reduced or rejected: the estimate versus the budget, the provider's rejection, the
    /// compaction level and target applied, or the reason no further reduction was possible.
    /// </summary>
    internal IReadOnlyList<string> ContextGuardDiagnostics
    {
        get
        {
            lock (_diagnosticsLock)
                return _contextGuardDiagnostics.ToArray();
        }
    }

    private void RecordContextGuardDiagnostic(string reason)
    {
        lock (_diagnosticsLock)
        {
            _contextGuardDiagnostics.Add(reason);
            if (_contextGuardDiagnostics.Count > MaxContextGuardDiagnostics)
                _contextGuardDiagnostics.RemoveAt(0);
        }

        _diagnosticLog?.Invoke(reason);
    }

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
                _providerRequestDurationsMilliseconds.ToArray(),
                _providerGenerationDurationsMilliseconds.ToArray());
        }
    }

    private void MarkFirstOutput(long timestamp)
        => Interlocked.CompareExchange(ref _firstOutputTimestamp, timestamp, 0);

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

        // The wire-level context guard: estimate the exact payload, shrink it before the first
        // send when the budget is known, and keep the raw count so provider usage can calibrate
        // the estimator. Without a known window the guard stays out of the way.
        var sentEstimate = _tokenEstimator.EstimateMessages(request.Messages, request.Tools, out var sentRawEstimate);
        if (_contextBudget is { } budget && sentEstimate > budget.PromptBudget)
        {
            var compacted = HarnessRequestCompactor.Compact(
                request, HarnessRequestCompactionLevel.Preflight, budget.PromptBudget, _tokenEstimator);
            if (compacted is not null)
            {
                request = compacted;
                _tokenEstimator.EstimateMessages(request.Messages, request.Tools, out sentRawEstimate);
                Interlocked.Increment(ref _preflightCompactionCount);
                RecordContextGuardDiagnostic(
                    $"context guard: reduced before send: estimated {sentEstimate} tokens exceeds the " +
                    $"{budget.PromptBudget}-token prompt budget; level=Preflight; new estimate {sentRawEstimate} tokens");
            }
            else
            {
                RecordContextGuardDiagnostic(
                    $"context guard: not reduced before send: estimated {sentEstimate} tokens exceeds the " +
                    $"{budget.PromptBudget}-token prompt budget but level=Preflight could reduce nothing; sending unchanged");
            }
        }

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
        // Each provider request observes consumer disposal, the owning runtime turn,
        // and client disposal. The runtime token is linked directly rather than bridged via
        // a cancellation registration so provider cancellation cannot be lost in a callback.
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _turnCancellationToken,
            _turnCancellationSource.Token);
        _activeRequestCancellationSources.TryAdd(requestCts, 0);

        var initialRequest = request;
        var requestTask = _providerSession.RunModelRequestAsync(async () =>
        {
            var currentRequest = initialRequest;
            var currentRawEstimate = sentRawEstimate;
            var contextRetries = 0;
            while (true)
            {
                var requestStartedAt = Stopwatch.GetTimestamp();
                var requestFirstOutputAt = 0L;
                long requestOutputTokens = 0;

                void MarkRequestFirstOutput()
                {
                    if (requestFirstOutputAt != 0)
                        return;

                    requestFirstOutputAt = Stopwatch.GetTimestamp();
                    MarkFirstOutput(requestFirstOutputAt);
                }

                lock (_metricsLock)
                {
                    _providerRequestCount++;
                    if (_firstProviderRequestStartedAt == 0)
                        _firstProviderRequestStartedAt = requestStartedAt;
                }

                // Per-request emission flag: the harness-level retry cannot see this boundary, so
                // an overflow on a later tool iteration of one agent loop used to kill the whole
                // turn. A provider rejection before this request emitted anything is safe to
                // resend as a compacted copy of the same messages.
                var emittedContent = false;
                var overflowCompacted = false;
                try
                {
                    var provider = _providerSession.CreateProvider();
                    var toolCalls = new SortedDictionary<int, NativeToolCallAccumulator>();
                    string? finishReason = null;
                    var streamCompleted = false;

                    await foreach (var item in provider.StreamAsync(currentRequest, requestCts.Token)
                        .WithCancellation(requestCts.Token).ConfigureAwait(false))
                    {
                        requestCts.Token.ThrowIfCancellationRequested();

                        switch (item.Kind)
                        {
                            case ChatProviderEventKind.TextDelta when !string.IsNullOrEmpty(item.Text):
                                MarkRequestFirstOutput();
                                emittedContent = true;
                                await channel.Writer.WriteAsync(
                                    new ChatResponseUpdate(ChatRole.Assistant, item.Text),
                                    requestCts.Token);
                                break;

                            case ChatProviderEventKind.ReasoningDelta when !string.IsNullOrEmpty(item.Text):
                                MarkRequestFirstOutput();
                                emittedContent = true;
                                await channel.Writer.WriteAsync(
                                    new ChatResponseUpdate(
                                        ChatRole.Assistant,
                                        new List<AIContent> { new TextReasoningContent(item.Text) }),
                                    requestCts.Token);
                                break;

                            case ChatProviderEventKind.ToolCallDelta:
                                {
                                    MarkRequestFirstOutput();
                                    emittedContent = true;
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
                                    requestOutputTokens = Math.Max(requestOutputTokens, details.OutputTokenCount ?? 0);

                                    if (item.PromptTokens is > 0)
                                        _tokenEstimator.Calibrate(currentRawEstimate, item.PromptTokens.Value);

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
                        emittedContent = true;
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
                catch (Exception ex) when (contextRetries < HarnessContextLimits.MaxContextRequestRetries
                    && !emittedContent
                    && _contextBudget is not null
                    && !requestCts.IsCancellationRequested
                    && ChatProviderException.IsContextLengthExceeded(ex))
                {
                    // The provider rejected this request before it emitted anything, so no update
                    // reached the consumer. Shrink the same messages and resend under the held
                    // model lease; a rejection after emitted content would replay the turn.
                    contextRetries++;
                    if (ex is ChatProviderException { ReportedPromptTokens: > 0 } overflow)
                        _tokenEstimator.Calibrate(currentRawEstimate, overflow.ReportedPromptTokens.Value);

                    var compactionLevel = contextRetries == 1
                        ? HarnessRequestCompactionLevel.Aggressive
                        : HarnessRequestCompactionLevel.Minimal;
                    var compactionTarget = _contextBudget!.RetryTarget(contextRetries - 1);
                    var reportedPromptTokens = ex is ChatProviderException { ReportedPromptTokens: > 0 } retryOverflow
                        ? retryOverflow.ReportedPromptTokens!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : "unreported";
                    RecordContextGuardDiagnostic(
                        $"context guard: reduced after rejection: the provider reported context length " +
                        $"exceeded before any output (reported prompt tokens: {reportedPromptTokens}); " +
                        $"level={compactionLevel}; target={compactionTarget} tokens; " +
                        $"retry {contextRetries}/{HarnessContextLimits.MaxContextRequestRetries}");

                    var compacted = HarnessRequestCompactor.Compact(
                        currentRequest,
                        compactionLevel,
                        compactionTarget,
                        _tokenEstimator);
                    if (compacted is null)
                    {
                        RecordContextGuardDiagnostic(
                            $"context guard: rejected: context length exceeded and level={compactionLevel} " +
                            "could reduce nothing further; failing the request");
                        channel.Writer.TryComplete(ex);
                        throw;
                    }

                    currentRequest = compacted;
                    _tokenEstimator.EstimateMessages(
                        compacted.Messages, compacted.Tools, out currentRawEstimate);
                    Interlocked.Increment(ref _contextRequestRetryCount);
                    overflowCompacted = true;
                }
                catch (Exception ex) when (ChatProviderException.IsContextLengthExceeded(ex)
                    && !requestCts.IsCancellationRequested)
                {
                    // A context-length rejection the retry path declined to absorb: record why, so
                    // the diagnostic trail explains the failure instead of only the raw provider error.
                    var reason = emittedContent
                        ? "context length exceeded after content was emitted; not retrying to avoid replaying side effects"
                        : contextRetries >= HarnessContextLimits.MaxContextRequestRetries
                            ? $"context length exceeded persisting after {HarnessContextLimits.MaxContextRequestRetries} bounded retries; failing the request"
                            : _contextBudget is null
                                ? "context length exceeded and no context budget is known; failing the request"
                                : "context length exceeded during an in-flight retry window; failing the request";
                    RecordContextGuardDiagnostic($"context guard: rejected: {reason}");
                    channel.Writer.TryComplete(ex);
                    throw;
                }
                catch (Exception ex)
                {
                    channel.Writer.TryComplete(ex);
                    throw;
                }
                finally
                {
                    var duration = Stopwatch.GetElapsedTime(requestStartedAt).TotalMilliseconds;
                    var generationDuration = requestFirstOutputAt > 0
                        ? Stopwatch.GetElapsedTime(requestFirstOutputAt).TotalMilliseconds
                        : 0;
                    lock (_metricsLock)
                    {
                        _providerRequestDurationsMilliseconds.Add(duration);
                        if (requestOutputTokens > 0
                            && generationDuration > 0
                            && double.IsFinite(generationDuration))
                        {
                            _providerGenerationDurationsMilliseconds.Add(generationDuration);
                        }
                    }
                }

                if (!overflowCompacted)
                    break;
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
            try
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
            finally
            {
                _activeRequestCancellationSources.TryRemove(requestCts, out _);
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    /// <summary>
    /// Stops provider requests owned by this client even when the MAF consumer does not
    /// forward the runtime's cancellation token to its active response enumerator.
    /// </summary>
    internal void CancelActiveRequests()
    {
        try
        {
            _turnCancellationSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Request cleanup can race client disposal.
        }
        catch (AggregateException ex)
        {
            // Cancellation callbacks are best-effort; one faulty callback must not prevent
            // the remaining callbacks from stopping their provider requests.
            _diagnosticLog?.Invoke($"MAF provider cancellation callback failed: {ex.GetBaseException().Message}");
        }

        // The framework may abandon a response enumerator before its iterator finally block
        // runs. Cancel each in-flight provider request directly so the stream cannot outlive
        // the owning turn when the shared client token is no longer linked to that iterator.
        foreach (var request in _activeRequestCancellationSources.Keys)
        {
            try
            {
                request.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The response iterator may have completed concurrently.
            }
            catch (AggregateException ex)
            {
                _diagnosticLog?.Invoke($"MAF provider request cancellation callback failed: {ex.GetBaseException().Message}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Stop any provider request still owned by this client.
        CancelActiveRequests();
        _turnCancellationSource.Dispose();
    }

    private ChatProviderRequest BuildRequest(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var requestMessages = new JsonArray();
        var inputMessages = messages.ToList();
        var instructions = options?.Instructions;
        if (_chatTurnRemainingSecondsProvider?.Invoke() is { } remainingSeconds)
        {
            var budgetInstruction = remainingSeconds <= 45
                ? $"CHAT TURN DEADLINE: about {remainingSeconds} seconds remain before the workstation forcibly stops this turn. Do not start new broad work. Finish the most important current action, preserve any partial result, and give the user a concise status plus the next concrete step now."
                : $"CHAT TURN BUDGET: about {remainingSeconds} seconds remain before the workstation forcibly stops this turn. Plan the remaining work to finish within this budget and leave time for a concise user-facing summary. User-input form waits are excluded from this budget.";
            instructions = string.IsNullOrWhiteSpace(instructions)
                ? budgetInstruction
                : instructions + Environment.NewLine + Environment.NewLine + budgetInstruction;
        }
        if (!string.IsNullOrWhiteSpace(instructions))
        {
            var systemMessage = inputMessages.FirstOrDefault(message => message.Role == ChatRole.System);
            if (systemMessage is null)
            {
                requestMessages.Add(new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = instructions
                });
            }
            else
            {
                var mergedInstructions = new StringBuilder(instructions);
                if (!string.IsNullOrWhiteSpace(systemMessage.Text))
                    mergedInstructions.AppendLine().AppendLine().Append(systemMessage.Text);
                requestMessages.Add(new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = mergedInstructions.ToString()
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