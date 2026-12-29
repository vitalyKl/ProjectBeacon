namespace ProjectBeacon.Cli.Client;

using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Common;
using Application.Runtime;

internal interface IDaemonChatSession
{
    Task<(bool Ok, string? Result, string? Error)> EnsureAsync(string cwd, string payload, CancellationToken ct);
    Task<(bool Ok, string? Result, string? Error)> PromptAsync(string cwd, string payload, CancellationToken ct);

    Task<(bool Ok, string? Result, string? Error)> PromptAsync(
        string cwd, string payload, AgentHarnessAuthorization? harnessAuthorization, CancellationToken ct)
        => PromptAsync(cwd, payload, ct);
    Task<(bool Ok, string? Result, string? Error)> AbortAsync(string payload, CancellationToken ct);
    Task<(bool Ok, string? Result, string? Error)> SwitchAgentAsync(string payload, CancellationToken ct);
    Task<(bool Ok, string? Result, string? Error)> ReplyFormAsync(string payload, CancellationToken ct);
}

internal sealed class DaemonChatSession : IDaemonChatSession, IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly ClientModelRuntime _modelRuntime;
    private readonly IDaemonAgentRuntimeGate _gate;
    private readonly IDaemonModelSync _modelSync;
    private readonly IDaemonRuntimeState _state;
    private readonly DaemonTiming _timing;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTurns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _abortRequested = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, AgentSessionWorktree> _chatWorktrees = new();
    private readonly ConcurrentDictionary<Guid, string> _chatExternalSessions = new();
    private readonly SemaphoreSlim _worktreeGate = new(1, 1);

    public DaemonChatSession(
        DaemonDependencies deps,
        IDaemonAgentRuntimeGate gate,
        IDaemonModelSync modelSync,
        IDaemonRuntimeState state,
        DaemonTiming timing)
    {
        _http = deps.Http;
        _modelRuntime = deps.ModelRuntime;
        _gate = gate;
        _modelSync = modelSync;
        _state = state;
        _timing = timing;
    }

    public async Task<(bool Ok, string? Result, string? Error)> EnsureAsync(string cwd, string payload, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(payload);
        var title = doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "Chat" : "Chat";
        return await _gate.RunExclusiveAsync(async () =>
        {
            var readiness = await _gate.EnsureReadyAsync(cwd, ct);
            if (!readiness.Ready)
                return (false, (string?)null, readiness.Error ?? "The selected agent runtime is not ready.");
            var id = await _gate.Runtime.CreateSessionAsync(title, ct);
            return (true, JsonSerializer.Serialize(new { sessionId = id, cwd = readiness.WorkingDirectory ?? Path.GetFullPath(cwd) }), (string?)null);
        }, ct);
    }

    public Task<(bool Ok, string? Result, string? Error)> PromptAsync(string cwd, string payload, CancellationToken ct)
        => PromptAsync(cwd, payload, null, ct);

    public async Task<(bool Ok, string? Result, string? Error)> PromptAsync(
        string cwd, string payload, AgentHarnessAuthorization? harnessAuthorization, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(payload);
        var externalId = doc.RootElement.TryGetProperty("externalSessionId", out var e) ? e.GetString() : null;
        var chatId = doc.RootElement.TryGetProperty("chatSessionId", out var c) ? c.GetGuid() : Guid.Empty;
        var text = doc.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() : null;
        var model = doc.RootElement.TryGetProperty("model", out var m) ? m.GetString() : null;
        var effort = doc.RootElement.TryGetProperty("reasoningEffort", out var eff) ? eff.GetString() : null;
        var agentMode = doc.RootElement.TryGetProperty("agentMode", out var mode) ? mode.GetString() : null;
        var contextLimit = doc.RootElement.TryGetProperty("contextLimit", out var limit)
            && limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out var configuredLimit) && configuredLimit > 0
                ? configuredLimit
                : (int?)null;
        // Carries the session's project so the daemon's parts/idle writes are scoped to it, not the owner's default scope.
        var projectId = doc.RootElement.TryGetProperty("projectId", out var p) && p.TryGetGuid(out var pid) ? pid : Guid.Empty;
        if (string.IsNullOrWhiteSpace(externalId) || string.IsNullOrWhiteSpace(text) || chatId == Guid.Empty)
            return (false, null, "chatSessionId, externalSessionId, and text are required.");
        _chatExternalSessions[chatId] = externalId;

        using var activeTurn = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_activeTurns.TryAdd(externalId, activeTurn))
            return (false, null, "A prompt is already running for this session.");
        try
        {
            return await _gate.RunExclusiveAsync(
                () => PromptLockedAsync(cwd, externalId, chatId, text, model, effort, agentMode, projectId, contextLimit, harnessAuthorization, activeTurn.Token),
                activeTurn.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && activeTurn.IsCancellationRequested)
        {
            return (false, null, "Chat prompt was aborted.");
        }
        finally
        {
            if (_activeTurns.TryGetValue(externalId, out var current) && ReferenceEquals(current, activeTurn))
                _activeTurns.TryRemove(externalId, out _);
            _abortRequested.TryRemove(externalId, out _);
        }
    }

    public async Task<(bool Ok, string? Result, string? Error)> AbortAsync(string payload, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(payload);
        var externalId = doc.RootElement.TryGetProperty("externalSessionId", out var e) ? e.GetString() : null;
        if (string.IsNullOrWhiteSpace(externalId))
            return (false, null, "externalSessionId is required.");

        if (_activeTurns.TryGetValue(externalId, out var activeTurn))
        {
            _abortRequested[externalId] = 0;
            activeTurn.Cancel();
        }
        await _gate.Runtime.AbortAsync(externalId, ct);
        return (true, "{}", null);
    }

    public async Task<(bool Ok, string? Result, string? Error)> SwitchAgentAsync(string payload, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(payload);
        var externalId = doc.RootElement.TryGetProperty("externalSessionId", out var e) ? e.GetString() : null;
        var agent = doc.RootElement.TryGetProperty("agent", out var a) ? a.GetString() : null;
        var chatId = doc.RootElement.TryGetProperty("chatSessionId", out var c) && c.TryGetGuid(out var cid) ? cid : Guid.Empty;
        var projectId = doc.RootElement.TryGetProperty("projectId", out var p) && p.TryGetGuid(out var pid) ? pid : Guid.Empty;
        if (string.IsNullOrWhiteSpace(externalId) || string.IsNullOrWhiteSpace(agent))
            return (false, null, "externalSessionId and agent are required.");
        try
        {
            // No gate: the switch is a plain serve HTTP call and must not wait out an active turn.
            if (_gate.Runtime is IAgentRuntimeCapabilities capabilities)
            {
                if (!capabilities.SupportsAgentSwitch)
                    throw new InvalidOperationException("Agent switching is not supported by the selected runtime.");
                await capabilities.SwitchAgentAsync(externalId, agent, ct);
            }
            else
            {
                throw new InvalidOperationException("Agent switching is not supported by the selected runtime.");
            }
            return (true, "{}", null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var error = ClipError(ex.Message);
            // Surface the failure in the chat: the agent may simply not exist in the project config.
            if (chatId != Guid.Empty)
            {
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{agent}:{error}")))[..16];
                await PostChatAsync(ApiRoutes.ChatSessionParts(chatId), new ChatPartRequest("assistant", "error", error, $"agent:{hash}"), projectId, ct);
            }
            return (false, null, error);
        }
    }

    public async Task<(bool Ok, string? Result, string? Error)> ReplyFormAsync(string payload, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(payload);
        var externalId = doc.RootElement.TryGetProperty("externalSessionId", out var e) ? e.GetString() : null;
        var formId = doc.RootElement.TryGetProperty("formId", out var f) ? f.GetString() : null;
        var answerJson = doc.RootElement.TryGetProperty("answerJson", out var ans) ? ans.GetString() : null;
        if (string.IsNullOrWhiteSpace(externalId) || string.IsNullOrWhiteSpace(formId) || string.IsNullOrWhiteSpace(answerJson))
            return (false, null, "externalSessionId, formId, and answerJson are required.");
        try
        {
            // No gate: a queued prompt turn holds it, but the model blocks on the form answer.
            bool settled;
            if (_gate.Runtime is IAgentRuntimeCapabilities capabilities)
            {
                if (!capabilities.SupportsForms)
                    throw new InvalidOperationException("Interactive forms are not supported by the selected runtime.");
                settled = await capabilities.ReplyFormAsync(externalId, formId, answerJson, ct);
            }
            else
            {
                throw new InvalidOperationException("Interactive forms are not supported by the selected runtime.");
            }
            return settled
                ? (true, "{}", null)
                : (true, JsonSerializer.Serialize(new { alreadySettled = true }), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, ClipError(ex.Message));
        }
    }

    private async Task<(bool Ok, string? Result, string? Error)> PromptLockedAsync(
        string cwd, string externalId, Guid chatId, string text, string? model, string? effort, string? agentMode,
        Guid projectId, int? configuredContextLimit, AgentHarnessAuthorization? harnessAuthorization, CancellationToken ct)
    {
        var runtime = _gate.Runtime;
        var capabilities = runtime as IAgentRuntimeCapabilities;
        var readiness = await _gate.EnsureReadyAsync(cwd, ct);
        if (!readiness.Ready)
            return (false, null, readiness.Error ?? "The selected agent runtime is not ready.");

        AgentSessionWorktree? sessionWorktree = null;
        if (harnessAuthorization is not null)
        {
            await _worktreeGate.WaitAsync(ct);
            try
            {
                if (!_chatWorktrees.TryGetValue(chatId, out sessionWorktree))
                {
                    var created = await AgentSessionWorktree.CreateAsync(
                        readiness.WorkingDirectory ?? Path.GetFullPath(cwd),
                        chatId,
                        ct);
                    if (created.Workspace is null)
                        return (false, null, created.Error ?? "Could not create an isolated chat worktree.");
                    sessionWorktree = _chatWorktrees.GetOrAdd(chatId, created.Workspace);
                    if (!ReferenceEquals(sessionWorktree, created.Workspace))
                        await created.Workspace.DisposeAsync();
                }
            }
            finally
            {
                _worktreeGate.Release();
            }
        }
        if (sessionWorktree is not null && harnessAuthorization is not null)
        {
            cwd = sessionWorktree.WorkingDirectory;
            harnessAuthorization = harnessAuthorization with
            {
                WorkingDirectory = sessionWorktree.WorkingDirectory,
                ProjectRoot = sessionWorktree.ProjectRoot,
                IsolatedWorkspace = true,
                RepositoryBaseSynced = sessionWorktree.AdvanceSnapshotBaseline
            };
        }

        if (model is not null && capabilities?.SupportsConcurrentSessions != true)
            await _modelSync.RunLockedAsync(() => _modelRuntime.EnsureModelReadyAsync(DaemonPayload.ExtractSwapName(model), ct), ct);
        // Baseline: the last assistant message before the prompt; an ended turn from an
        // earlier prompt must not close this one.
        var baselineMessageId = (await runtime.GetTurnStatusAsync(externalId, ct))?.MessageId;
        // Open the live text stream before the prompt so no delta is missed. Transcript polling remains the backstop.
        var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var streamBuffers = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        Task streamTask;
        if (capabilities is { SupportsLiveDeltas: true })
        {
            streamTask = capabilities.StreamTextAsync(externalId, StreamDeltaAsync, streamCts.Token);
        }
        else
        {
            streamTask = Task.CompletedTask;
        }

        Task StreamDeltaAsync(string kind, string messageId, int ordinal, string delta, CancellationToken streamCt)
        {
            var key = messageId + ":" + kind + ":" + ordinal;
            var body = streamBuffers.AddOrUpdate(key, delta, (_, old) => old + delta);
            return PostChatAsync(ApiRoutes.ChatSessionParts(chatId), new ChatPartRequest("assistant", kind, body, key, Complete: false), projectId, streamCt);
        }
        var normalizedEffort = string.IsNullOrWhiteSpace(effort) || string.Equals(effort, "default", StringComparison.OrdinalIgnoreCase)
            ? null
            : effort;
        var turnBudget = new ChatTurnTimeBudget(_timing.ChatMaxDuration, _timing.TimeProvider);
        var waitStateSync = new object();
        var runtimeReportedWaitState = false;
        void ReportRuntimeWaitState(bool waiting)
        {
            lock (waitStateSync)
            {
                runtimeReportedWaitState = true;
                turnBudget.SetPaused(waiting);
            }
        }
        void ReportPolledWaitState(bool waiting)
        {
            lock (waitStateSync)
            {
                // Native/MAF report exact form registration and settlement. Once that
                // source is active, polling must not override its precise transitions.
                if (!runtimeReportedWaitState)
                    turnBudget.SetPaused(waiting);
            }
        }
        var controls = new AgentPromptControls(null, normalizedEffort, null)
        {
            ContextLimit = configuredContextLimit,
            HarnessAuthorization = harnessAuthorization,
            ChatTurnRemainingSecondsProvider = turnBudget.GetRemainingSeconds,
            ChatTurnUserWaitStateChanged = ReportRuntimeWaitState
        };
        var normalizedAgentMode = agentMode?.Trim().ToLowerInvariant();
        if (normalizedAgentMode is "build" or "plan")
        {
            if (capabilities is { SupportsAgentSwitch: true })
                await capabilities.SwitchAgentAsync(externalId, normalizedAgentMode, ct);
            else
                return (false, null, $"The selected agent runtime cannot switch to {normalizedAgentMode} mode.");
        }

        // Captured before the prompt starts so runtime telemetry recorded during this turn
        // (compaction, overflow recovery) is surfaced, while earlier turns' events stay put.
        var turnStartedAt = DateTimeOffset.UtcNow;
        await runtime.SendPromptAsync(externalId, text, model, ct, controls);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var publishedSnapshots = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenForms = new HashSet<string>(StringComparer.Ordinal);
        var postedHarnessEvents = new HashSet<string>(StringComparer.Ordinal);
        var maxQuiet = Math.Max(1, (int)Math.Ceiling(_timing.ChatIdleTimeout / _timing.ChatPollInterval));
        var quiet = 0;
        var assistantParts = 0;
        var pendingUserInput = false;
        var awaitingFormContinuation = false;
        var assistantPartsAtFormResolution = 0;
        var idle = false;
        AgentTurnStatus? lastTurn = null;
        try
        {
            // The same active-time budget supplied to Native/MAF is the daemon's hard stop.
            // Poll duration and tool/API work count as active time; pending human forms pause it.
            while (!ct.IsCancellationRequested && turnBudget.HasRemaining)
            {
                var parts = await CollectPartsAsync(runtime, externalId, ct);
                var added = 0;
                foreach (var part in parts)
                {
                    if (string.Equals(part.Role, "user", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var key = part.ExternalId ?? $"{part.Role}:{part.Kind}:{part.Body}";
                    var snapshot = JsonSerializer.Serialize(new
                    {
                        part.Role,
                        part.Kind,
                        part.Body,
                        part.Tool,
                        part.ToolStatus,
                        part.ToolInput,
                        part.ToolResult,
                        part.DurationMs,
                        part.Complete
                    });
                    if (publishedSnapshots.TryGetValue(key, out var previous) && previous == snapshot)
                        continue;
                    await PostChatAsync(
                        ApiRoutes.ChatSessionParts(chatId),
                        new ChatPartRequest(
                            part.Role,
                            part.Kind,
                            part.Body,
                            part.ExternalId,
                            part.Tool,
                            part.ToolStatus,
                            part.ToolInput,
                            part.ToolResult,
                            part.DurationMs,
                            part.Complete),
                        projectId,
                        ct);
                    publishedSnapshots[key] = snapshot;
                    if (part.Complete && seen.Add(key))
                    {
                        added++;
                        if (string.Equals(part.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                            assistantParts++;
                    }
                }
                // Surface runtime context telemetry (compaction, overflow recovery) the same way
                // tool calls are shown, so a paused turn is explainable without daemon logs.
                await SurfaceHarnessEventsAsync(runtime, externalId, chatId, projectId, turnStartedAt, postedHarnessEvents, ct);
                // Surface model questions: v2 forms live outside the message list, so poll them
                // while the turn runs instead of waiting for the durable parts.
                var waitingForUser = await SurfacePendingFormsAsync(capabilities, externalId, chatId, projectId, seenForms, ct);
                ReportPolledWaitState(waitingForUser);
                if (waitingForUser)
                {
                    pendingUserInput = true;
                    awaitingFormContinuation = false;
                }
                else if (pendingUserInput)
                {
                    // The form was answered or cancelled. A previously observed Ended=true
                    // may still describe the provider's pre-answer tool-call response; wait
                    // until the runtime resumes or emits a new assistant part before accepting
                    // another terminal status.
                    pendingUserInput = false;
                    awaitingFormContinuation = true;
                    assistantPartsAtFormResolution = assistantParts;
                }
                if (harnessAuthorization is { } chatAuthorization)
                    await ReportPromptProgressAsync(chatAuthorization, waitingForUser, ct);
                quiet = waitingForUser || added > 0 ? 0 : quiet + 1;
                // The turn ends only when the last assistant message finishes without pending tool calls;
                // a tool-calls finish means the agent keeps working, so quiet polls are not idle.
                var turn = await runtime.GetTurnStatusAsync(externalId, ct);
                lastTurn = turn;
                // Fresh means a new assistant message appeared after the baseline.
                var fresh = turn is not null && turn.MessageId is not null && turn.MessageId != baselineMessageId;
                if (awaitingFormContinuation
                    && (turn is { Ended: false } || assistantParts > assistantPartsAtFormResolution))
                    awaitingFormContinuation = false;

                // A pending form is still an active tool continuation. Some runtimes report
                // the provider's tool-call response as ended while the human answer is pending.
                // After a reply, wait for evidence that the tool continuation resumed before
                // accepting a possibly stale Ended=true from the pre-answer provider response.
                if (turn is { Ended: true } && fresh && !waitingForUser && !awaitingFormContinuation)
                    idle = true;
                else if (!waitingForUser && !awaitingFormContinuation
                    && turn is null && quiet >= maxQuiet && assistantParts > 0)
                    // The quiet path must not end a turn before the first assistant part: a slow
                    // first token (model swap, context compaction) can outlast ChatIdleTimeout.
                    idle = true;
                if (idle)
                    break;
                await _timing.DelayAsync(_timing.ChatPollInterval, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Explicit ChatAbort sends the interrupt itself. Other cancellations (e.g. daemon
            // shutdown) must still interrupt the remote generation before unwinding.
            if (!_abortRequested.TryRemove(externalId, out _))
            {
                try { await runtime.AbortAsync(externalId, CancellationToken.None); } catch { }
            }
            sessionWorktree?.Preserve();
            throw;
        }
        catch
        {
            sessionWorktree?.Preserve();
            throw;
        }
        finally
        {
            streamCts.Cancel();
            try { await streamTask; } catch { }
        }
        if (idle)
        {
            if (lastTurn is { Error: not null, MessageId: not null } && lastTurn.MessageId != baselineMessageId)
                await PostErrorPartAsync(chatId, lastTurn, projectId, ct);
            _state.Log(lastTurn is { Error: not null }
                ? $"chat prompt done: {seen.Count} parts, idle with error: {ClipError(lastTurn.Error!)}"
                : $"chat prompt done: {seen.Count} parts, idle");
        }
        else
        {
            _state.Log($"chat prompt interrupted: max duration {_timing.ChatMaxDuration.TotalSeconds:0}s reached, {seen.Count} parts");
            try { await runtime.AbortAsync(externalId, CancellationToken.None); } catch { }
        }
        try
        {
            var usage = await runtime.ReadUsageAsync(externalId, ct);
            var contextLimit = configuredContextLimit is > 0
                ? configuredContextLimit
                : capabilities is not null
                    ? await capabilities.ReadContextLimitAsync(model, ct)
                    : null;
            await PostChatAsync(ApiRoutes.ChatSessionUsage(chatId), new ChatUsageReportRequest(
                usage.PromptTokens,
                usage.CompletionTokens,
                usage.AssistantMessages,
                usage.TotalCost,
                contextLimit,
                usage.GenerationSeconds), projectId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _state.Log($"chat usage report failed: {ex.Message}");
        }
        // Services belong to the chat session, not an individual prompt turn. They remain
        // available to the next user message and are stopped by ChatAbort/session reaper.

        if (sessionWorktree is not null)
        {
            if (!idle || lastTurn?.Error is not null)
            {
                sessionWorktree.Preserve();
            }
            else
            {
                var applied = await sessionWorktree.ApplyChangesAsync(ct);
                if (!applied.Success)
                {
                    sessionWorktree.Preserve();
                    return (false, null, (applied.Error ?? "Could not apply isolated chat changes.")
                        + $" Chat worktree preserved at {sessionWorktree.RecoveryPath}.");
                }
            }
        }

        await PostChatAsync(ApiRoutes.ChatSessionIdle(chatId), new EmptyRequest(), projectId, ct);
        return (true, JsonSerializer.Serialize(new
        {
            sessionId = externalId,
            interrupted = !idle,
            worktree = sessionWorktree is not null && (!idle || lastTurn?.Error is not null) ? sessionWorktree.RecoveryPath : null
        }), null);
    }

    private static string ClipError(string error) => error.Length <= 200 ? error : error[..200];

    private async Task PostErrorPartAsync(Guid chatId, AgentTurnStatus turn, Guid projectId, CancellationToken ct)
    {
        // Stable external id derived from the error text so a repeated identical error dedupes on the API.
        var body = ClipError(turn.Error!);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..16];
        await PostChatAsync(ApiRoutes.ChatSessionParts(chatId), new ChatPartRequest("assistant", "error", body, $"error:{hash}"), projectId, ct);
    }

    private async Task SurfaceHarnessEventsAsync(
        IAgentRuntime runtime, string externalId, Guid chatId, Guid projectId,
        DateTimeOffset turnStartedAt, HashSet<string> postedEvents, CancellationToken ct)
    {
        if (runtime is not IAgentHarnessTelemetry telemetry)
            return;

        IReadOnlyList<AgentHarnessTelemetryEvent> events;
        try
        {
            events = await telemetry.ReadHarnessEventsAsync(externalId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _state.Log($"chat harness telemetry poll failed: {ex.Message}");
            return;
        }

        foreach (var harnessEvent in events)
        {
            if (harnessEvent.RecordedAt < turnStartedAt)
                continue;
            // Stable id from the event identity: a repeated read of the same event dedupes
            // on the API exactly like the streamed-part snapshots do.
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{harnessEvent.Kind}|{harnessEvent.Message}|{harnessEvent.RecordedAt:O}")))[..16];
            if (!postedEvents.Add(hash))
                continue;
            await PostChatAsync(ApiRoutes.ChatSessionParts(chatId), new ChatPartRequest(
                "assistant", "tool", harnessEvent.Message, $"harness:{hash}",
                Tool: harnessEvent.Kind,
                ToolStatus: "completed",
                Complete: true), projectId, ct);
        }
    }

    private async Task<bool> SurfacePendingFormsAsync(
        IAgentRuntimeCapabilities? capabilities, string externalId, Guid chatId, Guid projectId, HashSet<string> seenForms, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<AgentRuntimeForm> forms;
            if (capabilities is { SupportsForms: true })
                forms = await capabilities.ListPendingFormsAsync(externalId, ct);
            else
                return false;

            foreach (var form in forms)
            {
                if (!seenForms.Add(form.Id))
                    continue;
                var body = JsonSerializer.Serialize(new
                {
                    id = form.Id,
                    title = form.Title,
                    description = form.Id.StartsWith("ask-user:", StringComparison.Ordinal)
                        ? form.Metadata
                        : null,
                    metadata = form.Metadata,
                    fields = JsonNode.Parse(form.FieldsJson)
                });
                await PostChatAsync(ApiRoutes.ChatSessionParts(chatId), new ChatPartRequest("assistant", "question", body, $"form:{form.Id}", Complete: true), projectId, ct);
            }
            return forms.Count > 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _state.Log($"chat form poll failed: {ex.Message}");
            return false;
        }
    }

    private async Task ReportPromptProgressAsync(
        AgentHarnessAuthorization authorization,
        bool waitingForUser,
        CancellationToken ct)
    {
        if (_http.BaseAddress is null || authorization.CommandId == Guid.Empty)
            return;

        var progressJson = waitingForUser ? "{\"forms\":[{}]}" : "{\"forms\":[]}";
        try
        {
            using var response = await _http.PostAsJsonAsync(
                ApiRoutes.CommandProgress(authorization.CommandId),
                new CommandProgressRequest(authorization.Generation, progressJson),
                ct);
            if (!response.IsSuccessStatusCode)
                _state.Log($"chat command progress report returned HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _state.Log($"chat command progress report failed: {ex.GetType().Name}");
        }
    }

    private Task PostChatAsync(string url, object body, Guid projectId, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (projectId != Guid.Empty)
            request.Headers.TryAddWithoutValidation("X-Project-Id", projectId.ToString());
        return _http.SendAsync(request, ct);
    }

    public async ValueTask DisposeAsync()
    {
        // Stop prompt loops before removing the directories that their MCP and service
        // child processes may still be using. The bounded drain avoids hanging daemon shutdown.
        foreach (var activeTurn in _activeTurns.Values)
            activeTurn.Cancel();

        for (var attempt = 0; attempt < 200 && !_activeTurns.IsEmpty; attempt++)
            await _timing.DelayAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);

        foreach (var externalId in _chatExternalSessions.Values.Distinct(StringComparer.Ordinal))
        {
            try { await _gate.Runtime.AbortAsync(externalId, CancellationToken.None); }
            catch (Exception ex) { _state.Log($"chat service cleanup failed: {ex.GetType().Name}"); }
        }

        await _worktreeGate.WaitAsync();
        try
        {
            foreach (var workspace in _chatWorktrees.Values)
            {
                try
                {
                    if (!_activeTurns.IsEmpty)
                        workspace.Preserve();
                    await workspace.DisposeAsync();
                }
                catch (Exception ex) { _state.Log($"chat worktree cleanup failed: {ex.GetType().Name}"); }
            }
            _chatWorktrees.Clear();
            _chatExternalSessions.Clear();
        }
        finally
        {
            _worktreeGate.Release();
            _worktreeGate.Dispose();
        }
    }

    private static async Task<IReadOnlyList<AgentMessagePart>> CollectPartsAsync(IAgentRuntime runtime, string sessionId, CancellationToken ct)
    {
        var parts = new List<AgentMessagePart>();
        await foreach (var part in runtime.StreamPartsAsync(sessionId, ct))
            parts.Add(part);
        return parts;
    }
}
