namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class MafRuntimeRecoveryTests
{
    [Theory]
    [InlineData("aborted")]
    [InlineData("error")]
    public void BuildRunPromptAddsRecoveryNoticeAfterAnIncompleteTurn(string finish)
    {
        var status = new AgentTurnStatus(true, finish, "The previous turn did not complete.", "message-1");

        var prompt = MafAgentRuntime.BuildRunPrompt("Continue implementing the feature.", status);

        Assert.Contains("previous ProjectBeacon turn ended before its MAF session state was committed", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Do not blindly repeat mutating operations", prompt, StringComparison.Ordinal);
        Assert.Contains("## Current user request", prompt, StringComparison.Ordinal);
        Assert.EndsWith("Continue implementing the feature.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRunPromptRestoresTheInterruptedUserRequestAndBoundsItsSize()
    {
        var status = new AgentTurnStatus(true, "aborted", "Interrupted.", "message-1");
        const string interrupted = "Implement the missing retry logic without replaying completed mutations.";

        var prompt = MafAgentRuntime.BuildRunPrompt(
            "Continue and verify the feature.",
            status,
            interrupted);

        Assert.Contains("## Interrupted previous request", prompt, StringComparison.Ordinal);
        Assert.Contains(interrupted, prompt, StringComparison.Ordinal);
        Assert.EndsWith("Continue and verify the feature.", prompt, StringComparison.Ordinal);

        var evidence = "- \"write_file\": returned without an execution error";
        var withEvidence = MafAgentRuntime.BuildRunPrompt(
            "Continue and verify the feature.",
            status,
            interrupted,
            evidence);
        Assert.Contains("## Durable tool journal summary from interrupted turn", withEvidence, StringComparison.Ordinal);
        Assert.Contains("write_file", withEvidence, StringComparison.Ordinal);

        var oversizedPrompt = new string('x', 12_100);
        var bounded = MafAgentRuntime.BuildRunPrompt("Continue.", status, oversizedPrompt);
        Assert.Contains("[The interrupted request was truncated for recovery context.]", bounded, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 12_100), bounded, StringComparison.Ordinal);
        Assert.EndsWith("Continue.", bounded, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildToolJournalRecoveryEvidenceIncludesOnlyInterruptedTurnMetadata()
    {
        var timestamp = DateTimeOffset.UtcNow;
        var journal = new[]
        {
            new NativeToolJournalEntry(
                3, "read_file", """{"path":"private-source.txt"}""",
                "raw file contents must not be replayed", false, true, timestamp),
            new NativeToolJournalEntry(
                4, "write_file", """{"path":"private-output.txt","content":"secret-input"}""",
                "private tool output", false, false, timestamp),
            new NativeToolJournalEntry(
                4, "run_command", """{"argv":["deploy","--token","secret-token"]}""",
                "token=secret-token", true, false, timestamp)
        };

        var evidence = MafAgentRuntime.BuildToolJournalRecoveryEvidence(journal, interruptedTurnNumber: 4);

        Assert.Contains("write_file", evidence, StringComparison.Ordinal);
        Assert.Contains("run_command", evidence, StringComparison.Ordinal);
        Assert.Contains("reported an execution error", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("read_file", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("private-output.txt", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-input", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("private tool output", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", evidence, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildToolJournalRecoveryEvidenceReportsWhenOlderEntriesWereOmitted()
    {
        var timestamp = DateTimeOffset.UtcNow;
        var journal = Enumerable.Range(1, 30)
            .Select(index => new NativeToolJournalEntry(
                5, $"tool_{index}", "{}", "result", false, false, timestamp))
            .ToArray();

        var evidence = MafAgentRuntime.BuildToolJournalRecoveryEvidence(journal, interruptedTurnNumber: 5);

        Assert.Contains("6 oldest tool journal entries were omitted", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("\"tool_1\"", evidence, StringComparison.Ordinal);
        Assert.Contains("tool_30", evidence, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("length")]
    [InlineData("content_filter")]
    public void BuildRunPromptLeavesCompletedTurnsUnchanged(string finish)
    {
        var status = new AgentTurnStatus(true, finish, null, "message-1");

        Assert.Equal("Continue implementing the feature.", MafAgentRuntime.BuildRunPrompt(
            "Continue implementing the feature.", status,
            "An old interrupted request.",
            "- write_file: returned without an execution error"));
    }

    [Fact]
    public void BuildRunPromptTreatsAnUnfinishedPersistedTurnAsInterruptedAfterRestart()
    {
        // SendPromptAsync has already verified that no in-memory turn is active.
        // An unended status loaded from disk therefore indicates a process interruption.
        var status = new AgentTurnStatus(false, null, null, "message-1");
        const string previousRequest = "Apply the schema migration and verify the database.";
        const string toolEvidence = "- \\"run_command\\": returned without an execution error";

        var prompt = MafAgentRuntime.BuildRunPrompt(
            "Continue safely.",
            status,
            previousRequest,
            toolEvidence);

        Assert.Contains("previous ProjectBeacon turn ended before its MAF session state was committed",
            prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("## Interrupted previous request", prompt, StringComparison.Ordinal);
        Assert.Contains(previousRequest, prompt, StringComparison.Ordinal);
        Assert.Contains("## Durable tool journal summary from interrupted turn", prompt, StringComparison.Ordinal);
        Assert.Contains("run_command", prompt, StringComparison.Ordinal);
        Assert.EndsWith("Continue safely.", prompt, StringComparison.Ordinal);
    }
}
