using Bunit;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using ProjectBeacon.Web.Features.Tasks;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-01/PB-03: TaskDialog no longer silently no-ops on an empty title. It surfaces a
/// localized inline error and keeps the dialog open; a valid title still creates the task.
/// </summary>
public sealed class TaskDialogValidationTests : BUnitRenderBase
{
    private IRenderedComponent<TaskDialogTestHost> OpenDialog(Guid projectId)
    {
        var cut = Bunit.Render<TaskDialogTestHost>(p => p.Add(x => x.ProjectId, projectId));
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<TaskDialog>()));
        return cut;
    }

    private static void ClickSave<T>(IRenderedComponent<T> fragment)
        where T : IComponent =>
        fragment.FindAll("button")
            .Single(b => string.Equals(b.TextContent.Trim(), "Save", StringComparison.Ordinal))
            .Click();

    [Fact]
    public void TaskDialog_CreateModeShowsDescriptionAndPriority()
    {
        var project = DbContext.Projects.Single();
        var cut = OpenDialog(project.Id);

        Assert.Contains("Description", cut.Markup);
        Assert.Contains("Priority", cut.Markup);
        Assert.Contains("Title", cut.Markup);
    }

    [Fact]
    public void TaskDialog_EmptyTitle_ShowsErrorAndKeepsDialogOpen()
    {
        var project = DbContext.Projects.Single();
        var cut = OpenDialog(project.Id);
        var before = DbContext.Tasks.Count();

        ClickSave(cut);

        cut.WaitForAssertion(() => Assert.Contains("Enter a title.", cut.Markup));
        Assert.Single(cut.FindComponents<TaskDialog>());
        Assert.Equal(before, DbContext.Tasks.Count());
    }

    [Fact]
    public async Task TaskDialog_ValidTitle_PassesValidationAndCreatesTask()
    {
        var project = DbContext.Projects.Single();
        var cut = OpenDialog(project.Id);

        var title = cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Title");
        await cut.InvokeAsync(() => title.Instance.ValueChanged.InvokeAsync("Ship the fix"));

        var before = DbContext.Tasks.Count();
        ClickSave(cut);

        // Validation passes, CreateTask runs, and the task is persisted (dialog closes).
        cut.WaitForAssertion(() => Assert.Equal(before + 1, DbContext.Tasks.Count()));
        Assert.DoesNotContain("Enter a title.", cut.Markup);
    }
}