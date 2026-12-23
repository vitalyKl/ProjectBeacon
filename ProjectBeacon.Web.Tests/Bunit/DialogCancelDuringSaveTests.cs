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
/// BackendDialog has no mid-save Cancel test: its save calls sealed application handlers
/// (pure EF through IBeaconDbFactory, with no auth or other injectable gate on the path),
/// so holding it mid-flight would require a production refactor. The structural
/// BackendDialog test below therefore verifies only the PB-07 scroll-wrapper markup; it is
/// NOT PB-09 Cancel-guard coverage. The remaining BackendDialog test covers the coupled
/// dismiss behavior of the GGUF scan: a ~20s read-only scan must not reuse the mid-save
/// lock, so Cancel stays enabled and the dialog stays dismissable while the scan runs.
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

    private static IDialogReference WaitForReference(
        IRenderedComponent<BackendDialogTestHost> cut)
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
    public async Task TaskDialog_SaveInFlight_DisablesAndGuardsCancelButton()
    {
        var project = DbContext.Projects.Single();
        var gate = UseGatedAuth();
        var cut = Bunit.Render<TaskDialogTestHost>(p => p.Add(x => x.ProjectId, project.Id));
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<TaskDialog>()));
        var reference = WaitForReference(cut);

        var title = cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Title");
        await cut.InvokeAsync(() => title.Instance.ValueChanged.InvokeAsync("Ship the fix"));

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
        var dialogResult = await reference.Result;
        Assert.False(dialogResult!.Canceled);
    }

    [Fact]
    public async Task PipelineDialog_SaveInFlight_DisablesAndGuardsCancelButton()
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
        await cut.InvokeAsync(() => instructions.Instance.ValueChanged.InvokeAsync("Implement the feature."));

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
        var dialogResult = await reference.Result;
        Assert.False(dialogResult!.Canceled);
    }

    [Fact]
    public void BackendDialog_BodyIsWrappedForInternalScrolling()
    {
        // PB-07: the tall body scrolls inside the dialog (see .beacon-dialog-body in
        // app-workspace.css); the action row must stay outside the scrollable region.
        // Actual scrolling needs a layout engine and is not observable in bUnit; the test
        // verifies the markup structure the CSS rule relies on. This is scroll-structure
        // coverage only — it says nothing about the PB-09 Cancel guard (see class summary).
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

    [Fact]
    public async Task BackendDialog_GgufScanInFlight_KeepsCancelEnabledAndDismissable()
    {
        // The GGUF scan polls a workstation command for up to ~20s. It must not reuse the
        // mid-save lock (_saving): with Cancel disabled and BackdropClick=false that would
        // leave the dialog undismissable for the whole scan. The scan uses its own _scanning
        // flag, so Cancel stays enabled and dismissing mid-scan stops the poll cleanly.
        var device = DbContext.Set<DaemonDevice>().Single();
        var user = DbContext.Users.Single();
        device.Heartbeat("{}"); // the scan command is only queued for online devices
        DbContext.SaveChanges();

        var cut = Bunit.Render<BackendDialogTestHost>(p => p
            .Add(x => x.UserId, user.Id)
            .Add(x => x.DeviceId, device.Id));
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<BackendDialog>()));
        var reference = WaitForReference(cut);

        // No daemon runs in the test, so the queued command never completes: the poll loop
        // keeps the scan in flight for the duration of the test.
        ClickButton(cut, "Pick GGUF");
        cut.WaitForAssertion(() => Assert.True(
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Pick GGUF")
                .HasAttribute("disabled")));

        // The scan is in flight: Cancel must stay enabled (only the Scan button is locked).
        var cancel = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel");
        Assert.False(cancel.HasAttribute("disabled"));

        // Dismissing mid-scan must work and the poll loop must not blow up afterwards.
        cancel.Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindComponents<BackendDialog>()));
        var dialogResult = await reference.Result;
        Assert.True(dialogResult!.Canceled);

        // Give the cancelled poll loop a beat to observe the cancellation while the harness
        // (and the shared SQLite connection) is still alive before teardown disposes it.
        await Task.Delay(250, Xunit.TestContext.Current.CancellationToken);
    }
}