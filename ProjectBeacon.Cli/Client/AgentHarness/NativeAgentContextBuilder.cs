namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using static HarnessContextLimits;

/// <summary>
/// Builds provider context and performs bounded conversation compaction. It owns no sessions,
/// providers, tools, or command execution; persistence is supplied by the session store.
/// </summary>
internal sealed class NativeAgentContextBuilder(
    Func<WorkstationSettings> loadSettings,
    Action<string>? log,
    Func<NativeAgentSessionState, CancellationToken, Task> persistAsync)
{
    private const string CheckpointHeader = "Continuation checkpoint (internal state; preserve and follow it):";

    private readonly Func<WorkstationSettings> _loadSettings = loadSettings;
    private readonly Action<string>? _log = log;
    private readonly Func<NativeAgentSessionState, CancellationToken, Task> _persistAsync = persistAsync;

    public async Task<JsonArray> BuildMessagesAsync(
        NativeAgentSessionState session,
        string model,
        AgentPromptControls? controls,
        JsonArray tools,
        Func<ChatProviderRequest, CancellationToken, Task<string>> summarize,
        CancellationToken ct,
        bool forceCompaction = false,
        bool aggressive = false)
    {
        List<JsonObject> snapshot;
        List<NativeToolJournalEntry> toolJournal;
        int lastPromptTokens;
        int lastPromptMessageCount;
        lock (session.Sync)
        {
            snapshot = session.Messages.Select(m => (JsonObject)m.DeepClone()).ToList();
            // Keep the durable journal complete, but pass only a bounded excerpt into the
            // compaction prompt so a large number of tool results cannot defeat compaction.
            toolJournal = session.ToolJournal.TakeLast(JournalExcerptEntries)
                .Select(entry => entry with
                {
                    Result = entry.Result.Length <= JournalExcerptEntryCharacters
                        ? entry.Result
                        : entry.Result[..JournalExcerptEntryCharacters] + " [journal excerpt truncated]"
                })
                .ToList();
            lastPromptTokens = session.LastPromptTokens;
            lastPromptMessageCount = session.LastPromptMessageCount;
        }

        // Older transcripts may contain a second system message from pre-fix compaction.
        // Chat templates such as llama.cpp's Jinja templates require the system message first.
        var changed = NormalizeNonLeadingSystemMessages(snapshot);
        if (changed)
        {
            // A normalized transcript no longer matches the provider's previously reported prompt size.
            lastPromptTokens = 0;
            lastPromptMessageCount = 0;
        }
        var contextCompacted = false;
        var limit = controls?.ContextLimit is > 0 ? controls.ContextLimit.Value : session.ContextLimit.GetValueOrDefault();
        if (limit <= 0)
        {
            bool announce;
            lock (session.Sync)
            {
                announce = !session.ContextLimitWarningLogged;
                session.ContextLimitWarningLogged = true;
            }
            if (announce)
                _log?.Invoke($"native context compaction is off: no context limit is known for model '{model}'; set the context size of its model backend");

            // The provider rejected the request but no window is known to budget against, and a
            // summary model call cannot be sized safely. The deterministic fallback checkpoint
            // with a minimal retained tail is the only bounded compaction available here.
            if (forceCompaction)
            {
                var emergencyPrefixCount = controls?.HarnessAuthorization?.PipelineRole is null ? 1 : 2;
                if (snapshot.Count > emergencyPrefixCount)
                {
                    var emergencySplitAt = Math.Max(emergencyPrefixCount,
                        FindSafeContextSplitIndex(snapshot, snapshot.Count - 2));
                    var emergencyKeep = snapshot.Skip(emergencySplitAt).ToList();
                    var emergencyOld = snapshot.Skip(emergencyPrefixCount)
                        .Take(emergencySplitAt - emergencyPrefixCount).ToList();
                    if (emergencyOld.Any(m => !IsCheckpointMessage(m)))
                    {
                        var emergencyJournal = toolJournal.TakeLast(FallbackJournalEntries)
                            .Select(entry => entry with
                            {
                                Result = entry.Result.Length <= FallbackJournalEntryCharacters
                                    ? entry.Result
                                    : entry.Result[..FallbackJournalEntryCharacters] + " [fallback journal entry clipped]"
                            }).ToArray();
                        var emergencyCompacted = snapshot.Take(emergencyPrefixCount)
                            .Select(message => (JsonObject)message.DeepClone()).ToList();
                        emergencyCompacted.Add(new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = CheckpointHeader + "\n" + BuildFallbackCheckpoint(emergencyOld, emergencyJournal)
                        });
                        emergencyCompacted.AddRange(emergencyKeep);
                        snapshot = emergencyCompacted;
                        changed = true;
                        contextCompacted = true;
                        ElideOlderToolResults(snapshot, ElidedToolResultThreshold);
                        _log?.Invoke($"native context emergency compaction: no context limit is known for model '{model}'; summarized {emergencyOld.Count} messages into a deterministic fallback checkpoint");
                        session.RecordHarnessEvent("compaction-emergency",
                            $"no context limit is known for model '{model}'; compacted {emergencyOld.Count} messages into a deterministic fallback checkpoint after a provider context-length rejection");
                    }
                }
            }
        }
        else
        {
            // The tool definitions travel with every request, so they count against the window too.
            var toolTokens = EstimateToolTokens(tools) + (controls?.ChatTurnRemainingSecondsProvider is null ? 0 : 64);
            var promptTokens = EstimatePromptTokens(snapshot, toolTokens, lastPromptTokens, lastPromptMessageCount);
            var configuredReserve = Math.Max(0, _loadSettings().ContextResponseReserveTokens);
            var promptBudget = CalculatePromptBudget(limit, configuredReserve);
            if ((forceCompaction || promptTokens > promptBudget)
                && snapshot.Count > (controls?.HarnessAuthorization?.PipelineRole is null ? 3 : 4))
            {
                var protectedPrefixCount = controls?.HarnessAuthorization?.PipelineRole is null ? 1 : 2;
                // An aggressive pass follows a provider rejection: keep only the newest exchange
                // so the retry has the best chance of fitting the window it was just denied by.
                var preserve = Math.Min(aggressive ? 2 : 6, snapshot.Count - protectedPrefixCount);
                var splitAt = Math.Max(protectedPrefixCount,
                    FindSafeContextSplitIndex(snapshot, snapshot.Count - preserve));
                var keep = snapshot.Skip(splitAt).ToList();
                var old = snapshot.Skip(protectedPrefixCount).Take(splitAt - protectedPrefixCount).ToList();

                // A checkpoint that is the only thing left to compress is already as small as it gets.
                // Summarizing it again on every step would cost a model call and free nothing.
                if (old.Any(m => !IsCheckpointMessage(m)))
                {
                    _log?.Invoke($"native context compaction: about {promptTokens} of {limit} tokens used (tools about {toolTokens}, response reserve {limit - promptBudget}); summarizing {old.Count} messages");
                    var summaryInput = PrepareSummaryInput(old, limit);
                    var summaryRequest = new ChatProviderRequest(
                        model,
                        new JsonArray
                        {
                            new JsonObject
                            {
                                ["role"] = "system",
                                ["content"] = "Create a compact continuation checkpoint as a JSON object with goal (non-empty string), constraints (array), completed (array), inProgress (array), remaining (array), decisions (array), importantIdentifiers (array), importantFiles (array), toolResults (array), unresolvedQuestions (array), and nextAction (non-empty string). Preserve exact identifiers, paths, tool outcomes, errors, and user constraints. The original task is preserved verbatim outside this checkpoint; do not duplicate or paraphrase it in the checkpoint. Distinguish verified facts from assumptions. Do not invent facts. The checkpoint is internal runtime state, not a user-facing final answer."
                            },
                            new JsonObject
                            {
                                ["role"] = "user",
                                ["content"] = new JsonObject
                                {
                                    ["conversation"] = new JsonArray(summaryInput.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
                                    ["toolJournal"] = JsonSerializer.SerializeToNode(toolJournal, NativeAgentRuntimeSerialization.JsonOptions)
                                }.ToJsonString()
                            }
                        },
                        new JsonArray(),
                        controls?.Temperature,
                        "low",
                        4096);
                    var summary = new StringBuilder();
                    try
                    {
                        summary.Append(await summarize(summaryRequest, ct));
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested
                        && ex is HttpRequestException or IOException or InvalidDataException)
                    {
                        // The summary request can fail precisely because the window is already
                        // exhausted. That must not end the user's task: fall back below.
                        summary.Clear();
                        _log?.Invoke($"native context summary request failed ({ex.GetType().Name})");
                    }

                    if (!IsValidContinuationCheckpoint(summary.ToString()))
                    {
                        // A partial, malformed, or non-JSON summary is not a checkpoint. Accepting it
                        // would silently discard the history that compaction is supposed to preserve.
                        summary.Clear();
                        var fallbackJournal = toolJournal.TakeLast(FallbackJournalEntries)
                            .Select(entry => entry with
                            {
                                Result = entry.Result.Length <= FallbackJournalEntryCharacters ? entry.Result : entry.Result[..FallbackJournalEntryCharacters] + " [fallback journal entry clipped]"
                            }).ToArray();
                        summary.Append(BuildFallbackCheckpoint(old, fallbackJournal));
                        _log?.Invoke("native context compaction used a deterministic fallback checkpoint (summary was empty, truncated, or invalid)");
                        session.RecordHarnessEvent("compaction-fallback",
                            "the continuation summary was empty, truncated, or invalid; used a deterministic fallback checkpoint");
                    }

                    var compacted = snapshot.Take(protectedPrefixCount).Select(message => (JsonObject)message.DeepClone()).ToList();
                    // A continuation checkpoint is conversational context, not a second system
                    // instruction. Keeping it as a user message preserves the original task and
                    // stays compatible with providers whose chat templates allow only one leading system message.
                    compacted.Add(new JsonObject { ["role"] = "user", ["content"] = CheckpointHeader + "\n" + summary.ToString() });
                    compacted.AddRange(keep);
                    snapshot = compacted;
                    changed = true;
                    contextCompacted = true;
                    session.RecordHarnessEvent("compaction",
                        $"about {promptTokens} of {limit} tokens used; summarized {old.Count} messages and kept {keep.Count}{(aggressive ? " (aggressive pass)" : string.Empty)}");
                }

                // The retained tail can still be too large (parallel reads, big tool results). Older tool
                // results are replaced by a pointer so the next step does not immediately compact again.
                var elisionThreshold = aggressive ? AggressiveElidedToolResultThreshold : ElidedToolResultThreshold;
                if (EstimatePromptTokens(snapshot, toolTokens, 0, 0) > (int)(limit * CompactionTargetRatio)
                    && ElideOlderToolResults(snapshot, elisionThreshold) is var elided and > 0)
                {
                    changed = true;
                    contextCompacted = true;
                    session.RecordHarnessEvent("compaction-elide",
                        $"elided {elided} older tool results to fit the context window");
                }

                if (contextCompacted)
                    _log?.Invoke($"native context after compaction: about {EstimatePromptTokens(snapshot, toolTokens, 0, 0)} of {limit} tokens");
            }
        }

        if (changed)
        {
            lock (session.Sync)
            {
                session.Messages.Clear();
                session.Messages.AddRange(snapshot.Select(message => (JsonObject)message.DeepClone()));
                // The reported size described a transcript that was normalized or compacted.
                session.LastPromptTokens = 0;
                session.LastPromptMessageCount = 0;
            }
            await _persistAsync(session, ct);
        }

        if (controls?.ChatTurnRemainingSecondsProvider?.Invoke() is { } remainingSeconds)
        {
            var budgetInstruction = remainingSeconds <= 45
                ? $"CHAT TURN DEADLINE: about {remainingSeconds} seconds remain before the workstation forcibly stops this turn. Do not start new broad work. Finish the most important current action, preserve any partial result, and give the user a concise status plus the next concrete step now."
                : $"CHAT TURN BUDGET: about {remainingSeconds} seconds remain before the workstation forcibly stops this turn. Plan the remaining work to finish within this budget and leave time for a concise user-facing summary. User-input form waits are excluded from this budget.";
            var system = snapshot.FirstOrDefault(message =>
                string.Equals(message["role"]?.GetValue<string>(), "system", StringComparison.OrdinalIgnoreCase));
            if (system is null)
            {
                system = new JsonObject { ["role"] = "system", ["content"] = budgetInstruction };
                snapshot.Insert(0, system);
            }
            else
            {
                var current = system["content"] is JsonValue content && content.TryGetValue<string>(out var text)
                    ? text
                    : system["content"]?.ToJsonString() ?? string.Empty;
                system["content"] = current + Environment.NewLine + Environment.NewLine + budgetInstruction;
            }
        }

        var result = new JsonArray();
        foreach (var message in snapshot)
            result.Add(message.DeepClone());
        return result;
    }

    internal static int EstimatePromptTokens(
        IReadOnlyList<JsonObject> messages,
        int toolTokens,
        int lastPromptTokens,
        int lastPromptMessageCount)
    {
        var estimate = EstimateTokens(messages) + toolTokens;
        if (lastPromptTokens <= 0 || lastPromptMessageCount <= 0 || lastPromptMessageCount > messages.Count)
            return estimate;

        // The provider's own count for the previous request is exact; only what was added since
        // is estimated. The larger of the two wins, so a provider that under-reports (cached input)
        // can never make the budget look roomier than the estimate.
        var addedSince = lastPromptMessageCount == messages.Count
            ? 0
            : EstimateTokens(messages.Skip(lastPromptMessageCount).ToList());
        return Math.Max(estimate, lastPromptTokens + addedSince);
    }

    internal static int CalculatePromptBudget(int contextLimit, int configuredReserveTokens)
    {
        if (contextLimit <= 0)
            return 0;

        var automaticReserve = (int)Math.Ceiling(contextLimit * 0.25);
        var requestedReserve = configuredReserveTokens > 0 ? configuredReserveTokens : automaticReserve;
        // Always leave at least half of a tiny context window for the prompt itself.
        var reserve = Math.Clamp(requestedReserve, 0, contextLimit / 2);
        var ratioBudget = (int)Math.Floor(contextLimit * CompactionTriggerRatio);
        return Math.Max(1, Math.Min(ratioBudget, contextLimit - reserve));
    }

    internal static int EstimateToolTokens(JsonArray tools) =>
        tools.Count == 0 ? 0 : Math.Max(1, Encoding.UTF8.GetByteCount(tools.ToJsonString()) / 4);

    internal static bool IsCheckpointMessage(JsonObject message) =>
        (message["role"]?.GetValue<string>() is "user" or "system")
        && message["content"] is JsonValue content
        && content.TryGetValue<string>(out var text)
        && text.StartsWith(CheckpointHeader, StringComparison.Ordinal);

    private static bool NormalizeNonLeadingSystemMessages(IList<JsonObject> messages)
    {
        var changed = false;
        for (var index = 1; index < messages.Count; index++)
        {
            var message = messages[index];
            if (!string.Equals(message["role"]?.GetValue<string>(), "system", StringComparison.OrdinalIgnoreCase))
                continue;

            var content = message["content"] is JsonValue value && value.TryGetValue<string>(out var text)
                ? text
                : message["content"]?.ToJsonString() ?? string.Empty;
            message["role"] = "user";
            if (!content.StartsWith(CheckpointHeader, StringComparison.Ordinal))
                content = "Additional context preserved from an older native transcript:\n" + content;
            message["content"] = content;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Bounds what the summary request sends. The summary call must fit the same window it is
    /// relieving, so oversized entries are clipped and, as a last resort, the oldest ones dropped.
    /// Earlier checkpoints are never clipped: they are the densest history there is.
    /// </summary>
    internal static List<JsonObject> PrepareSummaryInput(IReadOnlyList<JsonObject> old, int limit)
    {
        var budget = Math.Max(SummaryInputBudgetFloorTokens, (int)(limit * SummaryInputBudgetRatio));
        var items = old.Select(m => ClipMessageForSummary(m, SummaryInputItemCharacters)).ToList();
        if (EstimateTokens(items) > budget)
            items = old.Select(m => ClipMessageForSummary(m, SummaryInputItemRetryCharacters)).ToList();
        while (items.Count > 1 && EstimateTokens(items) > budget)
        {
            var drop = items.FindIndex(m => !IsCheckpointMessage(m));
            if (drop < 0 || drop == items.Count - 1)
                break;
            items.RemoveAt(drop);
        }

        return items;
    }

    private static readonly string[] RequiredCheckpointArrayKeys =
    [
        "constraints",
        "completed",
        "inProgress",
        "remaining",
        "decisions",
        "importantIdentifiers",
        "importantFiles",
        "toolResults",
        "unresolvedQuestions"
    ];

    internal static bool IsValidContinuationCheckpoint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        try
        {
            if (JsonNode.Parse(text) is not JsonObject checkpoint)
                return false;

            var goal = checkpoint["goal"]?.GetValue<string>();
            var nextAction = checkpoint["nextAction"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(goal) || string.IsNullOrWhiteSpace(nextAction))
                return false;

            return RequiredCheckpointArrayKeys.All(key => checkpoint[key] is JsonArray);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static JsonObject ClipMessageForSummary(JsonObject message, int maxChars)
    {
        var clone = (JsonObject)message.DeepClone();
        if (IsCheckpointMessage(clone))
            return clone;

        if (clone["content"] is JsonValue content
            && content.TryGetValue<string>(out var text)
            && text.Length > maxChars)
            clone["content"] = ClipText(text, maxChars, $" [clipped from {text.Length} characters for the summary input]");

        if (clone["tool_calls"] is JsonArray calls)
        {
            foreach (var call in calls.OfType<JsonObject>())
            {
                if (call["function"] is JsonObject function
                    && function["arguments"] is JsonValue arguments
                    && arguments.TryGetValue<string>(out var argumentText)
                    && argumentText.Length > maxChars)
                    function["arguments"] = ClipText(argumentText, maxChars, " [clipped]");
            }
        }

        return clone;
    }

    internal static string ClipText(string text, int maxChars, string note)
    {
        if (text.Length <= maxChars)
            return text;
        // Never end on half of a surrogate pair: the JSON writer rejects invalid UTF-16.
        var end = maxChars > 0 && char.IsHighSurrogate(text[maxChars - 1]) ? maxChars - 1 : maxChars;
        return text[..end] + note;
    }

    /// <summary>
    /// Replaces large tool results with a pointer, except for the newest tool-call group, which the
    /// model is still reading. Returns how many results were replaced.
    /// </summary>
    internal static int ElideOlderToolResults(IList<JsonObject> messages, int threshold)
    {
        var protectedFrom = messages.Count;
        for (var i = messages.Count - 1; i >= 1; i--)
        {
            if (string.Equals(messages[i]["role"]?.GetValue<string>(), "assistant", StringComparison.Ordinal)
                && messages[i]["tool_calls"] is JsonArray { Count: > 0 })
            {
                protectedFrom = i;
                break;
            }
        }

        var elided = 0;
        for (var i = 1; i < protectedFrom; i++)
        {
            var message = messages[i];
            if (!string.Equals(message["role"]?.GetValue<string>(), "tool", StringComparison.Ordinal))
                continue;
            if (message["content"] is not JsonValue content
                || !content.TryGetValue<string>(out var text)
                || text.Length <= threshold)
                continue;
            message["content"] = $"[Older tool result elided to fit the context window: {text.Length} characters. Re-run the tool if the details are needed.]";
            elided++;
        }

        return elided;
    }

    internal static int FindSafeContextSplitIndex(IReadOnlyList<JsonObject> messages, int requestedIndex)
    {
        if (messages.Count <= 1)
            return messages.Count;

        var splitAt = Math.Clamp(requestedIndex, 1, messages.Count);
        for (var i = 1; i < messages.Count; i++)
        {
            var message = messages[i];
            if (!string.Equals(message["role"]?.GetValue<string>(), "assistant", StringComparison.Ordinal)
                || message["tool_calls"] is not JsonArray calls
                || calls.Count == 0)
                continue;

            var pendingIds = calls
                .Select(call => call?["id"]?.GetValue<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);
            var groupEnd = i + 1;
            while (groupEnd < messages.Count
                && string.Equals(messages[groupEnd]["role"]?.GetValue<string>(), "tool", StringComparison.Ordinal))
            {
                var toolCallId = messages[groupEnd]["tool_call_id"]?.GetValue<string>();
                if (toolCallId is null || !pendingIds.Remove(toolCallId))
                    break;
                groupEnd++;
            }

            // Keep the assistant tool-call message and all matching results together. If a crash
            // left the group incomplete, retain the whole unfinished group rather than sending
            // an invalid orphaned tool call to the provider after compaction.
            if (pendingIds.Count > 0 && splitAt > i && splitAt < groupEnd)
                splitAt = i;
            else if (pendingIds.Count > 0 && splitAt == i + 1)
                splitAt = i;
            else if (pendingIds.Count == 0 && splitAt > i && splitAt < groupEnd)
                splitAt = groupEnd;
        }

        return Math.Clamp(splitAt, 1, messages.Count);
    }

    private static string BuildFallbackCheckpoint(
        IReadOnlyList<JsonObject> olderMessages,
        IReadOnlyList<NativeToolJournalEntry> toolJournal)
    {
        var recentUserMessages = olderMessages
            .Where(message => string.Equals(message["role"]?.GetValue<string>(), "user", StringComparison.Ordinal)
                && !IsCheckpointMessage(message))
            .Select(message => message["content"]?.ToString() ?? "")
            .Where(content => !string.IsNullOrWhiteSpace(content))
            .TakeLast(FallbackRecentUserMessages)
            .ToArray();
        var recentAssistantNotes = olderMessages
            .Where(message => string.Equals(message["role"]?.GetValue<string>(), "assistant", StringComparison.Ordinal)
                && message["tool_calls"] is not JsonArray)
            .Select(message => message["content"]?.ToString() ?? "")
            .Where(content => !string.IsNullOrWhiteSpace(content))
            .TakeLast(FallbackRecentAssistantNotes)
            .ToArray();
        // An earlier checkpoint lives in a system message, which the user/assistant filters above skip;
        // without carrying it over, repeated fallbacks would silently discard the oldest history.
        var previousCheckpoint = olderMessages
            .Where(IsCheckpointMessage)
            .Select(message => message["content"]!.GetValue<string>()[CheckpointHeader.Length..].Trim())
            .LastOrDefault();

        return new JsonObject
        {
            ["goal"] = recentUserMessages.LastOrDefault() ?? "Continue the user's current request from the retained conversation.",
            ["previousCheckpoint"] = previousCheckpoint is null ? null : ClipText(previousCheckpoint, FallbackPreviousCheckpointCharacters, " [clipped]"),
            ["constraints"] = new JsonArray(),
            ["completed"] = JsonSerializer.SerializeToNode(recentAssistantNotes, NativeAgentRuntimeSerialization.JsonOptions),
            ["inProgress"] = new JsonArray(),
            ["remaining"] = new JsonArray(),
            ["decisions"] = new JsonArray(),
            ["importantIdentifiers"] = new JsonArray(),
            ["importantFiles"] = new JsonArray(),
            ["toolResults"] = JsonSerializer.SerializeToNode(toolJournal, NativeAgentRuntimeSerialization.JsonOptions),
            ["unresolvedQuestions"] = new JsonArray(),
            ["recentUserMessages"] = JsonSerializer.SerializeToNode(recentUserMessages, NativeAgentRuntimeSerialization.JsonOptions),
            ["nextAction"] = "Continue from the retained recent messages. Consult toolResults before repeating an operation.",
            ["fallback"] = true
        }.ToJsonString();
    }

    private static int EstimateTokens(IReadOnlyList<JsonObject> messages) =>
        Math.Max(1, Encoding.UTF8.GetByteCount(string.Join("\n", messages.Select(m => m.ToJsonString()))) / 4);

}
