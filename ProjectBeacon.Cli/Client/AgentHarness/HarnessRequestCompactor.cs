namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Text.Json.Nodes;

internal enum HarnessRequestCompactionLevel
{
    /// <summary>Non-destructive pass before sending: elide oversized older tool results, clip long assistant text.</summary>
    Preflight,

    /// <summary>First post-rejection pass: stricter elision plus dropping the oldest droppable segments.</summary>
    Aggressive,

    /// <summary>Last-resort pass: also clips user text and drops everything outside the newest tail.</summary>
    Minimal
}

/// <summary>
/// Wire-level compaction for one provider request. MAF compaction decides what the transcript
/// keeps; this operates on the exact JSON about to be sent, so a request the provider rejected
/// for context length can be shrunk and retried without rebuilding the agent. System messages
/// are never dropped or clipped, assistant tool-call groups stay whole, and the newest messages
/// are protected per level.
/// </summary>
internal static class HarnessRequestCompactor
{
    internal static ChatProviderRequest? Compact(
        ChatProviderRequest request,
        HarnessRequestCompactionLevel level,
        int targetTokens,
        HarnessTokenEstimator estimator)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(estimator);

        var messages = request.Messages.OfType<JsonObject>().Select(message => (JsonObject)message.DeepClone()).ToList();
        if (messages.Count == 0 || estimator.EstimateMessages(request.Messages, request.Tools) <= targetTokens)
            return null;

        var tailStart = TailStart(messages, level);
        var changed = false;

        var elideThreshold = level == HarnessRequestCompactionLevel.Preflight
            ? HarnessContextLimits.ElidedToolResultThreshold
            : HarnessContextLimits.AggressiveElidedToolResultThreshold;
        changed |= ElideToolResults(messages, elideThreshold, tailStart);

        changed |= ClipMessageText(messages, "assistant", HarnessContextLimits.ContextAssistantTextClipCharacters, tailStart);

        if (level == HarnessRequestCompactionLevel.Minimal)
            changed |= ClipMessageText(messages, "user", HarnessContextLimits.ContextUserMessageClipCharacters, tailStart);

        if (level != HarnessRequestCompactionLevel.Preflight)
            changed |= DropOlderSegments(messages, level, targetTokens, request.Tools, estimator);

        RemoveOrphanLeadingToolMessages(messages);

        if (!changed)
            return null;

        var compactedMessages = new JsonArray();
        foreach (var message in messages)
            compactedMessages.Add(message);

        return new ChatProviderRequest(
            request.Model,
            compactedMessages,
            request.Tools,
            request.Temperature,
            request.ReasoningEffort,
            request.MaxTokens);
    }

    private static int TailStart(List<JsonObject> messages, HarnessRequestCompactionLevel level)
    {
        var tailCount = level switch
        {
            HarnessRequestCompactionLevel.Preflight => HarnessContextLimits.ContextPreflightTailMessages,
            HarnessRequestCompactionLevel.Aggressive => HarnessContextLimits.ContextRetryAggressiveTailMessages,
            _ => HarnessContextLimits.ContextRetryMinimalTailMessages
        };
        return NativeAgentContextBuilder.FindSafeContextSplitIndex(messages, Math.Max(1, messages.Count - tailCount));
    }

    private static bool ElideToolResults(List<JsonObject> messages, int threshold, int tailStart)
    {
        var elided = false;
        for (var i = 1; i < tailStart && i < messages.Count; i++)
        {
            if (!string.Equals(Role(messages[i]), "tool", StringComparison.Ordinal))
                continue;
            if (messages[i]["content"] is not JsonValue content
                || !content.TryGetValue<string>(out var text)
                || text.Length <= threshold)
                continue;
            messages[i]["content"] =
                $"[Older tool result elided to fit the context window: {text.Length} characters. Re-run the tool if the details are needed.]";
            elided = true;
        }

        return elided;
    }

    private static bool ClipMessageText(List<JsonObject> messages, string role, int maxChars, int tailStart)
    {
        var clipped = false;
        for (var i = 1; i < tailStart && i < messages.Count; i++)
        {
            if (!string.Equals(Role(messages[i]), role, StringComparison.Ordinal))
                continue;

            clipped |= ClipStringField(messages[i], "content", maxChars);
            if (string.Equals(role, "assistant", StringComparison.Ordinal))
                clipped |= ClipStringField(messages[i], "reasoning_content", maxChars);
        }

        return clipped;
    }

    private static bool ClipStringField(JsonObject message, string field, int maxChars)
    {
        if (message[field] is not JsonValue value || !value.TryGetValue<string>(out var text) || text.Length <= maxChars)
            return false;

        message[field] = NativeAgentContextBuilder.ClipText(text, maxChars, " [clipped to fit the context window]");
        return true;
    }

    private static bool DropOlderSegments(
        List<JsonObject> messages,
        HarnessRequestCompactionLevel level,
        int targetTokens,
        JsonArray tools,
        HarnessTokenEstimator estimator)
    {
        var dropped = false;
        while (estimator.EstimateMessages(messages, tools) > targetTokens)
        {
            // The protected tail must be recomputed after every removal: stale indices would
            // start eating into the newest messages the level is supposed to preserve.
            var unit = NextDroppableUnit(messages, TailStart(messages, level));
            if (unit is null)
                break;
            messages.RemoveRange(unit.Value.Start, unit.Value.Length);
            dropped = true;
        }

        return dropped;
    }

    private static (int Start, int Length)? NextDroppableUnit(List<JsonObject> messages, int tailStart)
    {
        for (var i = 1; i < tailStart && i < messages.Count; i++)
        {
            if (string.Equals(Role(messages[i]), "system", StringComparison.Ordinal))
                continue;

            if (string.Equals(Role(messages[i]), "assistant", StringComparison.Ordinal)
                && messages[i]["tool_calls"] is JsonArray { Count: > 0 })
                return (i, ToolGroupEnd(messages, i));

            return (i, 1);
        }

        return null;
    }

    /// <summary>End index of the tool-result group owned by the assistant tool-call message at <paramref name="start"/>.</summary>
    private static int ToolGroupEnd(List<JsonObject> messages, int start)
    {
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in (JsonArray)messages[start]["tool_calls"]!)
        {
            if (call?["id"]?.GetValue<string>() is { } id)
                pending.Add(id);
        }

        var end = start + 1;
        while (end < messages.Count && string.Equals(Role(messages[end]), "tool", StringComparison.Ordinal))
        {
            var toolCallId = messages[end]["tool_call_id"]?.GetValue<string>();
            if (toolCallId is null || !pending.Remove(toolCallId))
                break;
            end++;
        }

        return end;
    }

    private static void RemoveOrphanLeadingToolMessages(List<JsonObject> messages)
    {
        for (var i = 1; i < messages.Count; i++)
        {
            if (!string.Equals(Role(messages[i]), "tool", StringComparison.Ordinal))
                break;
            messages.RemoveAt(i);
        }
    }

    private static string? Role(JsonObject message) => message["role"]?.GetValue<string>();
}