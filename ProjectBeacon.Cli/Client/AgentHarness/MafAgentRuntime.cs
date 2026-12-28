namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Cli.Client.TaskMemory;

/// <summary>
/// Experimental workstation-local Microsoft Agent Framework Harness runtime.
/// Beacon continues to own session identity, task lifecycle, model scheduling, tool authorization,
/// MCP scope, command approvals, worktrees, transcript parts and service cleanup.
/// </summary>
internal sealed class MafAgentRuntime : IBeaconAgentRuntime
{
    private const int MaxOutputContinuations = 3;
    private const string OutputContinuationPrompt =
        "The previous assistant response stopped because the output-token limit was reached. " +
        "Continue from the exact point where it ended. Do not repeat content already provided. " +
        "Preserve every requirement from the original task, complete any remaining requested work, " +
        "and do not claim the task is complete until all requested parts are addressed.";

    private readonly ClientLlamaSwap _llama;
    private readonly IDaemonLlamaSync _llamaSync;
    private readonly Func<WorkstationSettings> _loadSettings;
    private readonly Action<string>? _log;
    private readonly NativeServiceManager _services = new();
    private readonly NativeAgentSessionStore _sessionStore;
    private readonly NativeAgentProviderService _providerService;
    private readonly NativeAgentToolCatalog _toolCatalog;
    private readonly NativeAgentToolCoordinator _toolCoordinator;
    private readonly NativeAgentTurnFinalizer _turnFinalizer;
    private readonly TaskMemoryService _taskMemoryService;
    private readonly Func<AgentHarnessAuthorization, CancellationToken, Task<IMcpToolClient>> _mcpClientFactory;
    private volatile bool _disposed;

    public MafAgentRuntime(
        HttpClient controlPlane,
        ClientLlamaSwap llama,
        IDaemonLlamaSync llamaSync,
        Func<WorkstationSettings> loadSettings,
        Action<string>? log = null,
        Func<HttpClient, string, string?, IChatProvider>? providerFactory = null,
        Func<AgentHarnessAuthorization, CancellationToken, Task<IMcpToolClient>>? mcpClientFactory = null)
    {
        _llama = llama;
        _llamaSync = llamaSync;
        _loadSettings = loadSettings;
        _log = log;

        _sessionStore = new NativeAgentSessionStore(_loadSettings, NativeAgentPromptCatalog.BuildSystemPrompt);
        _turnFinalizer = new NativeAgentTurnFinalizer(_sessionStore);
        _providerService = new NativeAgentProviderService(
            controlPlane,
            _llama,
            _llamaSync,
            _loadSettings,
            providerFactory ?? ((http, url, key) => new OpenAiCompatProvider(http, url, key)));
        _toolCatalog = new NativeAgentToolCatalog(_loadSettings);

        var commandApproval = new NativeAgentCommandApprovalService(_log);
        var taskMemoryStore = new TaskMemoryStore(() => TaskMemoryStore.ResolveDataRoot(_loadSettings().AgentDataDir));
        _taskMemoryService = new TaskMemoryService(taskMemoryStore);
        var taskMemoryTools = new TaskMemoryToolExecutor(
            _taskMemoryService,
            new TaskMemoryKnowledgeService(taskMemoryStore),
            _log,
            WorktreeStateProbe.CaptureAsync);
        var toolExecutor = new NativeAgentToolExecutor(_loadSettings, _services, commandApproval, _log, taskMemoryTools);
        _toolCoordinator = new NativeAgentToolCoordinator(_sessionStore, toolExecutor, _turnFinalizer);
        _mcpClientFactory = mcpClientFactory ?? StartMcpClientAsync;
    }

    public string RuntimeId => "maf";
    public string RuntimeVersion => "1.28.0";
    public bool SupportsForms => true;
    public bool SupportsAgentSwitch => true;
    public bool SupportsReasoningEffort => true;
    public bool SupportsLiveDeltas => true;
    public bool SupportsConcurrentSessions => true;

    public async Task<string> CreateSessionAsync(string title, CancellationToken ct)
    {
        ThrowIfDisposed();
        var session = _sessionStore.CreateNew(title);
        await _sessionStore.PersistAsync(session, ct);
        return session.Id;
    }

    public async Task SendPromptAsync(
        string sessionId,
        string text,
        string? model,
        CancellationToken ct,
        AgentPromptControls? controls = null)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Prompt text is required.", nameof(text));

        var session = await _sessionStore.GetAsync(sessionId, ct);
        var selectedModel = string.IsNullOrWhiteSpace(model) ? session.LastModel : model.Trim();
        if (string.IsNullOrWhiteSpace(selectedModel))
            throw new InvalidOperationException("Select a model before sending a prompt.");

        CancellationTokenSource turnCts;
        TaskCompletionSource<bool> activeTaskCompletion;
        int turnNumber;
        AgentTurnStatus? previousTurnStatus;
        string? interruptedUserPrompt;
        string? interruptedToolEvidence;
        string? previousModel;
        int? previousContextLimit;
        JsonObject userMessage;

