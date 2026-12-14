using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using ProjectBeacon.Web.Features.Search;
using WebResource = ProjectBeacon.Web.Resources.Web;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class SearchRenderTests : BUnitRenderBase
{
    [Fact]
    public void QueryParameterLoadsTaskResultsWithTheExactTaskRoute()
    {
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/search?q=Task%20One");

        var cut = Bunit.RenderComponent<Search>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Task One", cut.Markup);
            Assert.Single(cut.FindAll($"a[href='/task/{task.Id:D}']"));
        });

    }

    [Fact]
    public void ShortQueryParameterClearsPreviouslyRenderedResults()
    {
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/search?q=Task%20One");
        var cut = Bunit.RenderComponent<Search>();

        cut.WaitForAssertion(() =>
            Assert.Single(cut.FindAll($"a[href='/task/{task.Id:D}']")));

        navigation.NavigateTo("/search?q=x");

        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll($"a[href='/task/{task.Id:D}']"));
            var emptyMessage = Bunit.Services.GetRequiredService<IStringLocalizer<WebResource>>()["NoSearchResults"].Value;
            Assert.DoesNotContain(emptyMessage, cut.Markup);
        });
    }

    [Fact]
    public void QueryWithoutMatchesRendersTheExplicitEmptyState()
    {
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/search?q=no-matching-project-content-7f2a");

        var cut = Bunit.RenderComponent<Search>();

        var emptyMessage = Bunit.Services.GetRequiredService<IStringLocalizer<WebResource>>()["NoSearchResults"].Value;
        cut.WaitForAssertion(() => Assert.Contains(emptyMessage, cut.Markup));
        Assert.Empty(cut.FindAll("a[href^='/task/']"));
    }
}
