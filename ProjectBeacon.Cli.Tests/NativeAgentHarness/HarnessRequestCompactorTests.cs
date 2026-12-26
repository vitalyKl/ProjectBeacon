namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class HarnessRequestCompactorTests
{
    [Fact]
    public void ReturnsNullWhenTheRequestAlreadyFits()
    {
        var estimator = new HarnessTokenEstimator();
        var request = BuildRequest(
            Message("system", "You are Beacon."),
            Message("user", "Hi"));

        var compacted = HarnessRequestCompactor.Compact(
            request, HarnessRequestCompactionLevel.Minimal, 100_000, estimator);

        Assert.Null(compacted);
    }

    [Fact]
    public void PreflightElidesOversizedOlderToolResultsWithoutTouchingTheNewest()
    {
        var estimator = new HarnessTokenEstimator();
        var request = BuildRequest(
            Message("system", "sys"),
            Message("user", "q1"),
            ToolCall("call-old"),
            ToolResult("call-old", Repeat('o', 5000)),
            Message("user", "q2"),
            Message("assistant", "a2"),
            Message("user", "q3"),
            ToolCall("call-new"),
            ToolResult("call-new", Repeat('n', 5000)));

        var compacted = HarnessRequestCompactor.Compact(
            request, HarnessRequestCompactionLevel.Preflight, 10, estimator);

        Assert.NotNull(compacted);
        var results = ToolResults(compacted!);
        Assert.Equal(2, results.Count);
        Assert.Contains(
            "elided to fit the context window",
            results.Single(r => r["tool_call_id"]?.GetValue<string>() == "call-old")["content"]?.GetValue<string>(),
            StringComparison.Ordinal);
        Assert.Equal(
            Repeat('n', 5000),
            results.Single(r => r["tool_call_id"]?.GetValue<string>() == "call-new")["content"]?.GetValue<string>());
    }

    [Fact]
    public void PreflightClipsLongAssistantTextOutsideTheProtectedTail()
    {
        var estimator = new HarnessTokenEstimator();
        var request = BuildRequest(
            Message("system", "sys"),
            Message("user", "q1"),
            Message("assistant", Repeat('a', 3000)),
            Message("user", "q2"),
            Message("assistant", "a2"),
            Message("user", "q3"),
            Message("assistant", "a3"),
            Message("user", "q4"),
            Message("assistant", "a4"),
            Message("user", "q5"),
            Message("assistant", "a5"));

        var compacted = HarnessRequestCompactor.Compact(
            request, HarnessRequestCompactionLevel.Preflight, 10, estimator);

        Assert.NotNull(compacted);
        var assistantTexts = compacted!.Messages.OfType<JsonObject>()
            .Where(m => m["role"]?.GetValue<string>() == "assistant")
            .Select(m => m["content"]?.GetValue<string>())
            .Where(text => text is not null)
            .ToList();
        Assert.NotEmpty(assistantTexts);
        Assert.All(assistantTexts, text => Assert.True(text!.Length <= 500));
    }

    [Fact]
    public void AggressiveDroppingKeepsToolCallGroupsWhole()
    {
        var estimator = new HarnessTokenEstimator();
        var request = BuildRequest(
            Message("system", "sys"),
            Message("user", "q1"),
            ToolCall("call-1"),
            ToolResult("call-1", Repeat('r', 3000)),
            Message("assistant", Repeat('a', 3000)),
            Message("user", "q2"),
            ToolCall("call-2"),
            ToolResult("call-2", Repeat('s', 3000)),
            Message("user", "q3"),
            Message("assistant", "final answer"));

        var compacted = HarnessRequestCompactor.Compact(
            request, HarnessRequestCompactionLevel.Aggressive, 50, estimator);

        Assert.NotNull(compacted);
        var messages = compacted!.Messages.OfType<JsonObject>().ToList();
        Assert.Equal("system", messages[0]["role"]?.GetValue<string>());

        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            var role = message["role"]?.GetValue<string>();
            if (role == "assistant" && message["tool_calls"] is JsonArray calls)
            {
                foreach (var call in calls.OfType<JsonObject>())
                    if (call["id"]?.GetValue<string>() is { } id)
                        seenCallIds.Add(id);
            }

            if (role == "tool")
                Assert.Contains(message["tool_call_id"]?.GetValue<string>() ?? string.Empty, seenCallIds);
        }
    }

    [Fact]
    public void MinimalClipsOlderUserTextAndPreservesSystemAndTheTail()
    {
        var estimator = new HarnessTokenEstimator();
        var systemContent = "You are Beacon. " + Repeat('s', 3000);
        var longUser = Repeat("question ", 400);
        var request = BuildRequest(
            Message("system", systemContent),
            Message("user", longUser),
            Message("assistant", "a1"),
            Message("user", longUser),
            Message("assistant", "a2"),
            Message("user", longUser),
            Message("assistant", "a3"),
            Message("user", "keep me"),
            Message("assistant", "keep me too"));

        var compacted = HarnessRequestCompactor.Compact(
            request, HarnessRequestCompactionLevel.Minimal, 10, estimator);

        Assert.NotNull(compacted);
        var messages = compacted!.Messages.OfType<JsonObject>().ToList();

        Assert.Equal("system", messages[0]["role"]?.GetValue<string>());
        Assert.Equal(systemContent, messages[0]["content"]?.GetValue<string>());
        Assert.Equal("keep me too", messages[^1]["content"]?.GetValue<string>());
        foreach (var message in messages.Skip(1))
        {
            if (message["role"]?.GetValue<string>() != "user")
                continue;
            var content = message["content"]?.GetValue<string>();
            if (content is not null && content.Length > 300)
                Assert.Contains("clipped to fit the context window", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MinimalNeverDropsSystemMessagesEvenWhenTheTargetIsUnreachable()
    {
        var estimator = new HarnessTokenEstimator();
        var systemContent = "System instructions. " + Repeat('s', 5000);
        var request = BuildRequest(
            Message("system", systemContent),
            Message("user", "q1"),
            Message("assistant", "a1"),
            Message("user", "q2"),
            Message("assistant", "a2"));

        var compacted = HarnessRequestCompactor.Compact(
            request, HarnessRequestCompactionLevel.Minimal, 10, estimator);

        Assert.NotNull(compacted);
        var messages = compacted!.Messages.OfType<JsonObject>().ToList();
        Assert.Single(messages, m => m["role"]?.GetValue<string>() == "system");
        Assert.Equal(systemContent, messages[0]["content"]?.GetValue<string>());
    }

    private static ChatProviderRequest BuildRequest(params JsonObject[] messages) =>
        new("test-model", new JsonArray(messages.Cast<JsonNode>().ToArray()), new JsonArray());

    private static JsonObject Message(string role, string content) => new()
    {
        ["role"] = role,
        ["content"] = content
    };

    private static JsonObject ToolCall(string id) => new()
    {
        ["role"] = "assistant",
        ["tool_calls"] = new JsonArray(new JsonObject
        {
            ["id"] = id,
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = "beacon_execute_tool_batch", ["arguments"] = "{}" }
        })
    };

    private static JsonObject ToolResult(string id, string content) => new()
    {
        ["role"] = "tool",
        ["tool_call_id"] = id,
        ["content"] = content
    };

    private static List<JsonObject> ToolResults(ChatProviderRequest request) =>
        request.Messages.OfType<JsonObject>()
            .Where(m => m["role"]?.GetValue<string>() == "tool")
            .ToList();

    private static string Repeat(char value, int times) => new(value, times);

    private static string Repeat(string value, int times) => string.Concat(Enumerable.Repeat(value, times));
}