using Bunit;
using ProjectBeacon.Domain.Entities.Context;
using ProjectBeacon.Domain.Enums;
using MudBlazor;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ContextRenderTests : BUnitRenderBase
{
    [Fact]
    public void Context_RendersSectionsCompiledBriefAndConstraintsTabs()
    {
        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Context.Context>();

        Assert.Contains("context-tab-sections", cut.Markup);
        Assert.Contains("context-tab-compiled", cut.Markup);
        Assert.Contains("context-tab-constraints", cut.Markup);
        Assert.DoesNotContain("beacon-split-3", cut.Markup);
    }

    [Fact]
    public async Task Context_ScopeSelectorShowsOnlyTheRequiredTargetControls()
    {
        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Context.Context>();
        var selector = cut.FindComponent<MudSelect<ContextScopeType>>();

        await cut.InvokeAsync(() => selector.Instance.ValueChanged.InvokeAsync(ContextScopeType.Repo));
        Assert.Contains("context-repo-selector", cut.Markup);
        Assert.DoesNotContain("context-path-input", cut.Markup);
        Assert.DoesNotContain("context-task-selector", cut.Markup);

        await cut.InvokeAsync(() => selector.Instance.ValueChanged.InvokeAsync(ContextScopeType.Path));
        Assert.Contains("context-repo-selector", cut.Markup);
        Assert.Contains("context-path-input", cut.Markup);
        Assert.DoesNotContain("context-task-selector", cut.Markup);

        await cut.InvokeAsync(() => selector.Instance.ValueChanged.InvokeAsync(ContextScopeType.Task));
        Assert.DoesNotContain("context-repo-selector", cut.Markup);
        Assert.DoesNotContain("context-path-input", cut.Markup);
        Assert.Contains("context-task-selector", cut.Markup);

        await cut.InvokeAsync(() => selector.Instance.ValueChanged.InvokeAsync(ContextScopeType.Project));
        Assert.DoesNotContain("context-repo-selector", cut.Markup);
        Assert.DoesNotContain("context-path-input", cut.Markup);
        Assert.DoesNotContain("context-task-selector", cut.Markup);
    }

    [Fact]
    public void Context_ListsReviewStateAndLinksPendingDraftsToInbox()
    {
        var userId = DbContext.Users.Select(user => user.Id).Single();
        var projectId = DbContext.Projects.Select(project => project.Id).Single();
        var reviewed = ContextSection.Create(
            "goals", "Reviewed goals", "Approved project guidance.", projectId,
            ContextScopeType.Project, reviewState: ContextReviewState.Reviewed,
            updatedByType: "user", updatedById: userId.ToString("D"));
        var pending = ContextSection.Create(
            "architecture", "Pending architecture", "An agent draft.", projectId,
            ContextScopeType.Project, updatedByType: "agent", updatedById: "actor-1");
        DbContext.ContextSections.AddRange(reviewed, pending);
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Context.Context>();

        Assert.Contains("Reviewed", cut.Markup);
        Assert.Contains("Needs review", cut.Markup);
        Assert.Contains("context-pending-review", cut.Markup);
        Assert.Contains("Open Inbox", cut.Markup);
    }
}
