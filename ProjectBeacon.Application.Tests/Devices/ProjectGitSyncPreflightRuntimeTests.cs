namespace ProjectBeacon.Application.Tests;

using Application.Devices;

public sealed class ProjectGitSyncPreflightRuntimeTests
{
    [Theory]
    [InlineData(null, "native")]
    [InlineData("", "native")]
    [InlineData("{}", "native")]
    [InlineData("""{"agentRuntime":"native"}""", "native")]
    [InlineData("""{"agentRuntime":" MAF "}""", "maf")]
    public void ReadAgentRuntime_ReturnsSupportedRuntime(string? workstationJson, string expected)
    {
        Assert.Equal(expected, ProjectGitSyncPreflight.ReadAgentRuntime(workstationJson));
    }

    [Theory]
    [InlineData("""{"agentRuntime":"opencode"}""")]
    [InlineData("""{"agentRuntime":"native","AgentRuntime":"native"}""")]
    [InlineData("""{"agentRuntime":null}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public void ReadAgentRuntime_RejectsUnknownOrAmbiguousRuntime(string workstationJson)
    {
        Assert.Null(ProjectGitSyncPreflight.ReadAgentRuntime(workstationJson));
    }
}
