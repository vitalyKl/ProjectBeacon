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
    [InlineData(null, "native")]
    [InlineData("", "native")]
    [InlineData("{}", "native")]
    [InlineData("""{"agentRuntime":{"runtime":"native"}}""", "native")]
    [InlineData("""{"agentRuntime":{"runtime":" MAF "}}""", "maf")]
    public void ReadActiveAgentRuntime_ReturnsSupportedRuntime(string? probeJson, string expected)
    {
        Assert.Equal(expected, ProjectGitSyncPreflight.ReadActiveAgentRuntime(probeJson));
    }

    [Theory]
    [InlineData("""{"agentRuntime":"maf"}""")]
    [InlineData("""{"agentRuntime":{"runtime":"opencode"}}""")]
    [InlineData("""{"agentRuntime":{"runtime":"native","Runtime":"maf"}}""")]
    [InlineData("""{"agentRuntime":{"available":true}}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public void ReadActiveAgentRuntime_RejectsUnknownOrAmbiguousStatus(string probeJson)
    {
        Assert.Null(ProjectGitSyncPreflight.ReadActiveAgentRuntime(probeJson));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("{}", true)]
    [InlineData("""{"capabilities":["git-sync-v1"]}""", true)]
    [InlineData("""{"agentRuntime":{"runtime":"native"}}""", true)]
    [InlineData("""{"agentRuntime":{"runtime":"native","available":true}}""", true)]
    [InlineData("""{"agentRuntime":{"runtime":"native","healthy":true}}""", true)]
    [InlineData("""{"agentRuntime":{"runtime":"maf"}}""", false)]
    [InlineData("""{"agentRuntime":{"runtime":"maf","available":true}}""", false)]
    [InlineData("""{"agentRuntime":{"runtime":"maf","healthy":true}}""", false)]
    [InlineData("""{"agentRuntime":{"runtime":"maf","available":true,"healthy":true}}""", true)]
    [InlineData("""{"agentRuntime":{"runtime":"maf","available":false,"healthy":true}}""", false)]
    [InlineData("""{"agentRuntime":{"runtime":"maf","available":true,"healthy":false}}""", false)]
    [InlineData("""{"agentRuntime":{"runtime":"maf","available":"true"}}""", false)]
    [InlineData("""{"agentRuntime":{"runtime":"maf","Healthy":true,"healthy":true}}""", false)]
    [InlineData("[]", false)]
    [InlineData("{", false)]
    public void IsActiveAgentRuntimeReady_PreservesLegacyDefaultsAndRejectsUnreadyOrMalformedStatus(
        string? probeJson,
        bool expected)
    {
        Assert.Equal(expected, ProjectGitSyncPreflight.IsActiveAgentRuntimeReady(probeJson));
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
