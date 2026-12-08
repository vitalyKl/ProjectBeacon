namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Domain.Common;

public sealed class WorkstationProbeTests
{
    [Fact]
    public void ProbeAdvertisesPipelineStopAcknowledgementIndependentOfGit()
    {
        var probe = WorkstationProbe.ProbeJson();

        Assert.True(WorkstationCapabilities.Supports(
            probe, WorkstationCapabilities.PipelineStopAckV1));
    }
}
