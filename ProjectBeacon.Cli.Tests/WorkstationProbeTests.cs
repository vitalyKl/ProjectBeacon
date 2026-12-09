namespace ProjectBeacon.Cli.Tests;

using System.Text.Json;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Domain.Common;

public sealed class WorkstationProbeTests
{
    [Fact]
    public void ProbeJson_ReportsTheActiveRuntimeInTheNestedAgentRuntimeContract()
    {
        var probeJson = WorkstationProbe.ProbeJson(
            agentRuntimeStatus: new
            {
                runtime = "maf",
                available = true,
                healthy = true,
                version = "1.28.0"
            });

        using var document = JsonDocument.Parse(probeJson);
        var runtime = document.RootElement.GetProperty("agentRuntime");

        Assert.Equal("maf", runtime.GetProperty("runtime").GetString());
        Assert.True(runtime.GetProperty("available").GetBoolean());
        Assert.True(runtime.GetProperty("healthy").GetBoolean());
    }

    [Fact]
    public void AdvertisedCapabilities_IncludeStopAcknowledgementWithoutGit()
    {
        var capabilities = WorkstationProbe.AdvertisedCapabilities(gitPath: null);

        Assert.Contains(WorkstationCapabilities.PipelineStopAckV1, capabilities);
        Assert.DoesNotContain(WorkstationCapabilities.GitSyncV1, capabilities);
        Assert.DoesNotContain(WorkstationCapabilities.AutoSyncV1, capabilities);
    }
}
