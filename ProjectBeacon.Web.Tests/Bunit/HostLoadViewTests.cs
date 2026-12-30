using Bunit;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Web.Features.Agents;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class HostLoadViewTests : BUnitRenderBase
{
    [Fact]
    public void LoadedModelsDisambiguateSameNameAcrossEngines()
    {
        var status = new ModelRuntimeStatusDto(
            Available: true,
            Healthy: true,
            LoadedModel: "Muse",
            Memory: null,
            LastSwap: null,
            Error: null,
            LoadedModels:
            [
                new LoadedModelStatus("Muse", "ready", "basalt/Muse"),
                new LoadedModelStatus("Muse", "ready", "llama.cpp/Muse")
            ]);

        var cut = Bunit.Render<HostLoadView>(parameters =>
            parameters.Add(component => component.Status, status));

        Assert.Contains("Muse · Basalt", cut.Markup);
        Assert.Contains("Muse · llama.cpp", cut.Markup);
        Assert.Equal(2, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public void LegacyLoadedModelsKeepTheirOriginalName()
    {
        var status = new ModelRuntimeStatusDto(
            Available: true,
            Healthy: true,
            LoadedModel: "qwen",
            Memory: null,
            LastSwap: null,
            Error: null,
            LoadedModels: [new LoadedModelStatus("qwen", "ready")]);

        var cut = Bunit.Render<HostLoadView>(parameters =>
            parameters.Add(component => component.Status, status));

        Assert.Contains("qwen", cut.Markup);
        Assert.DoesNotContain("·", cut.Markup);
    }
}
