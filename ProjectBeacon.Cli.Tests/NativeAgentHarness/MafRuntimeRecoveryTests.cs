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

        var oversizedPrompt = new string('x', 12_100);
        var bounded = MafAgentRuntime.BuildRunPrompt("Continue.", status, oversizedPrompt);
        Assert.Contains("[The interrupted request was truncated for recovery context.]", bounded, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 12_100), bounded, StringComparison.Ordinal);
        Assert.EndsWith("Continue.", bounded, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("length")]
    [InlineData("content_filter")]
    public void BuildRunPromptLeavesCompletedTurnsUnchanged(string finish)
    {
        var status = new AgentTurnStatus(true, finish, null, "message-1");

        Assert.Equal("Continue implementing the feature.", MafAgentRuntime.BuildRunPrompt(
            "Continue implementing the feature.", status));
    }

    [Fact]
    public void BuildRunPromptDoesNotTreatAnActiveTurnAsACompletedInterruption()
    {
        var status = new AgentTurnStatus(false, null, null, "message-1");

        Assert.Equal("Continue implementing the feature.", MafAgentRuntime.BuildRunPrompt(
            "Continue implementing the feature.", status));
    }
}
