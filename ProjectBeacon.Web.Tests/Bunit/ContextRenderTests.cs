using Bunit;
using ProjectBeacon.Domain.Entities.Context;
using ProjectBeacon.Domain.Entities.Projects;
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
    public async Task Context_EditorAndCompileTargetsHaveIndependentScopeSelectors()
    {
        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Context.Context>();
        var selectors = cut.FindComponents<MudSelect<ContextScopeType>>();
        Assert.Equal(2, selectors.Count);

        var editorScope = selectors[0];
        var compileScope = selectors[1];

        await cut.InvokeAsync(() => editorScope.Instance.ValueChanged.InvokeAsync(ContextScopeType.Repo));
        Assert.Contains("context-repo-selector", cut.Markup);
        Assert.DoesNotContain("context-path-input", cut.Markup);
        Assert.DoesNotContain("context-task-selector", cut.Markup);
        Assert.DoesNotContain("context-compile-repo-selector", cut.Markup);

        await cut.InvokeAsync(() => editorScope.Instance.ValueChanged.InvokeAsync(ContextScopeType.Task));
        Assert.Contains("context-task-selector", cut.Markup);
        Assert.DoesNotContain("context-repo-selector", cut.Markup);

        await cut.InvokeAsync(() => compileScope.Instance.ValueChanged.InvokeAsync(ContextScopeType.Path));
        Assert.Contains("context-compile-repo-selector", cut.Markup);
        Assert.Contains("context-compile-path-input", cut.Markup);
        Assert.DoesNotContain("context-compile-task-selector", cut.Markup);
        Assert.Contains("context-task-selector", cut.Markup);

        await cut.InvokeAsync(() => compileScope.Instance.ValueChanged.InvokeAsync(ContextScopeType.Task));
        Assert.DoesNotContain("context-compile-repo-selector", cut.Markup);
        Assert.DoesNotContain("context-compile-path-input", cut.Markup);
        Assert.Contains("context-compile-task-selector", cut.Markup);
        Assert.Contains("context-task-selector", cut.Markup);
    }

    [Fact]
    public async Task Context_ExistingSectionKeepsItsScopeFixedUntilNewSectionIsStarted()
    {
        var currentProject = DbContext.Projects.Single();
        var repo = Project.Create("Context scope repository", null, currentProject.OrgId);
        DbContext.Projects.Add(repo);
        var section = ContextSection.Create(
            "architecture", "Repository architecture", "Repository-specific guidance.",
            currentProject.Id, ContextScopeType.Repo, repoId: repo.Id,
            reviewState: ContextReviewState.Reviewed,
            updatedByType: "user", updatedById: DbContext.Users.Single().Id.ToString("D"));
        DbContext.ContextSections.Add(section);
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Context.Context>();
        var editorScope = cut.FindComponents<MudSelect<ContextScopeType>>()[0];
        Assert.False(editorScope.Instance.Disabled);

        await cut.InvokeAsync(async () =>
            await cut.FindAll(".beacon-section-row")
                .Single(row => row.TextContent.Contains("Repository architecture", StringComparison.Ordinal))
                .ClickAsync());

        editorScope = cut.FindComponents<MudSelect<ContextScopeType>>()[0];
        Assert.True(editorScope.Instance.Disabled);

        cut.FindAll("button").Single(button =>
            button.TextContent.Contains("New section", StringComparison.OrdinalIgnoreCase)).Click();
        editorScope = cut.FindComponents<MudSelect<ContextScopeType>>()[0];
        Assert.False(editorScope.Instance.Disabled);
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