        lock (session.Sync)
        {
            if (session.ActiveTurn is not null)
                throw new InvalidOperationException("A prompt is already running for this session.");

            NativeAgentSessionStore.RecoverInterruptedToolCalls(session);
            previousTurnStatus = session.TurnStatus;
            interruptedUserPrompt = session.Messages
                .LastOrDefault(message => string.Equals(
                    message["role"]?.GetValue<string>(), "user", StringComparison.OrdinalIgnoreCase))?["content"]?.GetValue<string>();
            interruptedToolEvidence = IsInterruptedOrIncompleteTurn(previousTurnStatus)
                ? BuildToolJournalRecoveryEvidence(session.ToolJournal, session.TurnNumber)
                : null;
            previousModel = session.LastModel;
            previousContextLimit = session.ContextLimit;

            turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            session.ActiveTurn = turnCts;
            activeTaskCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.ActiveTask = activeTaskCompletion.Task;
            var modelChanged = !string.Equals(previousModel, selectedModel, StringComparison.Ordinal);
            if (modelChanged)
            {
                session.LastPromptTokens = 0;
                session.LastPromptMessageCount = 0;
            }

            session.LastModel = selectedModel;
            var requestedContextLimit = controls?.ContextLimit is > 0 ? controls.ContextLimit : null;
            if (session.ContextLimit != requestedContextLimit || modelChanged)
                session.ContextLimitWarningLogged = false;
            session.ContextLimit = requestedContextLimit;

            turnNumber = ++session.TurnNumber;
            session.TurnStatus = new AgentTurnStatus(false, null, null, session.TurnStatus?.MessageId);
            if (!string.IsNullOrWhiteSpace(controls?.SystemPromptAddition))
            {
                var systemMessage = session.Messages.FirstOrDefault(message =>
                    string.Equals(message["role"]?.GetValue<string>(), "system", StringComparison.OrdinalIgnoreCase));
                if (systemMessage is not null)
                {
                    var currentSystemPrompt = systemMessage["content"]?.GetValue<string>() ?? string.Empty;
                    if (!currentSystemPrompt.Contains(controls.SystemPromptAddition, StringComparison.Ordinal))
                        systemMessage["content"] = currentSystemPrompt + Environment.NewLine + Environment.NewLine
                            + controls.SystemPromptAddition.Trim();
                }
            }

            userMessage = new JsonObject { ["role"] = "user", ["content"] = text };
            session.Messages.Add(userMessage);
        }

        try
        {
            await _sessionStore.PersistAsync(session, ct);
        }
        catch
        {
            lock (session.Sync)
            {
                if (ReferenceEquals(session.ActiveTurn, turnCts))
                {
                    session.ActiveTurn = null;
                    session.TurnNumber--;
                    session.TurnStatus = previousTurnStatus;
                    session.LastModel = previousModel;
                    session.ContextLimit = previousContextLimit;
                    session.Messages.Remove(userMessage);
                }
                if (ReferenceEquals(session.ActiveTask, activeTaskCompletion.Task))
                    session.ActiveTask = null;
            }
            turnCts.Dispose();
            activeTaskCompletion.TrySetResult(true);
            throw;
        }

        // Task Memory bootstrap: a task-bound session durably records its original request at the
        // start of execution, before the turn is scheduled. Best-effort; never blocks the turn.
        await TaskMemoryContextSync.EnsureContractAsync(
            _taskMemoryService, controls?.HarnessAuthorization, session, _log, ct);

        var isLocalModel = selectedModel.StartsWith("beacon-local/", StringComparison.OrdinalIgnoreCase);
        var localModelName = isLocalModel ? selectedModel["beacon-local/".Length..] : string.Empty;
        var concurrentTask = !isLocalModel || _llama.IsModelConcurrent(localModelName);
        Task scheduledTask;
        try
        {
            scheduledTask = _llamaSync.RunModelTaskAsync(
                concurrentTask,
                taskLease => RunTurnAsync(
                    session, turnNumber, selectedModel, text, previousTurnStatus, interruptedUserPrompt,
                    interruptedToolEvidence, controls, taskLease, turnCts.Token),
                turnCts.Token);
        }
        catch (Exception ex)
        {
            scheduledTask = Task.FromException(ex);
        }

