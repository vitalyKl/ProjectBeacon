namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class DeliveryRenderTests : BUnitRenderBase
{
    [Fact]
    public void DeliveryOverview_ProvidesNavigationToRoadmapAndProjectPolicies()
    {
        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Delivery.Delivery>();

        Assert.Contains("Delivery overview", cut.Markup);
        Assert.Contains("href=\"/roadmap\"", cut.Markup);
        Assert.Contains("href=\"/project/settings?tab=delivery\"", cut.Markup);
    }
}
