namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using ProjectBeacon.Cli.Client.AgentHarness;

#pragma warning disable MAAI001

public sealed class PipelineTaskPreservingCompactionStrategyTests
{
    [Fact]
    public async Task CompactionTruncatesOldHistoryButKeepsOriginalAndFollowUpUserRequestsInOrder()
    {
        const string taskPrompt = "Implement the assigned change and verify it with tests.";
        const string followUpPrompt = "Also cover the restart recovery path.";
        var index = CreateLongHistory(taskPrompt, followUpPrompt, includeOriginalTask: true);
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
        var index = CreateLongHistory(taskPrompt, followUpPrompt, includeOriginalTask: false);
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

    private static CompactionMessageIndex CreateLongHistory(
        string taskPrompt,
        string followUpPrompt,
        bool includeOriginalTask)
    {
        var index = new CompactionMessageIndex(new List<CompactionMessageGroup>());
        index.AddGroup(
            CompactionGroupKind.System,
            [new ChatMessage(ChatRole.System, "Stable Beacon system instructions.")]);

        var turnIndex = 1;
        index.AddGroup(
            CompactionGroupKind.User,
            [new ChatMessage(ChatRole.User, includeOriginalTask ? taskPrompt : followUpPrompt)],
            turnIndex);

        for (var item = 0; item < 19; item++)
        {
            if (includeOriginalTask && item == 9)
            {
                turnIndex++;
                index.AddGroup(
                    CompactionGroupKind.User,
                    [new ChatMessage(ChatRole.User, followUpPrompt)],
                    turnIndex);
            }

            index.AddGroup(
                CompactionGroupKind.AssistantText,
                [new ChatMessage(ChatRole.Assistant, $"history-{item:D2}: {new string('x', 600)}")],
                turnIndex);
        }

        return index;
    }
}

#pragma warning restore MAAI001
