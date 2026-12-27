using Bunit;
using ProjectBeacon.Application.Devices;
using ProjectBeacon.Domain.Entities.Devices;
using ProjectBeacon.Web.Features.Agents;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class RuntimeMetricsViewTests : BUnitRenderBase
{
    private static DeviceRuntimeMetricSampleDto Sample() => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        DateTime.UtcNow,
        12.5, 300, 40, 250, 7.5, 2, 1, 4294967296,
        3, 1, 2, 88.5,
        new Dictionary<string, long> { ["rate_limit"] = 4 },
        [new DeviceRuntimeSwitchEventDto("qwen-model", "llama-model", 12.5, "ready", new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc))]);

    [Fact]
    public void View_WithoutSample_ShowsUnavailableMarker()
    {
        var cut = Bunit.Render<RuntimeMetricsView>(parameters => parameters.Add(p => p.Sample, null));

        Assert.Contains("Source unavailable", cut.Markup);
    }

    [Fact]
    public void View_WithSample_RendersGaugesDurationsAndSwitches()
    {
        var cut = Bunit.Render<RuntimeMetricsView>(parameters => parameters.Add(p => p.Sample, Sample()));

        Assert.Contains("Runtime metrics", cut.Markup);
        Assert.Contains("Resident models", cut.Markup);
        Assert.Contains("qwen-model", cut.Markup);
        Assert.Contains("llama-model", cut.Markup);
        Assert.Contains("rate_limit 4", cut.Markup);
        Assert.Contains("7.5 ms", cut.Markup);
        Assert.Contains("4.00 GB", cut.Markup);
    }

    [Fact]
    public void Dashboard_ShowsRuntimeMetrics_ForSeededDevice()
    {
        var device = DbContext.Set<DaemonDevice>().Single();
        DbContext.DeviceRuntimeMetricSamples.Add(DeviceRuntimeMetricSample.Create(
            device.Id,
            DateTime.UtcNow,
            12.5, 300, 40, 250, 7.25, 2, 1, 4294967296,
            3, 1, 2, 88.5,
            """{"rate_limit":4}""",
            """[{"model":"qwen-model","from":"llama-model","duration_ms":12.5,"outcome":"ready","at":"2026-12-28T12:00:00.0000000Z"}]"""));
        DbContext.SaveChanges();

        var cut = Bunit.Render<ProjectBeacon.Web.Features.Dashboard.Dashboard>();

        // The dashboard load is asynchronous; the seeded sample must reach the metrics card.
        cut.WaitForState(() => cut.Markup.Contains("qwen-model"), TimeSpan.FromSeconds(10));
    }
}