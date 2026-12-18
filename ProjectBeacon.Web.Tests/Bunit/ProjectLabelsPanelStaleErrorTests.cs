using Bunit;
using MudBlazor;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Batch-4a cold-review finding applied to ProjectLabelsPanel: after a successful label save,
/// CancelLabelEdit clears the name field. Because MudForm.ValidateAsync leaves the field
/// Touched, a plain parent-side clear re-runs the required validation and re-shows
/// "Enter a label name." — the same stale-error mechanism as ProjectMembersPanel.SendInvite
/// (see InviteFieldResetMechanismTests). The panel now resets the field itself first.
/// CreateLabelHandler is pure EF, so unlike the invite flow this runs end to end under bUnit/SQLite.
/// </summary>
public sealed class ProjectLabelsPanelStaleErrorTests : BUnitRenderBase
{
    [Fact]
    public async Task SuccessfulLabelSave_DoesNotResurfaceRequiredError()
    {
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        var actor = new ActorContext(
            ActorType.Human, user.Id, false, null, null, project.Id, org.Id, ApiTokenCapability.None);
        var labelsBefore = DbContext.Labels.Count();

        var cut = Bunit.Render<Features.Projects.ProjectLabelsPanel>(parameters => parameters
            .Add(component => component.ProjectId, project.Id)
            .Add(component => component.Actor, actor)
            .Add(component => component.CanManage, true));

        cut.WaitForAssertion(() => Assert.Contains("UX", cut.Markup));

        var nameField = cut.FindComponents<MudTextField<string>>()
            .Single(f => f.Instance.Label == "Title");
        await cut.InvokeAsync(() => nameField.Instance.ValueChanged.InvokeAsync("Infra label"));

        cut.FindAll("[data-testid='label-save']").Single().Click();

        cut.WaitForAssertion(() => Assert.Equal(labelsBefore + 1, DbContext.Labels.Count()));
        cut.WaitForAssertion(() => Assert.Contains("Infra label", cut.Markup));

        // The success path clears the name field; with the field-level reset the required
        // error must not reappear under the form afterwards.
        Assert.DoesNotContain("Enter a label name.", cut.Markup);
    }
}