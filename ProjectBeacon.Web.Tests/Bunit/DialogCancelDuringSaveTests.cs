using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Entities.Devices;
using ProjectBeacon.Domain.Enums;
using ProjectBeacon.Web.Features.Agents;
using ProjectBeacon.Web.Features.Tasks;
using System.Security.Claims;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-09: dialogs with an in-flight save must not be dismissable through Cancel.
/// TaskDialog and PipelineDialog saves are held mid-flight with a gate (the authentication
/// provider for TaskDialog, IAuthorizationService for PipelineDialog, which never touches
/// auth), then the tests assert that Cancel is disabled in the markup, that a Cancel click
/// cannot close the dialog, and that the save still completes with an Ok result.
/// BackendDialog's save path is pure EF with no injectable blocking point, so it is covered
/// structurally (PB-07 body wrapper) instead of mid-save.
/// </summary>
public sealed class DialogCancelDuringSaveTests : BUnitRenderBase
{
    private static void ClickButton<T>(IRenderedComponent<T> fragment, string text)
        where T : IComponent =>
        fragment.FindAll("button")
            .Single(b => string.Equals(b.TextContent.Trim(), text, StringComparison.Ordinal))
            .Click();

    /// <summary>
    /// The host assigns the reference when ShowAsync completes, which can lag the dialog's
    /// first render by one dispatcher continuation; wait for it before reading.
    /// </summary>
    private static IDialogReference WaitForReference(
        IRenderedComponent<TaskDialogTestHost> cut)
    {
        cut.WaitForAssertion(() => Assert.NotNull(cut.Instance.Reference));
        return cut.Instance.Reference!;
    }

    private static IDialogReference WaitForReference(
        IRenderedComponent<PipelineDialogTestHost> cut)
    {
        cut.WaitForAssertion(() => Assert.NotNull(cut.Instance.Reference));
        return cut.Instance.Reference!;
    }

    /// <summary>
    /// Replaces the authentication provider with a gate. Registered after the base provider,
    /// so the last registration wins for the abstract AuthenticationStateProvider.
    /// </summary>
    private GatedAuthenticationStateProvider UseGatedAuth()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Login),
            new Claim("isAdmin", "false"),
            new Claim("project_id", project.Id.ToString()),
            new Claim("org_id", org.Id.ToString())
        ], "TestAuth"));
        var gate = new GatedAuthenticationStateProvider(principal);
        Bunit.Services.AddSingleton<AuthenticationStateProvider>(gate);
        return gate;
    }

    private GatedAuthorizationService UseGatedAuthorization()
    {
        var gated = new GatedAuthorizationService();
        Bunit.Services.AddSingleton<IAuthorizationService>(gated);
        return gated;
    }

    private ActorContext SeededActor()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        return new ActorContext(
            ActorType.Human, user.Id, false, null, null, project.Id, org.Id, ApiTokenCapability.None);
    }

    [Fact]
    public void TaskDialog_SaveInFlight_DisablesAndGuardsCancelButton()
    {
        var project = DbContext.Projects.Single();
        var gate = UseGatedAuth();
        var cut = Bunit.Render<TaskDialogTestHost>(p => p.Add(x => x.ProjectId, project.Id));
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<TaskDialog>()));
        var reference = WaitForReference(cut);

        var title = cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Title");
        cut.InvokeAsync(() => title.Instance.ValueChanged.InvokeAsync("Ship the fix"));

        var tasksBefore = DbContext.Tasks.Count();
        gate.ArmBlocking();
        ClickButton(cut, "Save"); // blocks on the gated auth call; _saving is true
        ClickButton(cut, "Cancel"); // markup not yet re-rendered; the Cancel guard must hold

        // Force a render so the _saving state reaches the markup.
        cut.Render(p => p.Add(x => x.ProjectId, project.Id));
        var cancel = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel");
        Assert.True(cancel.HasAttribute("disabled"));
        Assert.Single(cut.FindComponents<TaskDialog>()); // the guard kept it open

        gate.Release();
        cut.WaitForAssertion(() => Assert.Equal(tasksBefore + 1, DbContext.Tasks.Count()));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindComponents<TaskDialog>()));
        cut.WaitForAssertion(() => Assert.True(reference.Result.IsCompleted));
        Assert.False(reference.Result.Result.Canceled);
    }

    [Fact]
    public void PipelineDialog_SaveInFlight_DisablesAndGuardsCancelButton()
    {
        var task = DbContext.Tasks.First();
        task.StartPipeline();
        DbContext.SaveChanges();

        // PipelineDialog.Save never touches the auth provider; CreateSubtask reaches
        // IAuthorizationService through CanDriveAsync, so the gate blocks there instead.
        var gate = UseGatedAuthorization();
        var parameters = new PipelineDialogParams(
            PipelineDialogMode.CreateSubtask, task.Id, SeededActor());
        var cut = Bunit.Render<PipelineDialogTestHost>(p => p.Add(x => x.Params, parameters));
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<PipelineDialog>()));
        var reference = WaitForReference(cut);

        var instructions = cut.FindComponents<MudTextField<string>>()
            .Single(f => f.Instance.Label == "Instructions");
        cut.InvokeAsync(() => instructions.Instance.ValueChanged.InvokeAsync("Implement the feature."));

        var subtasksBefore = DbContext.Subtasks.Count();
        gate.ArmBlocking();
        ClickButton(cut, "Create"); // blocks in CreateSubtask authorization; _saving is true
        ClickButton(cut, "Cancel"); // markup not yet re-rendered; the Cancel guard must hold

        cut.Render(p => p.Add(x => x.Params, parameters));
        var cancel = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel");
        Assert.True(cancel.HasAttribute("disabled"));
        Assert.Single(cut.FindComponents<PipelineDialog>()); // the guard kept it open

        gate.Release();
        cut.WaitForAssertion(() => Assert.Equal(subtasksBefore + 1, DbContext.Subtasks.Count()));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindComponents<PipelineDialog>()));
        cut.WaitForAssertion(() => Assert.True(reference.Result.IsCompleted));
        Assert.False(reference.Result.Result.Canceled);
    }

    [Fact]
    public void BackendDialog_BodyIsWrappedForInternalScrolling()
    {
        // PB-07: the tall body scrolls inside the dialog (see .beacon-dialog-body in
        // app-workspace.css); the action row must stay outside the scrollable region.
        // Actual scrolling needs a layout engine and is not observable in bUnit; the test
        // verifies the markup structure the CSS rule relies on.
        var device = DbContext.Set<DaemonDevice>().Single();
        var user = DbContext.Users.Single();
        var cut = Bunit.Render<BackendDialog>(p => p
            .Add(x => x.UserId, user.Id)
            .Add(x => x.DeviceId, device.Id));

        var body = cut.Find("div.beacon-dialog-body");
        // The form fields render inside the scrollable body...
        Assert.NotEmpty(body.QuerySelectorAll("input"));
        Assert.Contains(
            cut.FindComponents<MudTextField<string>>(),
            f => string.Equals(f.Instance.Label, "Name", StringComparison.Ordinal));

        // ...while the action row stays outside it.
        var buttonsInBody = body.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).ToList();
        Assert.DoesNotContain("Cancel", buttonsInBody);
        Assert.DoesNotContain("Save", buttonsInBody);
    }
}