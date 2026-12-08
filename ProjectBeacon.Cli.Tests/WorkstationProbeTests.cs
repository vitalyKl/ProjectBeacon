namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Domain.Common;

public sealed class WorkstationProbeTests
{
    [Fact]
    public void AdvertisedCapabilities_IncludeStopAcknowledgementWithoutGit()
    {
        var capabilities = WorkstationProbe.AdvertisedCapabilities(gitPath: null);

        Assert.Contains(WorkstationCapabilities.PipelineStopAckV1, capabilities);
        Assert.DoesNotContain(WorkstationCapabilities.GitSyncV1, capabilities);
        Assert.DoesNotContain(WorkstationCapabilities.AutoSyncV1, capabilities);
    }
}
