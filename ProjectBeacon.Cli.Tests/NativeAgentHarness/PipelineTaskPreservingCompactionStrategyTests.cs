namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class PipelineTaskPreservingCompactionStrategyTests
{
    [Fact]
    public async Task CompactionTruncatesOldHistoryButKeepsOriginalAndFollowUpUserRequestsInOrder()
    {
        const string taskPrompt = "Implement the assigned change and verify it with tests.";
        const string followUpPrompt = "Also cover the restart recovery path.";
        var messages = CreateLongHistory(taskPrompt, followUpPrompt, includeOriginalTask: true);
        var index = CompactionMessageIndex.Create(messages);
        var strategy = new PipelineTaskPreservingCompactionStrategy(1024, 128, taskPrompt);

        var compacted = await strategy.CompactAsync(index, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(compacted);
        var included = index.GetIncludedMessages().ToList();
        Assert.Equal(ChatRole.System, included[0].Role);
        Assert.Equal(ChatRole.User, included[1].Role);
        Assert.Equal(taskPrompt, included[1].Text);
        var userPrompts = included
            .Where(message => message.Role == ChatRole.User)
            .Select(message => message.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(new[] { taskPrompt, followUpPrompt }, userPrompts);
        Assert.DoesNotContain(included, message => message.Text?.Contains("history-00", StringComparison.Ordinal) == true);
        Assert.Contains(included, message => message.Text?.Contains("history-18", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task CompactionRehydratesOriginalTaskPromptAndPreservesLaterUserRequests()
    {
        const string taskPrompt = "Preserve the complete original task requirements.";
        const string followUpPrompt = "Continue with the remaining verification.";
        var messages = CreateLongHistory(taskPrompt, followUpPrompt, includeOriginalTask: false);
        var index = CompactionMessageIndex.Create(messages);
        var strategy = new PipelineTaskPreservingCompactionStrategy(1024, 128, taskPrompt);

        await strategy.CompactAsync(index, cancellationToken: TestContext.Current.CancellationToken);

        var included = index.GetIncludedMessages().ToList();
        Assert.Equal(ChatRole.System, included[0].Role);
        var userPrompts = included
            .Where(message => message.Role == ChatRole.User)
            .Select(message => message.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(new[] { taskPrompt, followUpPrompt }, userPrompts);
    }

    private static List<ChatMessage> CreateLongHistory(
        string taskPrompt,
        string followUpPrompt,
        bool includeOriginalTask)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "Stable Beacon system instructions.")
        };
        if (includeOriginalTask)
            messages.Add(new ChatMessage(ChatRole.User, taskPrompt));
        else
            messages.Add(new ChatMessage(ChatRole.User, followUpPrompt));

        for (var index = 0; index < 19; index++)
        {
            if (includeOriginalTask && index == 9)
                messages.Add(new ChatMessage(ChatRole.User, followUpPrompt));
            messages.Add(new ChatMessage(
                ChatRole.Assistant,
                $"history-{index:D2}: {new string('x', 600)}"));
        }

        return messages;
    }
}
