namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Diagnostics;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Orchestrates one full agent turn by coordinating provider, context, tool catalog,
/// model-step, tool-execution, transcript, and turn-finalization services.
/// It owns turn sequencing, not the implementation of those individual responsibilities.
/// </summary>
internal sealed class NativeAgentTurnCoordinator(
    NativeAgentSessionStore sessionStore,
    NativeAgentProviderService providerService,
    NativeAgentToolCatalog toolCatalog,
    NativeAgentModelStepRunner modelStepRunner,
    NativeAgentTurnFinalizer turnFinalizer,
    NativeAgentToolCoordinator toolCoordinator,
    Func<AgentHarnessAuthorization, CancellationToken, Task<IMcpToolClient>> mcpClientFactory,
    Action<string>? log)
{
    private const int MaxOutputContinuations = 3;
    private const string OutputContinuationPrompt =
        "The previous assistant response stopped because the output-token limit was reached. " +
        "Continue from the exact point where it ended. Do not repeat content already provided. " +
        "Preserve every requirement from the original task, complete any remaining requested work, " +
        "and do not claim the task is complete until all requested parts are addressed.";

    private readonly NativeAgentSessionStore _sessionStore = sessionStore;
    private readonly NativeAgentProviderService _providerService = providerService;
    private readonly NativeAgentToolCatalog _toolCatalog = toolCatalog;
    private readonly NativeAgentModelStepRunner _modelStepRunner = modelStepRunner;
    private readonly NativeAgentTurnFinalizer _turnFinalizer = turnFinalizer;
    private readonly NativeAgentToolCoordinator _toolCoordinator = toolCoordinator;
    private readonly Func<AgentHarnessAuthorization, CancellationToken, Task<IMcpToolClient>> _mcpClientFactory = mcpClientFactory;
    private readonly Action<string>? _log = log;

    public async Task RunAsync(
        NativeAgentSessionState session,
        int turnNumber,
        string model,
        AgentPromptControls? controls,
        IModelTaskLease taskLease,
        CancellationToken ct)
    {
        var messageId = $"native:{session.Id}:{turnNumber}";
        string agentMode;
        lock (session.Sync)
            agentMode = session.AgentMode;
        var turnStartedAt = Stopwatch.GetTimestamp();
        var firstTokenAt = 0L;
        var generationSeconds = 0d;
        AgentSessionUsage usageBefore;
        lock (session.Sync)
            usageBefore = session.Usage;
        var providerMetrics = new NativeAgentProviderMetricsCollector();
        var finish = "stop";
        string? error = null;
        var emittedContent = false;
        try
        {
            await using var providerSession = await _providerService.OpenSessionAsync(model, ct, providerMetrics);
            await using var mcpClient = controls?.HarnessAuthorization is { } harnessAuthorization
                ? await _mcpClientFactory(harnessAuthorization, ct)
                : null;
            var toolCatalog = _toolCatalog.Build(agentMode, controls, mcpClient);
            var mcpTools = toolCatalog.Tools;

            var hasFinalText = false;
            var outputContinuations = 0;
            var loopState = new NativeAgentToolLoopState();
            var stepOrdinal = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // Each provider request is a distinct assistant response step. Do not merge
                // reasoning or text emitted after a tool result into the preceding step.
                var step = await _modelStepRunner.ExecuteAsync(
                    session,
                    turnNumber,
                    stepOrdinal,
                    messageId,
                    providerSession.Model,
                    mcpTools,
                    controls,
                    providerSession.SummarizeAsync,
                    providerSession.CreateProvider,
                    providerSession.RunModelRequestAsync,
                    providerSession.MarkFirstOutput,
                    firstTokenAt,
                    emittedContent,
                    ct);
                firstTokenAt = step.FirstTokenAt;
                generationSeconds += step.GenerationSeconds;
                emittedContent = step.EmittedContent;

                var toolBatch = await _toolCoordinator.ExecuteBatchAsync(
                    session,
                    turnNumber,
                    messageId,
                    step,
                    agentMode,
                    controls,
                    mcpClient,
                    toolCatalog,
                    taskLease,
                    loopState,
                    ct);
                if (toolBatch.Error is not null)
                {
                    finish = "error";
                    error = toolBatch.Error;
                    break;
                }

                if (toolBatch.IsTerminal)
                {
                    finish = "stop";
                    hasFinalText = true;
                    break;
                }

                if (step.ToolCalls.Count > 0)
                {
                    finish = "tool_calls";
                    stepOrdinal++;
                    continue;
                }

                if (IsOutputLimitFinishReason(step.FinishReason))
                {
                    // A provider "length" stop is not a successful final answer. Preserve the
                    // partial text in the durable transcript, then ask for a bounded continuation.
                    if (step.Text.Length > 0)
                    {
                        lock (session.Sync)
                            session.Messages.Add(new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = step.Text
                            });
                        await _sessionStore.PersistAsync(session, ct);
                    }

                    if (outputContinuations >= MaxOutputContinuations)
                    {
                        finish = "error";
                        error = "The model repeatedly reached its output-token limit. The answer may be incomplete; increase the response token limit or split the task.";
                        break;
                    }

                    lock (session.Sync)
                        session.Messages.Add(new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = OutputContinuationPrompt
                        });
                    await _sessionStore.PersistAsync(session, ct);

                    outputContinuations++;
                    stepOrdinal++;
                    _log?.Invoke(
                        $"native output reached provider token limit; continuing response ({outputContinuations}/{MaxOutputContinuations})");
                    continue;
                }

                if (step.Text.Length > 0)
                {
                    lock (session.Sync)
                        session.Messages.Add(new JsonObject
                        {
                            ["role"] = "assistant",
                            ["content"] = step.Text
                        });
                    await _sessionStore.PersistAsync(session, ct);
                    hasFinalText = true;
                }

                finish = step.FinishReason;
                break;
            }

            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            if (error is not null)
            {
                await _turnFinalizer.CompleteAssistantPartsAsync(session, messageId, ct);
                await _turnFinalizer.AppendErrorAsync(session, turnNumber, messageId, error, ct);
            }
            else if (!hasFinalText)
            {
                error = emittedContent
                    ? "The model completed the turn without a final text answer."
                    : "The model returned no text.";
                finish = "error";
                await _turnFinalizer.CompleteAssistantPartsAsync(session, messageId, ct);
                await _turnFinalizer.AppendErrorAsync(session, turnNumber, messageId, error, ct);
            }
            else
            {
                await _turnFinalizer.CompleteAssistantPartsAsync(session, messageId, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            finish = "aborted";
            error = null;
            await _turnFinalizer.CompleteAssistantPartsAsync(session, messageId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            finish = "error";
            error = SafeError(ex);
            try { await _turnFinalizer.AppendErrorAsync(session, turnNumber, messageId, error, CancellationToken.None); } catch { }
            _log?.Invoke($"native agent turn failed: {error}");
        }
        finally
        {
            await _turnFinalizer.FinalizeTurnAsync(
                session, turnNumber, messageId, finish, error, firstTokenAt, ct,
                generationSeconds);

            var metrics = providerMetrics.Read();
            if (metrics.ProviderRequestCount > 0)
            {
                var firstOutputTimestamp = metrics.FirstOutputTimestamp;
                var ttft = metrics.FirstProviderRequestStartedAt > 0 && firstOutputTimestamp > 0
                    ? Stopwatch.GetElapsedTime(
                        metrics.FirstProviderRequestStartedAt, firstOutputTimestamp).TotalMilliseconds
                        .ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
                    : "n/a";
                var durations = string.Join(
                    ",",
                    metrics.ProviderRequestDurationsMilliseconds.Select(value =>
                        value.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)));
                AgentSessionUsage usageAfter;
                lock (session.Sync)
                    usageAfter = session.Usage;
                var inputTokens = Math.Max(0L, (long)usageAfter.PromptTokens - usageBefore.PromptTokens)
                    + metrics.SummaryInputTokens;
                var outputTokens = Math.Max(0L, (long)usageAfter.CompletionTokens - usageBefore.CompletionTokens)
                    + metrics.SummaryOutputTokens;
                var turnElapsed = Stopwatch.GetElapsedTime(turnStartedAt).TotalMilliseconds
                    .ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
                var correlation = controls?.MetricsCorrelationId is { } correlationId
                    ? $" metrics_id={correlationId:N}"
                    : string.Empty;
                _log?.Invoke(
                    $"native metrics turn={turnNumber}{correlation} provider_requests={metrics.ProviderRequestCount} " +
                    $"ttft_ms={ttft} provider_request_ms=[{durations}] " +
                    $"input_tokens={inputTokens} output_tokens={outputTokens} " +
                    $"summary_input_tokens={metrics.SummaryInputTokens} summary_output_tokens={metrics.SummaryOutputTokens} " +
                    $"turn_elapsed_ms={turnElapsed}");
            }
        }
    }


    private static bool IsOutputLimitFinishReason(string finishReason) =>
        finishReason.Equals("length", StringComparison.OrdinalIgnoreCase)
        || finishReason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase)
        || finishReason.Equals("max_output_tokens", StringComparison.OrdinalIgnoreCase);

    private static string SafeError(Exception ex) => ex switch
    {
        ChatProviderException provider => provider.Message,
        HttpRequestException => "The chat provider connection failed.",
        OperationCanceledException => "The generation was cancelled.",
        InvalidDataException => ex.Message,
        InvalidOperationException => ex.Message,
        _ => "The native agent runtime encountered an unexpected error."
    };
}
