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


    [Fact]
    public async Task CompactionPreservesUserOrderWhenEarlierAnchorIsEvictedButLaterAnchorSurvives()
    {
        const string taskPrompt = "Implement the original task before the recovery request.";
        const string followUpPrompt = "Now verify the remaining acceptance criteria.";
        var index = new CompactionMessageIndex(new List<CompactionMessageGroup>());
        index.AddGroup(
            CompactionGroupKind.System,
            [new ChatMessage(ChatRole.System, "Stable Beacon system instructions.")]);
        index.AddGroup(
            CompactionGroupKind.User,
            [new ChatMessage(ChatRole.User, taskPrompt)],
            turnIndex: 1);

        for (var item = 0; item < 12; item++)
        {
            index.AddGroup(
                CompactionGroupKind.AssistantText,
                [new ChatMessage(ChatRole.Assistant, $"old-{item:D2}: {new string('x', 600)}")],
                turnIndex: 1);
        }

        index.AddGroup(
            CompactionGroupKind.User,
            [new ChatMessage(ChatRole.User, followUpPrompt)],
            turnIndex: 2);
        for (var item = 0; item < 4; item++)
        {
            index.AddGroup(
                CompactionGroupKind.AssistantText,
                [new ChatMessage(ChatRole.Assistant, $"recent-{item:D2}: {new string('r', 600)}")],
                turnIndex: 2);
        }

        var strategy = new PipelineTaskPreservingCompactionStrategy(1024, 128, taskPrompt);
        await strategy.CompactAsync(index, cancellationToken: TestContext.Current.CancellationToken);

        var included = index.GetIncludedMessages().ToList();
        var userPrompts = included
            .Where(message => message.Role == ChatRole.User)
            .Select(message => message.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(new[] { taskPrompt, followUpPrompt }, userPrompts);
        Assert.DoesNotContain(included, message => message.Text?.Contains("old-00", StringComparison.Ordinal) == true);
        Assert.Contains(included, message => message.Text?.Contains("recent-00", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task CompactionCollapsesOldToolCallGroupsWithoutDroppingUserRequests()
    {
        const string taskPrompt = "Implement the original task.";
        const string followUpPrompt = "Verify the final behavior.";
        var index = new CompactionMessageIndex(new List<CompactionMessageGroup>());
        index.AddGroup(
            CompactionGroupKind.System,
            [new ChatMessage(ChatRole.System, "Stable Beacon system instructions.")]);
        index.AddGroup(
            CompactionGroupKind.User,
            [new ChatMessage(ChatRole.User, taskPrompt)],
            turnIndex: 1);
        var oldToolCall = index.AddGroup(
            CompactionGroupKind.ToolCall,
            [
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("old-call", "read_file")]),
                new ChatMessage(ChatRole.Tool, new string('x', 920))
            ],
            turnIndex: 1);
        index.AddGroup(
            CompactionGroupKind.User,
            [new ChatMessage(ChatRole.User, followUpPrompt)],
            turnIndex: 2);

        var strategy = new PipelineTaskPreservingCompactionStrategy(512, 64, taskPrompt);
        var compacted = await strategy.CompactAsync(index, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.True(oldToolCall.IsExcluded);
        Assert.Equal("Collapsed by ToolResultCompactionStrategy", oldToolCall.ExcludeReason);
        var userPrompts = index.GetIncludedMessages()
            .Where(message => message.Role == ChatRole.User)
            .Select(message => message.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(new[] { taskPrompt, followUpPrompt }, userPrompts);
    }

    [Fact]
    public async Task ForcedCompactionCompactsDownToTheFloorRegardlessOfTokenEstimates()
    {
        const string taskPrompt = "Implement the assigned change and verify it with tests.";
        const string followUpPrompt = "Also cover the restart recovery path.";
        var index = CreateLongHistory(taskPrompt, followUpPrompt, includeOriginalTask: true);
        // The window is far larger than any framework token estimate for this history, so the
        // threshold-based stages would never fire. The provider still rejected the prompt, so the
        // forced retry pass must compact regardless of those estimates.
        var strategy = new PipelineTaskPreservingCompactionStrategy(1_048_576, 128, taskPrompt, forced: true);

        var compacted = await strategy.CompactAsync(index, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(compacted);
        var included = index.GetIncludedMessages().ToList();
        var userPrompts = included
            .Where(message => message.Role == ChatRole.User)
            .Select(message => message.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(new[] { taskPrompt, followUpPrompt }, userPrompts);
        Assert.DoesNotContain(included, message => message.Text?.Contains("history-", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task ForcedCompactionWithoutTaskPromptStillProtectsUserRequests()
    {
        const string followUpPrompt = "Continue with the remaining verification.";
        var index = CreateLongHistory(followUpPrompt, followUpPrompt, includeOriginalTask: false);
        // Chat retries have no pipeline task prompt; the strategy must still protect every user
        // request without rehydrating a task anchor.
        var strategy = new PipelineTaskPreservingCompactionStrategy(1_048_576, 128, null, forced: true);

        await strategy.CompactAsync(index, cancellationToken: TestContext.Current.CancellationToken);

        var included = index.GetIncludedMessages().ToList();
        var userPrompts = included
            .Where(message => message.Role == ChatRole.User)
            .Select(message => message.Text ?? string.Empty)
            .ToArray();
        Assert.Equal(new[] { followUpPrompt }, userPrompts);
        Assert.DoesNotContain(included, message => message.Text?.Contains("history-00", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task CompactionRecordsEventWhenTheFrameworkCompacts()
    {
        const string taskPrompt = "Implement the assigned change and verify it with tests.";
        var index = CreateLongHistory(taskPrompt, taskPrompt, includeOriginalTask: true);
        var events = new List<string>();
        var strategy = new PipelineTaskPreservingCompactionStrategy(1024, 128, taskPrompt, onCompaction: events.Add);

        var compacted = await strategy.CompactAsync(index, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Contains(events, message => message.Contains("context-window compaction", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompactionWithoutWorkRecordsNoEvent()
    {
        const string taskPrompt = "A short prompt that fits the window.";
        var index = new CompactionMessageIndex(new List<CompactionMessageGroup>());
        index.AddGroup(
            CompactionGroupKind.System,
            [new ChatMessage(ChatRole.System, "Stable Beacon system instructions.")]);
        index.AddGroup(
            CompactionGroupKind.User,
            [new ChatMessage(ChatRole.User, taskPrompt)],
            turnIndex: 1);
        var events = new List<string>();
        var strategy = new PipelineTaskPreservingCompactionStrategy(
            1_048_576, 128, taskPrompt, onCompaction: events.Add);

        await strategy.CompactAsync(index, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(events);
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
