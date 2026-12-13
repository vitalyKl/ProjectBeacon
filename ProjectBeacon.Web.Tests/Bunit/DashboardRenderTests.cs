using Bunit;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class DashboardRenderTests : BUnitRenderBase
{
    [Fact]
    public void Dashboard_RecentActivityUsesBrowserTimezoneMarkup()
    {
        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Dashboard.Dashboard>();

        var timestamps = cut.FindAll(".beacon-activity-row time[data-local-time]");
        Assert.NotEmpty(timestamps);
        Assert.All(timestamps, timestamp =>
            Assert.Equal("g", timestamp.GetAttribute("data-local-time-format")));
    }
}
