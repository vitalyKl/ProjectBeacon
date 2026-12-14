using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using ProjectBeacon.Web.Resources;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class SearchRenderTests : BUnitRenderBase
{
    [Fact]
    public void QueryParameterLoadsTaskResultsAndOpensTheExactTaskRoute()
    {
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");

        var cut = Bunit.RenderComponent<Features.Search.Search>(parameters => parameters
            .Add(component => component.Query, "Task One"));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Task One", cut.Markup);
            Assert.Single(cut.FindAll($"a[href='/task/{task.Id:D}']"));
        });

        cut.Find($"a[href='/task/{task.Id:D}']").Click();

        Assert.Equal($"http://localhost/task/{task.Id:D}", Bunit.Services
            .GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public void ShortQueryParameterClearsPreviouslyRenderedResults()
    {
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");
        var cut = Bunit.RenderComponent<Features.Search.Search>(parameters => parameters
            .Add(component => component.Query, "Task One"));

        cut.WaitForAssertion(() =>
            Assert.Single(cut.FindAll($"a[href='/task/{task.Id:D}']")));

        cut.SetParametersAndRender(parameters => parameters
            .Add(component => component.Query, "x"));

        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll($"a[href='/task/{task.Id:D}']"));
            var emptyMessage = Bunit.Services.GetRequiredService<IStringLocalizer<Web>>()["NoSearchResults"].Value;
            Assert.DoesNotContain(emptyMessage, cut.Markup);
        });
    }

    [Fact]
    public void QueryWithoutMatchesRendersTheExplicitEmptyState()
    {
        var cut = Bunit.RenderComponent<Features.Search.Search>(parameters => parameters
            .Add(component => component.Query, "no-matching-project-content-7f2a"));

        var emptyMessage = Bunit.Services.GetRequiredService<IStringLocalizer<Web>>()["NoSearchResults"].Value;
        cut.WaitForAssertion(() => Assert.Contains(emptyMessage, cut.Markup));
        Assert.Empty(cut.FindAll("a[href^='/task/']"));
    }
}