        _ = ObserveScheduledTurnAsync(
            session,
            turnNumber,
            $"maf:{session.Id}:{turnNumber}:startup",
            turnCts,
            scheduledTask,
            activeTaskCompletion);
    }

    private async Task ObserveScheduledTurnAsync(
        NativeAgentSessionState session,
        int turnNumber,
        string fallbackMessageId,
        CancellationTokenSource turnCts,
        Task scheduledTask,
        TaskCompletionSource<bool> completion)
    {
        try
        {
            await scheduledTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            var aborted = turnCts.IsCancellationRequested;
            await FinalizeScheduledTurnAsync(
                session,
                turnNumber,
                fallbackMessageId,
                turnCts,
                aborted ? "aborted" : "error",
                aborted ? "Agent turn was aborted." : ex.Message);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"MAF model task failed before turn completion session={session.Id} turn={turnNumber}: {ex.GetType().Name}: {ex.Message}");
            await FinalizeScheduledTurnAsync(
                session,
                turnNumber,
                fallbackMessageId,
                turnCts,
                "error",
                ex.Message);
        }
        finally
        {
            completion.TrySetResult(true);
        }
    }

    private async Task FinalizeScheduledTurnAsync(
        NativeAgentSessionState session,
        int turnNumber,
        string messageId,
        CancellationTokenSource turnCts,
        string finish,
        string? error)
    {
        lock (session.Sync)
        {
            if (!ReferenceEquals(session.ActiveTurn, turnCts))
                return;
        }

        if (finish == "error" && !string.IsNullOrWhiteSpace(error))
        {
            try
            {
                await _turnFinalizer.AppendErrorAsync(
                    session, turnNumber, messageId, error, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"MAF scheduler failure could not be appended to transcript: {ex.Message}");
            }
        }

        await _turnFinalizer.FinalizeTurnAsync(
            session, turnNumber, messageId, finish, error, 0, turnCts.Token);
    }

    private async Task RunTurnAsync(
        NativeAgentSessionState session,
        int turnNumber,
        string model,
        string prompt,
        AgentTurnStatus? previousTurnStatus,
        string? interruptedUserPrompt,
        string? interruptedToolEvidence,
        AgentPromptControls? controls,
        IModelTaskLease taskLease,
        CancellationToken ct)
    {
        var turnStartedAt = Stopwatch.GetTimestamp();
        var messageId = Guid.NewGuid().ToString("N");
        var firstTokenAt = 0L;
        var finish = "stop";
        string? error = null;
        IMcpToolClient? mcpClient = null;
        NativeAgentProviderSession? providerSession = null;
        MafChatClient? chatClient = null;
        var messageIds = new HashSet<string>(StringComparer.Ordinal) { messageId };
        var partOrdinals = new Dictionary<(string MessageId, string Kind), int>();
        var currentPartKinds = new Dictionary<string, string>(StringComparer.Ordinal);

        int GetPartOrdinal(string targetMessageId, string kind)
        {
            if (currentPartKinds.TryGetValue(targetMessageId, out var currentKind)
                && string.Equals(currentKind, kind, StringComparison.Ordinal))
                return partOrdinals[(targetMessageId, kind)];

            var key = (targetMessageId, kind);
            var ordinal = partOrdinals.TryGetValue(key, out var previousOrdinal)
                ? previousOrdinal + 1
                : 0;
            partOrdinals[key] = ordinal;
            currentPartKinds[targetMessageId] = kind;
            return ordinal;
        }

        try
        {
            providerSession = await _providerService.OpenSessionAsync(model, ct);
            if (controls?.HarnessAuthorization is { } authorization)
                mcpClient = await _mcpClientFactory(authorization, ct);

            // The running server's allocated window wins over the configured one for local
            // models: a stale backend ContextSize is exactly the overflow the wire guard must
            // prevent. Remote providers have no probe and keep the configured limit.
            var effectiveContextLimit = controls?.ContextLimit is > 0 ? controls.ContextLimit : session.ContextLimit;
            var probedContextWindow = await providerSession.ProbeContextWindowAsync(ct);
            if (probedContextWindow is > 0)
                effectiveContextLimit = probedContextWindow;

            var maxOutputTokens = ResolveMaxOutputTokens(effectiveContextLimit, controls);
            var contextBudget = HarnessContextBudget.Create(effectiveContextLimit, maxOutputTokens);
            var toolCatalog = _toolCatalog.Build(session.AgentMode, controls, mcpClient);
            chatClient = new MafChatClient(
                providerSession,
                contextBudget,
                diagnosticLog: _log,
                turnCancellationToken: ct,
                chatTurnRemainingSecondsProvider: controls?.ChatTurnRemainingSecondsProvider is { } remainingProvider
                    ? () => remainingProvider()
                    : null);
            // Keep a direct abort handle for the active provider request. MAF can stop
            // consuming a response without forwarding the turn token to IChatClient.
            lock (session.Sync)
                session.ActiveChatClient = chatClient;
            if (ct.IsCancellationRequested)
                chatClient.CancelActiveRequests();

            // Capture the definitely-assigned client: nullable flow analysis treats
            // chatClient as maybe-null inside the streaming loop's catch/continue cycle.
            var turnChatClient = chatClient;
            var toolBatch = toolCatalog.Tools.Count > 0
                ? new MafBeaconToolBatchFunction(
                    _toolCoordinator,
                    session,
                    turnNumber,
                    messageId,
                    session.AgentMode,
                    controls,
                    mcpClient,
                    toolCatalog,
                    taskLease)
                : null;

            // HarnessAgent owns the model/tool loop. Beacon exposes only one batch function, whose
            // implementation delegates every nested call back through NativeAgentToolCoordinator.
            var agent = new HarnessAgent(
                chatClient,
                BuildHarnessOptions(session, providerSession, controls, toolCatalog, toolBatch, contextLimit: effectiveContextLimit));
            var loadedSession = await MafSessionPersistence.LoadOrCreateAsync(agent, session, ct);
            var frameworkSession = loadedSession.Session;

            // The transcript marks the previous turn unfinished before the MAF sidecar is
            // committed. A crash in the small window after the sidecar rename but before the
            // transcript finalizer must not replay a turn that the framework already committed.
            var interruptedTurnNumber = turnNumber - 1;
            var runPrompt = ShouldRecoverInterruptedTurn(
                previousTurnStatus,
                loadedSession.LastCommittedTurnNumber,
                interruptedTurnNumber)
                ? BuildRunPrompt(prompt, previousTurnStatus, interruptedUserPrompt, interruptedToolEvidence)
                : prompt;
            var continuationCount = 0;
            var overflowRetryUsed = false;
            var attemptEmittedContent = false;
            while (true)
            {
                try
                {
                    var runFinish = "stop";
                    attemptEmittedContent = false;
                    await foreach (var update in agent.RunStreamingAsync(runPrompt, frameworkSession, cancellationToken: ct)
                        .WithCancellation(ct).ConfigureAwait(false))
                    {
                        if (firstTokenAt == 0 && chatClient is not null)
                        {
                            var firstOutputTimestamp = chatClient.FirstOutputTimestamp;
                            if (firstOutputTimestamp > 0)
                                firstTokenAt = firstOutputTimestamp;
                        }
                        if (firstTokenAt == 0 && update.Contents.Any(content => content is not UsageContent))
                            firstTokenAt = Stopwatch.GetTimestamp();

                        if (!string.IsNullOrWhiteSpace(update.MessageId))
                            messageIds.Add(update.MessageId);

                        var updateMessageId = string.IsNullOrWhiteSpace(update.MessageId)
                            ? messageId
                            : update.MessageId;

                        foreach (var content in update.Contents)
                        {
                            if (content is not UsageContent)
                                attemptEmittedContent = true;

                            switch (content)
                            {
                                case TextContent textContent when !string.IsNullOrEmpty(textContent.Text):
                                    await _turnFinalizer.AppendDeltaAsync(
                                        session, turnNumber, updateMessageId, "text",
                                        GetPartOrdinal(updateMessageId, "text"), textContent.Text, ct);
                                    break;

                                case TextReasoningContent reasoningContent when !string.IsNullOrEmpty(reasoningContent.Text):
                                    await _turnFinalizer.AppendDeltaAsync(
                                        session, turnNumber, updateMessageId, "reasoning",
                                        GetPartOrdinal(updateMessageId, "reasoning"), reasoningContent.Text, ct);
                                    break;
                            }
                        }

                        if (update.FinishReason is { } finishReason)
                            runFinish = finishReason.Value;
                    }

                    finish = runFinish;
                    if (!string.Equals(runFinish, "length", StringComparison.OrdinalIgnoreCase))
                        break;

                    if (continuationCount >= MaxOutputContinuations)
                    {
                        finish = "error";
                        error = "The model repeatedly reached its output-token limit. The answer may be incomplete; increase the response token limit or split the task.";
                        _log?.Invoke(
                            $"MAF output reached provider token limit {MaxOutputContinuations + 1} times; marking the turn incomplete");
                        break;
                    }

                    continuationCount++;
                    runPrompt = OutputContinuationPrompt;
                    _log?.Invoke(
                        $"MAF output reached provider token limit; continuing response ({continuationCount}/{MaxOutputContinuations})");
                }
                catch (Exception ex) when (ChatProviderException.IsContextLengthExceeded(ex)
                    && !ct.IsCancellationRequested
                    && !overflowRetryUsed
                    && !attemptEmittedContent)
                {
                    // The provider rejected the prompt before streaming anything, so this attempt
                    // left no transcript deltas or tool side effects behind. Rebuild the agent with
                    // forced compaction and retry exactly once; a second rejection ends the turn
                    // like any other provider failure. Retrying after emitted content or executed
                    // tools would replay the prompt against a session that already moved on.
                    overflowRetryUsed = true;
                    session.RecordHarnessEvent("context-overflow-retry",
                        $"provider rejected turn {turnNumber} for context length; forced compaction and one bounded retry");
                    _log?.Invoke(
                        $"MAF provider rejected turn={turnNumber} for context length; forcing compaction and retrying once");
                    agent = new HarnessAgent(
                        turnChatClient,
                        BuildHarnessOptions(
                            session,
                            providerSession,
                            controls,
                            toolCatalog,
                            toolBatch,
                            forcedCompaction: true,
                            contextLimit: effectiveContextLimit));
                    continue;
                }
            }

            // Persist only a fully completed agent session. A failed/incomplete turn must not
            // advance the MAF checkpoint: recovery needs to start from the last committed state,
            // while Beacon's transcript/tool journal preserve evidence of partial output and effects.
            if (error is null)
                await MafSessionPersistence.SaveAsync(agent, frameworkSession, session, model, ct);

            if (error is not null)
            {
                try
                {
                    await _turnFinalizer.AppendErrorAsync(
                        session, turnNumber, messageId, error, CancellationToken.None);
                }
                catch
                {
                    // Finalization still records the incomplete turn state.
                }
            }

            if (chatClient is not null)
            {
                var usage = chatClient.ReadUsage();
                lock (session.Sync)
                {
                    session.Usage = session.Usage with
                    {
                        PromptTokens = session.Usage.PromptTokens + checked((int)Math.Min(int.MaxValue, usage.InputTokenCount ?? 0)),
                        CompletionTokens = session.Usage.CompletionTokens + checked((int)Math.Min(int.MaxValue, usage.OutputTokenCount ?? 0)),
                        PeakPromptTokens = Math.Max(
                            session.Usage.PeakPromptTokens,
                            checked((int)Math.Min(int.MaxValue, usage.InputTokenCount ?? 0))),
                        MaxCompletionTokens = Math.Max(
                            session.Usage.MaxCompletionTokens,
                            checked((int)Math.Min(int.MaxValue, usage.OutputTokenCount ?? 0)))
                    };
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            finish = "aborted";
            error = "Agent turn was aborted.";
        }
        catch (Exception ex)
        {
            finish = "error";
            error = ex.Message;
            _log?.Invoke($"MAF agent turn failed session={session.Id} turn={turnNumber}: {ex.GetType().Name}: {ex.Message}");
            try
            {
                await _turnFinalizer.AppendErrorAsync(session, turnNumber, messageId, ex.Message, CancellationToken.None);
            }
            catch
            {
                // Finalization below still closes the stream and turn state.
            }
        }
        finally
        {
            if (chatClient is not null)
            {
                lock (session.Sync)
                {
                    if (ReferenceEquals(session.ActiveChatClient, chatClient))
                        session.ActiveChatClient = null;
                }
                chatClient.Dispose();
            }

            foreach (var completedMessageId in messageIds)
            {
                try
                {
                    await _turnFinalizer.CompleteAssistantPartsAsync(
                        session, completedMessageId, CancellationToken.None);
                }
                catch
                {
                    // A final transcript write must not leave the turn's stream open.
                }
            }

            var metrics = chatClient?.ReadMetrics();
            var usage = chatClient?.ReadUsage();

            if (chatClient is not null
                && (chatClient.PreflightCompactionCount > 0
                    || chatClient.ContextRequestRetryCount > 0
                    || chatClient.ContextGuardDiagnostics.Count > 0))
            {
                // Per-request reasons let an operator answer "why was this exact request reduced
                // or rejected" from the session telemetry; keep the most recent bounded records.
                var diagnostics = chatClient.ContextGuardDiagnostics;
                var recent = diagnostics.Count > 6
                    ? diagnostics.Skip(diagnostics.Count - 6).ToArray()
                    : diagnostics;
                session.RecordHarnessEvent(
                    "request-context-guard",
                    $"wire-level compactions={chatClient.PreflightCompactionCount} overflow retries={chatClient.ContextRequestRetryCount}" +
                    (recent.Count > 0 ? $"; reasons: {string.Join(" | ", recent)}" : string.Empty));
            }

            if (mcpClient is not null)
            {
                try { await mcpClient.DisposeAsync(); }
                catch (Exception ex) { _log?.Invoke($"MAF MCP client disposal failed: {ex.Message}"); }
            }

            if (providerSession is not null)
            {
                try { await providerSession.DisposeAsync(); }
                catch (Exception ex) { _log?.Invoke($"MAF provider session disposal failed: {ex.Message}"); }
            }

            var providerGenerationSeconds = metrics is null
                ? (double?)null
                : metrics.ProviderGenerationDurationsMilliseconds.Sum() / 1000d;
            await _turnFinalizer.FinalizeTurnAsync(
                session, turnNumber, messageId, finish, error, firstTokenAt, ct,
                providerGenerationSeconds);

            if (metrics is not null && usage is not null)
            {
                var requestDurations = string.Join(
                    ",",
                    metrics.ProviderRequestDurationsMilliseconds.Select(value =>
                        value.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)));
                var ttft = metrics.FirstOutputLatencyMilliseconds?.ToString(
                    "F0", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a";
                var turnElapsed = Stopwatch.GetElapsedTime(turnStartedAt).TotalMilliseconds
                    .ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
                var correlation = controls?.MetricsCorrelationId is { } correlationId
                    ? $" metrics_id={correlationId:N}"
                    : string.Empty;
                _log?.Invoke(
                    $"maf metrics turn={turnNumber}{correlation} provider_requests={metrics.ProviderRequestCount} " +
                    $"ttft_ms={ttft} provider_request_ms=[{requestDurations}] " +
                    $"input_tokens={usage.InputTokenCount ?? 0} output_tokens={usage.OutputTokenCount ?? 0} " +
                    $"turn_elapsed_ms={turnElapsed}");
            }
        }
    }

    internal static string BuildToolJournalRecoveryEvidence(
        IEnumerable<NativeToolJournalEntry> journal,
        int interruptedTurnNumber)
    {
        const int maxEntries = 24;
        const int maxToolNameCharacters = 120;

        var turnEntries = journal
            .Where(entry => entry.TurnNumber == interruptedTurnNumber)
            .ToArray();
        if (turnEntries.Length == 0)
            return string.Empty;

        var omittedEntries = Math.Max(0, turnEntries.Length - maxEntries);
        var entries = turnEntries.TakeLast(maxEntries);
        var builder = new StringBuilder();
        if (omittedEntries > 0)
            builder.AppendLine($"[The {omittedEntries} oldest tool journal entries were omitted; only the most recent {maxEntries} are shown.]");
        foreach (var entry in entries)
        {
            var toolName = string.IsNullOrWhiteSpace(entry.Tool) ? "unknown_tool" : entry.Tool.Trim();
            if (toolName.Length > maxToolNameCharacters)
                toolName = toolName[..maxToolNameCharacters] + "…";

            builder.Append("- ")
                .Append(JsonSerializer.Serialize(toolName))
                .Append(": ")
                .Append(entry.IsError ? "reported an execution error" : "returned without an execution error");
            if (entry.CacheHit)
                builder.Append(" (read cache hit)");
            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }

    internal static bool IsInterruptedOrIncompleteTurn(AgentTurnStatus? status) =>
        status is { } previous
            && (!previous.Ended || previous.Finish is "aborted" or "error");

    internal static bool ShouldRecoverInterruptedTurn(
        AgentTurnStatus? previousTurnStatus,
        int lastCommittedTurnNumber,
        int interruptedTurnNumber)
        => IsInterruptedOrIncompleteTurn(previousTurnStatus)
            && lastCommittedTurnNumber < interruptedTurnNumber;

    internal static string BuildRunPrompt(
        string prompt,
        AgentTurnStatus? previousTurnStatus,
        string? interruptedUserPrompt = null,
        string? interruptedToolEvidence = null)
    {
        // Callers must also confirm that the MAF sidecar does not already contain this turn.
        if (!IsInterruptedOrIncompleteTurn(previousTurnStatus))
            return prompt;

        const int maxInterruptedPromptCharacters = 12_000;
        const string recoveryNotice =
            "The previous ProjectBeacon turn ended before its MAF session state was committed. " +
            "Some tool side effects may have occurred. When present, the journal summary below lists only tool names and recorded execution status; " +
            "arguments and result bodies are omitted. Do not blindly repeat mutating operations. Inspect the current project/worktree state, " +
            "reconcile the recorded tool activity, and only then continue the interrupted task and the current request.";

        var builder = new StringBuilder();
        builder.AppendLine(recoveryNotice);
        if (!string.IsNullOrWhiteSpace(interruptedUserPrompt))
        {
            var previousRequest = interruptedUserPrompt.Trim();
            if (previousRequest.Length > maxInterruptedPromptCharacters)
                previousRequest = previousRequest[..maxInterruptedPromptCharacters]
                    + Environment.NewLine + "[The interrupted request was truncated for recovery context.]";
            builder.AppendLine().AppendLine("## Interrupted previous request").AppendLine().AppendLine(previousRequest);
        }

        if (!string.IsNullOrWhiteSpace(interruptedToolEvidence))
            builder.AppendLine().AppendLine("## Durable tool journal summary from interrupted turn")
                .AppendLine().AppendLine(interruptedToolEvidence.Trim());

        return builder.AppendLine()
            .AppendLine("## Current user request")
            .AppendLine()
            .Append(prompt)
            .ToString();
    }

    private int? ResolveMaxOutputTokens(int? contextLimit, AgentPromptControls? controls)
    {
        var settings = _loadSettings();
        var maxOutputTokens = controls?.MaxTokens is > 0
            ? controls.MaxTokens
            : contextLimit is > 0
                ? Math.Max(512, settings.ContextResponseReserveTokens > 0
                    ? settings.ContextResponseReserveTokens
                    : contextLimit.Value / 4)
                : null;

        if (contextLimit is > 0 && maxOutputTokens is > 0)
            maxOutputTokens = Math.Clamp(maxOutputTokens.Value, 1, Math.Max(1, contextLimit.Value - 1));

        return maxOutputTokens;
    }

    private HarnessAgentOptions BuildHarnessOptions(
        NativeAgentSessionState session,
        NativeAgentProviderSession providerSession,
        AgentPromptControls? controls,
        NativeAgentToolCatalogResult toolCatalog,
        MafBeaconToolBatchFunction? toolBatch = null,
        bool forcedCompaction = false,
        int? contextLimit = null)
    {
        var maxOutputTokens = ResolveMaxOutputTokens(contextLimit, controls);

        var instructions = new StringBuilder(NativeAgentPromptCatalog.BuildSystemPrompt(session.AgentMode));
        if (!string.IsNullOrWhiteSpace(controls?.SystemPromptAddition))
            instructions.AppendLine().AppendLine().Append(controls.SystemPromptAddition.Trim());

        if (toolCatalog.Tools.Count > 0)
        {
            instructions.AppendLine().AppendLine()
                .AppendLine("## Available ProjectBeacon tools")
                .AppendLine("Use beacon_execute_tool_batch for project operations. It accepts a calls array; each entry has a name and an arguments object.")
                .AppendLine("Tools in one batch are executed under Beacon's role policy and ordering rules. Never call a tool name that is not listed below.");
            foreach (var tool in toolCatalog.Tools)
            {
                if (tool?["function"] is not JsonObject function)
                    continue;
                instructions.AppendLine()
                    .Append("- ").Append(function["name"]?.GetValue<string>() ?? "unknown")
                    .Append(": ").Append(function["description"]?.GetValue<string>() ?? "No description");
                if (function["parameters"] is JsonNode schema)
                    instructions.AppendLine().Append("  JSON schema: ").Append(schema.ToJsonString());
            }
        }

        var chatOptions = new ChatOptions
        {
            Instructions = instructions.ToString(),
            ModelId = providerSession.Model,
            Temperature = controls?.Temperature is { } temperature ? (float)temperature : null,
            MaxOutputTokens = maxOutputTokens,
            Reasoning = new ReasoningOptions
            {
                Effort = ResolveReasoningEffort(controls?.ReasoningEffort, providerSession.Model)
            },
            Tools = toolBatch is null ? null : new List<AITool> { toolBatch }
        };

        var originalTaskPrompt = controls?.HarnessAuthorization?.PipelineRole is not null
            ? ReadFirstUserPrompt(session)
            : null;

        var options = new HarnessAgentOptions
        {
            Name = "ProjectBeacon",
            Description = "ProjectBeacon workstation agent. Tools are executed by Beacon's scoped runtime.",
            HarnessInstructions =
                "Follow the ProjectBeacon system and task instructions. Plan complex work before acting. " +
                "Use the available Beacon tool batch function for every project operation. Verify changes before reporting completion. " +
                "Never claim that an operation succeeded unless its tool result confirms it.",
            ChatOptions = chatOptions,
            DisableWebSearch = true,
            DisableFileMemory = true,
            DisableAgentSkillsProvider = true,
            DisableAgentModeProvider = true,
            DisableTodoProvider = true,
            DisableToolAutoApproval = true,
            // Harness-level tracing is opt-in. Beacon's transcript, tool journal and usage
            // reporting remain the default diagnostics for this workstation-local runtime.
            DisableOpenTelemetry = true,
            MaximumIterationsPerRequest = 32
        };

#pragma warning disable MAAI001
        if (contextLimit is > 0 && maxOutputTokens is > 0)
        {
            options.MaxContextWindowTokens = contextLimit;
            options.MaxOutputTokens = maxOutputTokens;
            if (forcedCompaction || !string.IsNullOrWhiteSpace(originalTaskPrompt))
            {
                options.CompactionStrategy = new PipelineTaskPreservingCompactionStrategy(
                    contextLimit.Value,
                    maxOutputTokens.Value,
                    originalTaskPrompt,
                    forcedCompaction);
            }
        }
#pragma warning restore MAAI001

        return options;
    }

    private static string? ReadFirstUserPrompt(NativeAgentSessionState session)
    {
        lock (session.Sync)
        {
            var message = session.Messages.FirstOrDefault(item =>
                string.Equals(item["role"]?.GetValue<string>(), "user", StringComparison.OrdinalIgnoreCase));
            return message?["content"]?.GetValue<string>();
        }
    }

    private static ReasoningEffort? ResolveReasoningEffort(string? requested, string model)
    {
        var normalized = requested?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) || normalized == "default")
            return null;

        // Qwen4's llama.cpp chat template accepts low/high/xhigh. Do not send "medium"
        // to that template; use its nearest supported higher-effort setting.
        if (normalized == "medium" && model.Contains("qwen4", StringComparison.OrdinalIgnoreCase))
            normalized = "high";

        return normalized switch
        {
            "none" => ReasoningEffort.None,
            "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium,
            "high" => ReasoningEffort.High,
            "xhigh" or "extra_high" or "extra-high" => ReasoningEffort.ExtraHigh,
            _ => null
        };
    }

    public async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(
        string sessionId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var session = await _sessionStore.GetAsync(sessionId, ct);
        AgentMessagePart[] snapshot;
        lock (session.Sync)
            snapshot = session.Parts.ToArray();

        foreach (var part in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            yield return part;
        }
    }

    public async Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
    {
        var session = await _sessionStore.GetAsync(sessionId, ct);
        lock (session.Sync)
            return session.TurnStatus;
    }

    public async Task AbortAsync(string sessionId, CancellationToken ct)
    {
        var session = await _sessionStore.GetAsync(sessionId, ct);
        CancellationTokenSource? active;
        MafChatClient? activeChatClient;
        Task? activeTask;
        lock (session.Sync)
        {
            active = session.ActiveTurn;
            activeChatClient = session.ActiveChatClient;
            activeTask = session.ActiveTask;
        }

        // Cancel the provider request directly as well as the turn token. This closes the
        // MAF consumer-disposal gap: the provider must stop even if the framework does not
        // propagate cancellation through its active IChatClient enumeration.
        activeChatClient?.CancelActiveRequests();
        active?.Cancel();

        Exception? turnFailure = null;
        if (activeTask is not null)
        {
            try
            {
                await activeTask.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (
                active?.IsCancellationRequested == true && !ct.IsCancellationRequested)
            {
                // A server-requested stop is expected to cancel the active turn.
            }
            catch (Exception ex)
            {
                // Still attempt managed-service shutdown before surfacing a turn failure.
                turnFailure = ex;
            }
        }

        // A failure here must propagate: the daemon must not acknowledge cancellation
        // while any managed service may still be running.
        await _services.StopAllAsync(sessionId, ct);
        NativeCommandRunner.CleanupSession(sessionId);

        if (turnFailure is not null)
            throw new InvalidOperationException(
                "The agent turn failed while aborting; managed-service shutdown was attempted.",
                turnFailure);
    }

    public Task StopServicesAsync(string sessionId, CancellationToken ct = default)
        => _services.StopAllAsync(sessionId, ct);

    public async Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct)
    {
        var session = await _sessionStore.GetAsync(sessionId, ct);
        lock (session.Sync)
            return session.Usage;
    }

    public Task<AgentRuntimeReadiness> EnsureReadyAsync(string? workingDirectory, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(workingDirectory))
            return Task.FromResult(new AgentRuntimeReadiness(false, "A project working directory is required.", null));

        var fullPath = Path.GetFullPath(workingDirectory);
        if (!Directory.Exists(fullPath))
            return Task.FromResult(new AgentRuntimeReadiness(false, "The selected project directory does not exist.", fullPath));

        var warning = _llama.NativeToolCallingWarning();
        if (!string.IsNullOrWhiteSpace(warning))
            _log?.Invoke(warning);

        return Task.FromResult(new AgentRuntimeReadiness(true, null, fullPath, warning));
    }

    public async Task StreamTextAsync(
        string sessionId,
        Func<string, string, int, string, CancellationToken, Task> onDelta,
        CancellationToken ct)
    {
        var session = await _sessionStore.GetAsync(sessionId, ct);
        int targetTurn;
        lock (session.Sync)
            targetTurn = session.TurnNumber + 1;

        await foreach (var item in session.Deltas.Reader.ReadAllAsync(ct))
        {
            if (item.TurnNumber < targetTurn)
                continue;
            if (item.TurnNumber > targetTurn)
                return;
            if (item.IsTurnEnd)
                return;
            await onDelta(item.Kind, item.MessageId, item.Ordinal, item.Text, ct);
        }
    }

    public async Task<IReadOnlyList<AgentRuntimeForm>> ListPendingFormsAsync(string sessionId, CancellationToken ct)
    {
        var session = await _sessionStore.GetAsync(sessionId, ct);
        return session.PendingForms.Values
            .Select(pending => pending.Form)
            .OrderBy(form => form.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<bool> ReplyFormAsync(string sessionId, string formId, string answerJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(answerJson))
            return false;

        try
        {
            using var document = JsonDocument.Parse(answerJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
        }
        catch (JsonException)
        {
            return false;
        }

        var session = await _sessionStore.GetAsync(sessionId, ct);
        return session.PendingForms.TryGetValue(formId, out var pending)
            && pending.TrySetResult(answerJson);
    }

    public async Task SwitchAgentAsync(string sessionId, string agent, CancellationToken ct)
    {
        var mode = agent?.Trim().ToLowerInvariant();
        if (mode is not ("build" or "plan"))
            throw new ArgumentException("Agent mode must be 'build' or 'plan'.", nameof(agent));

        var session = await _sessionStore.GetAsync(sessionId, ct);
        lock (session.Sync)
        {
            if (session.ActiveTurn is not null)
                throw new InvalidOperationException("The agent mode cannot be changed while a response is running.");

            session.AgentMode = mode;
            if (session.Messages.Count == 0)
                session.Messages.Add(new JsonObject { ["role"] = "system" });
            session.Messages[0]["role"] = "system";
            session.Messages[0]["content"] = NativeAgentPromptCatalog.BuildSystemPrompt(mode);
        }

        await _sessionStore.PersistAsync(session, ct);
    }

    public Task<int?> ReadContextLimitAsync(string? modelId, CancellationToken ct)
    {
        var limit = _sessionStore.Sessions
            .Where(session => string.IsNullOrWhiteSpace(modelId)
                || string.Equals(session.LastModel, modelId, StringComparison.Ordinal))
            .Select(session => session.ContextLimit)
            .FirstOrDefault(value => value is > 0);
        return Task.FromResult(limit);
    }

    public Task<IReadOnlyList<AgentHarnessTelemetryEvent>> ReadHarnessEventsAsync(string sessionId, CancellationToken ct)
    {
        if (!_sessionStore.TryGetSession(sessionId, out var session) || session is null)
            return Task.FromResult<IReadOnlyList<AgentHarnessTelemetryEvent>>([]);
        return Task.FromResult<IReadOnlyList<AgentHarnessTelemetryEvent>>(
            session.ReadHarnessEvents()
                .Select(entry => new AgentHarnessTelemetryEvent(entry.Kind, entry.Message, entry.RecordedAt))
                .ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        var states = _sessionStore.Sessions.ToArray();
        var tasks = new List<Task>();

        foreach (var session in states)
        {
            MafChatClient? activeChatClient;
            lock (session.Sync)
            {
                activeChatClient = session.ActiveChatClient;
                session.ActiveTurn?.Cancel();
                if (session.ActiveTask is not null)
                    tasks.Add(session.ActiveTask);
            }
            activeChatClient?.CancelActiveRequests();
        }

        try { await Task.WhenAll(tasks); } catch { }
        foreach (var session in states)
        {
            try { await _services.StopAllAsync(session.Id, CancellationToken.None); } catch { }
            NativeCommandRunner.CleanupSession(session.Id);
            lock (session.Sync)
            {
                session.ActiveTurn?.Dispose();
                session.ActiveTurn = null;
            }
            session.Deltas.Writer.TryComplete();
        }

        await _services.DisposeAsync();
    }

    private Task<IMcpToolClient> StartMcpClientAsync(
        AgentHarnessAuthorization authorization,
        CancellationToken ct)
        => ProjectMcpToolClient.StartAsync(authorization, _log, ct);

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(MafAgentRuntime));
    }
}

