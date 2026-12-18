using Bunit;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Enums;
using ProjectBeacon.Web.Features.Tasks;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-01/PB-03: PipelineDialog no longer silently no-ops on empty required fields. Each
/// mode surfaces a localized inline error and keeps the dialog open instead of dismissing it.
/// </summary>
public sealed class PipelineDialogValidationTests : BUnitRenderBase
{
    private ActorContext SeededActor()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        return new ActorContext(
            ActorType.Human, user.Id, false, null, null, project.Id, org.Id, ApiTokenCapability.None);
    }

    private static SubtaskDto SampleSubtask(SubtaskStatus status = SubtaskStatus.Done) =>
        new(
            Guid.NewGuid(),
            "Do the work",
            status,
            null,
            null,
            0,
            Array.Empty<string>(),
            Array.Empty<string>(),
            DateTime.UtcNow,
            null);

    private IRenderedComponent<PipelineDialogTestHost> OpenDialog(PipelineDialogParams parameters)
    {
        var cut = Bunit.Render<PipelineDialogTestHost>(p => p.Add(x => x.Params, parameters));
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<PipelineDialog>()));
        return cut;
    }

    private static void ClickConfirm<T>(IRenderedComponent<T> fragment, string text)
        where T : IComponent =>
        fragment.FindAll("button")
            .Single(b => string.Equals(b.TextContent.Trim(), text, StringComparison.Ordinal))
            .Click();

    [Fact]
    public void CreateSubtask_EmptyInstructions_ShowsErrorAndKeepsDialogOpen()
    {
        var cut = OpenDialog(new PipelineDialogParams(
            PipelineDialogMode.CreateSubtask, DbContext.Tasks.First().Id, SeededActor()));

        ClickConfirm(cut, "Create");

        cut.WaitForAssertion(() => Assert.Contains("Enter the subtask instructions.", cut.Markup));
        Assert.Single(cut.FindComponents<PipelineDialog>());
    }

    [Fact]
    public async Task CreateSubtask_FromPlannerProfileEmptyAllowedPaths_ShowsError()
    {
        var cut = OpenDialog(new PipelineDialogParams(
            PipelineDialogMode.CreateSubtask, DbContext.Tasks.First().Id, SeededActor()));

        // "implementer" grants paths FromPlanner, which reveals the required allowed-paths field.
        var profileSelect = cut.FindComponents<MudSelect<string>>().Single();
        await cut.InvokeAsync(() => profileSelect.Instance.ValueChanged.InvokeAsync("implementer"));
        cut.WaitForAssertion(() => Assert.Contains("Allowed paths", cut.Markup));

        // Fill the instructions so only the allowed-paths rule blocks the submit.
        var instructions = cut.FindComponents<MudTextField<string>>()
            .Single(f => f.Instance.Label == "Instructions");
        await cut.InvokeAsync(() => instructions.Instance.ValueChanged.InvokeAsync("Implement the feature."));

        ClickConfirm(cut, "Create");

        cut.WaitForAssertion(() => Assert.Contains("Enter at least one allowed path.", cut.Markup));
        Assert.Single(cut.FindComponents<PipelineDialog>());
    }

    [Fact]
    public void ReportResult_EmptyFields_ShowsBothErrors()
    {
        var cut = OpenDialog(new PipelineDialogParams(
            PipelineDialogMode.ReportResult, DbContext.Tasks.First().Id, SeededActor(), SampleSubtask()));

        ClickConfirm(cut, "Confirm");

        cut.WaitForAssertion(() => Assert.Contains("Enter the diff reference.", cut.Markup));
        Assert.Contains("Enter the result summary.", cut.Markup);
        Assert.Single(cut.FindComponents<PipelineDialog>());
    }

    [Fact]
    public void FailSubtask_EmptyReason_ShowsError()
    {
        var cut = OpenDialog(new PipelineDialogParams(
            PipelineDialogMode.FailSubtask, DbContext.Tasks.First().Id, SeededActor(),
            SampleSubtask(SubtaskStatus.InProgress)));

        ClickConfirm(cut, "Confirm");

        cut.WaitForAssertion(() => Assert.Contains("Enter a reason.", cut.Markup));
        Assert.Single(cut.FindComponents<PipelineDialog>());
    }

    [Fact]
    public void ReviewReopen_EmptyFields_ShowsBothErrors()
    {
        var cut = OpenDialog(new PipelineDialogParams(
            PipelineDialogMode.ReviewReopen, DbContext.Tasks.First().Id, SeededActor(),
            Subtasks: [SampleSubtask()]));

        ClickConfirm(cut, "Confirm");

        cut.WaitForAssertion(() => Assert.Contains("Select the subtask.", cut.Markup));
        Assert.Contains("Enter a note.", cut.Markup);
        Assert.Single(cut.FindComponents<PipelineDialog>());
    }

    [Fact]
    public void ForceClose_EmptyReason_ShowsError()
    {
        var cut = OpenDialog(new PipelineDialogParams(
            PipelineDialogMode.ForceClose, DbContext.Tasks.First().Id, SeededActor()));

        ClickConfirm(cut, "Confirm");

        cut.WaitForAssertion(() => Assert.Contains("Enter a reason.", cut.Markup));
        Assert.Single(cut.FindComponents<PipelineDialog>());
    }

    [Fact]
    public async Task CreateSubtask_FilledInstructions_PassesValidationAndCreatesSubtask()
    {
        var task = DbContext.Tasks.First();
        task.StartPipeline();
        DbContext.SaveChanges();

        var cut = OpenDialog(new PipelineDialogParams(
            PipelineDialogMode.CreateSubtask, task.Id, SeededActor()));

        var instructions = cut.FindComponents<MudTextField<string>>()
            .Single(f => f.Instance.Label == "Instructions");
        await cut.InvokeAsync(() => instructions.Instance.ValueChanged.InvokeAsync("Implement the feature."));

        var before = DbContext.Subtasks.Count();
        ClickConfirm(cut, "Create");

        // Validation passes, the handler runs, and the subtask is persisted (dialog closes).
        cut.WaitForAssertion(() => Assert.Equal(before + 1, DbContext.Subtasks.Count()));
        Assert.DoesNotContain("Enter the subtask instructions.", cut.Markup);
    }
}