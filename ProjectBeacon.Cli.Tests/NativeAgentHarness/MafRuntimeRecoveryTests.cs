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
