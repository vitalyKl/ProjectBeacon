using Bunit;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ContextRenderTests : BUnitRenderBase
{
    [Fact]
    public void Context_GroupsSectionsCompiledBriefAndConstraintsIntoPersistentTabs()
    {
        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Context.Context>();

        Assert.Contains("context-tab-sections", cut.Markup);
        Assert.Contains("context-tab-compiled", cut.Markup);
        Assert.Contains("context-tab-constraints", cut.Markup);
        Assert.Contains("KeepPanelsAlive", cut.Markup);
        Assert.DoesNotContain("beacon-split-3", cut.Markup);
    }
}
