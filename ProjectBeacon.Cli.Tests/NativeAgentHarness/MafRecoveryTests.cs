namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class MafRecoveryTests
{
    [Fact]
    public void IsInterruptedOrIncompleteTurn_OnlyCompletedNonErrorTurnsAreNotInterrupted()
    {
        Assert.False(MafAgentRuntime.IsInterruptedOrIncompleteTurn(null));
        Assert.False(MafAgentRuntime.IsInterruptedOrIncompleteTurn(new AgentTurnStatus(true, "stop", null)));
        Assert.False(MafAgentRuntime.IsInterruptedOrIncompleteTurn(new AgentTurnStatus(true, "length", null)));

        Assert.True(MafAgentRuntime.IsInterruptedOrIncompleteTurn(new AgentTurnStatus(false, null, null)));
        Assert.True(MafAgentRuntime.IsInterruptedOrIncompleteTurn(new AgentTurnStatus(false, "running", null)));
        Assert.True(MafAgentRuntime.IsInterruptedOrIncompleteTurn(new AgentTurnStatus(true, "aborted", "cancelled")));
        Assert.True(MafAgentRuntime.IsInterruptedOrIncompleteTurn(new AgentTurnStatus(true, "error", "provider failed")));
    }

    [Fact]
    public void ShouldRecoverInterruptedTurn_OnlyWhenTheMafCheckpointDoesNotContainIt()
    {
        var running = new AgentTurnStatus(false, null, null);
        var aborted = new AgentTurnStatus(true, "aborted", "cancelled");
        var completed = new AgentTurnStatus(true, "stop", null);

        Assert.True(MafAgentRuntime.ShouldRecoverInterruptedTurn(running, lastCommittedTurnNumber: 2, interruptedTurnNumber: 3));
        Assert.True(MafAgentRuntime.ShouldRecoverInterruptedTurn(aborted, lastCommittedTurnNumber: 2, interruptedTurnNumber: 3));
        Assert.False(MafAgentRuntime.ShouldRecoverInterruptedTurn(running, lastCommittedTurnNumber: 3, interruptedTurnNumber: 3));
        Assert.False(MafAgentRuntime.ShouldRecoverInterruptedTurn(aborted, lastCommittedTurnNumber: 3, interruptedTurnNumber: 3));
        Assert.False(MafAgentRuntime.ShouldRecoverInterruptedTurn(completed, lastCommittedTurnNumber: 1, interruptedTurnNumber: 3));
        Assert.False(MafAgentRuntime.ShouldRecoverInterruptedTurn(null, lastCommittedTurnNumber: 0, interruptedTurnNumber: 3));
    }

    [Fact]
    public void BuildToolJournalRecoveryEvidence_ContainsOnlyBoundedSanitizedEntriesFromInterruptedTurn()
    {
        var now = DateTimeOffset.UtcNow;
        var journal = new List<NativeToolJournalEntry>
        {
            Entry(6, "previous_turn_tool", "{\"secret\":\"old-argument\"}", "old result", false, false, now)
        };

        for (var index = 0; index < 26; index++)
        {
            journal.Add(Entry(
                7,
                $"tool_{index:D2}",
                $"{{\"credential\":\"argument-secret-{index}\"}}",
                $"result-secret-{index}",
                index == 25,
                index == 24,
                now.AddSeconds(index)));
        }

        journal.Add(Entry(8, "future_turn_tool", "{\"ignored\":true}", "future result", false, false, now));

        var evidence = MafAgentRuntime.BuildToolJournalRecoveryEvidence(journal, interruptedTurnNumber: 7);

        Assert.Contains("The 2 oldest tool journal entries were omitted", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("previous_turn_tool", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("future_turn_tool", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("argument-secret", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("result-secret", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("old-argument", evidence, StringComparison.Ordinal);
        Assert.Contains("tool_02", evidence, StringComparison.Ordinal);
        Assert.Contains("tool_25", evidence, StringComparison.Ordinal);
        Assert.Contains("reported an execution error", evidence, StringComparison.Ordinal);
        Assert.Contains("read cache hit", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("tool_00", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("tool_01", evidence, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildToolJournalRecoveryEvidence_TruncatesToolNamesAndReturnsEmptyForMissingTurn()
    {
        var longName = new string('x', 140);
        var entry = Entry(4, longName, "private args", "private result", false, false, DateTimeOffset.UtcNow);

        var evidence = MafAgentRuntime.BuildToolJournalRecoveryEvidence([entry], interruptedTurnNumber: 4);

        // JsonSerializer's default encoder emits non-ASCII ellipsis as the JSON escape sequence.
        Assert.Contains(new string('x', 120) + @"\u2026", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 121), evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("private args", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("private result", evidence, StringComparison.Ordinal);
        Assert.Equal(string.Empty, MafAgentRuntime.BuildToolJournalRecoveryEvidence([entry], interruptedTurnNumber: 5));
    }

    [Fact]
    public void BuildRunPrompt_PreservesCompletedTurnsAndAddsRecoveryContextOnlyForInterruptedTurns()
    {
        const string currentPrompt = "Continue with the current request.";
        const string previousPrompt = "The previous request was to update the authentication flow.";
        const string journalEvidence = "- read_file: returned without an execution error";

        var completed = MafAgentRuntime.BuildRunPrompt(
            currentPrompt,
            new AgentTurnStatus(true, "stop", null),
            previousPrompt,
            journalEvidence);
        Assert.Equal(currentPrompt, completed);

        var interrupted = MafAgentRuntime.BuildRunPrompt(
            currentPrompt,
            new AgentTurnStatus(false, null, null),
            previousPrompt,
            journalEvidence);

        Assert.Contains("previous ProjectBeacon turn ended before its MAF session state was committed", interrupted, StringComparison.Ordinal);
        Assert.Contains("## Interrupted previous request", interrupted, StringComparison.Ordinal);
        Assert.Contains(previousPrompt, interrupted, StringComparison.Ordinal);
        Assert.Contains("## Durable tool journal summary from interrupted turn", interrupted, StringComparison.Ordinal);
        Assert.Contains(journalEvidence, interrupted, StringComparison.Ordinal);
        Assert.Contains("## Current user request", interrupted, StringComparison.Ordinal);
        Assert.EndsWith(currentPrompt, interrupted, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRunPrompt_TruncatesPreviousRequestBeforeCombiningItWithTheCurrentRequest()
    {
        var previousPrompt = new string('p', 12_050);
        const string currentPrompt = "Current request.";

        var recovered = MafAgentRuntime.BuildRunPrompt(
            currentPrompt,
            new AgentTurnStatus(true, "aborted", "cancelled"),
            previousPrompt,
            null);

        Assert.Contains(new string('p', 12_000), recovered, StringComparison.Ordinal);
        Assert.Contains("The interrupted request was truncated for recovery context.", recovered, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('p', 12_001), recovered, StringComparison.Ordinal);
        Assert.EndsWith(currentPrompt, recovered, StringComparison.Ordinal);
    }

    private static NativeToolJournalEntry Entry(
        int turn,
        string tool,
        string arguments,
        string result,
        bool isError,
        bool cacheHit,
        DateTimeOffset recordedAt)
        => new(turn, tool, arguments, result, isError, cacheHit, recordedAt);
}
