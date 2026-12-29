namespace ProjectBeacon.Cli.Tests;

using System.Text.Json;

using Application.Devices;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;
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
    public async Task ProbeJson_CarriesModelRuntimeStatus_UnderTheDeviceStatusChannel()
    {
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        modelRuntime.PreferSwapModel("qwen");
        await modelRuntime.TickAsync([new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 0, [])], 8080, CancellationToken.None);

        var probeJson = WorkstationProbe.ProbeJson(modelRuntime.StatusWire(), null, null);
        var status = DeviceModelProxy.ParseProbe(probeJson);

        Assert.NotNull(status);
        Assert.True(status!.Available);
        Assert.True(status.Healthy);
        Assert.Equal("qwen", status.LoadedModel);
        Assert.NotNull(status.LoadedModels);
        Assert.Single(status.LoadedModels);
        Assert.Equal("qwen", status.LoadedModels[0].Name);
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