/// <summary>
/// Persists the MAF-owned AgentSession separately from Beacon's stable session transcript.
/// Only fully completed MAF runs are committed to this sidecar so an interrupted function call
/// cannot be replayed as a pending MAF request after restart.
/// </summary>
internal sealed record LoadedMafSession(
    AgentSession Session,
    int LastCommittedTurnNumber);

internal static class MafSessionPersistence
{
    private const int CurrentVersion = 2;

    private sealed record PersistedMafSession(
        int Version,
        string SessionId,
        string Model,
        JsonElement Session,
        int? TurnNumber = null);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static async Task<LoadedMafSession> LoadOrCreateAsync(
        AIAgent agent,
        NativeAgentSessionState beaconSession,
        CancellationToken ct)
    {
        var path = GetPath(beaconSession);
        if (!File.Exists(path))
            return new LoadedMafSession(await agent.CreateSessionAsync(ct), LastCommittedTurnNumber: 0);

        var json = await File.ReadAllTextAsync(path, ct);
        var persisted = JsonSerializer.Deserialize<PersistedMafSession>(json, JsonOptions)
            ?? throw new InvalidDataException("Stored MAF session is invalid.");

        // Version 1 sidecars predate the turn checkpoint marker. Treat them conservatively
        // as turn 0: a persisted interrupted transcript will receive recovery context rather
        // than risk replaying an unproven completed operation.
        if (persisted.Version is not (1 or CurrentVersion)
            || !string.Equals(persisted.SessionId, beaconSession.Id, StringComparison.Ordinal)
            || (persisted.Version == CurrentVersion && persisted.TurnNumber is null))
            throw new InvalidDataException("Stored MAF session does not match the requested Beacon session.");

        var frameworkSession = await agent.DeserializeSessionAsync(persisted.Session, cancellationToken: ct);
        return new LoadedMafSession(frameworkSession, persisted.TurnNumber ?? 0);
    }

    public static async Task SaveAsync(
        AIAgent agent,
        AgentSession frameworkSession,
        NativeAgentSessionState beaconSession,
        string model,
        CancellationToken ct)
    {
        var serialized = await agent.SerializeSessionAsync(frameworkSession, cancellationToken: ct);
        var snapshot = new PersistedMafSession(
            CurrentVersion, beaconSession.Id, model, serialized, beaconSession.TurnNumber);
        var path = GetPath(beaconSession);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            await using (var stream = new FileStream(temporaryPath, fileOptions))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, ct);
                await stream.FlushAsync(ct);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporaryPath); } catch { }
            throw;
        }
    }

    private static string GetPath(NativeAgentSessionState session)
        => session.TranscriptPath + ".maf-session.json";
}
