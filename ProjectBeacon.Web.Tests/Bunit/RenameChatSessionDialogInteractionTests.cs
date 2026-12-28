using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using ProjectBeacon.Application.Chat;
using ProjectBeacon.Domain.Entities.Chat;
using ProjectBeacon.Domain.Entities.Devices;
using ProjectBeacon.Domain.Enums;
using ProjectBeacon.Web.Features.Chat;
using System.Security.Claims;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-04 (RenameChatSessionDialog) and PB-09 (Cancel during save):
/// the title field requests autofocus, Enter submits the rename, Escape closes the dialog,
/// and neither Escape nor Cancel can dismiss the dialog while a save is in flight.
/// True DOM focus is JS interop and not observable in bUnit (Loose JS mode); the tests assert
/// the AutoFocus parameter wiring and the observable key/close behavior instead.
/// </summary>
public sealed class RenameChatSessionDialogInteractionTests : BUnitRenderBase
{
    private IRenderedComponent<RenameChatSessionDialogTestHost> OpenDialog(ChatSessionDto session)
    {
        var cut = Bunit.Render<RenameChatSessionDialogTestHost>(p => p.Add(x => x.Session, session));
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<RenameChatSessionDialog>()));
        return cut;
    }

    /// <summary>
    /// The host assigns the reference when ShowAsync completes, which can lag the dialog's
    /// first render by one dispatcher continuation; wait for it before reading.
    /// </summary>
    private static IDialogReference WaitForReference(
        IRenderedComponent<RenameChatSessionDialogTestHost> cut)
    {
        cut.WaitForAssertion(() => Assert.NotNull(cut.Instance.Reference));
        return cut.Instance.Reference!;
    }

    private static void ClickButton<T>(IRenderedComponent<T> fragment, string text)
        where T : IComponent =>
        fragment.FindAll("button")
            .Single(b => string.Equals(b.TextContent.Trim(), text, StringComparison.Ordinal))
            .Click();

    /// <summary>Seeds a chat session on the seeded device and returns its dialog DTO.</summary>
    private (ChatSessionDto Dto, Guid SessionId) SeedSession()
    {
        var project = DbContext.Projects.Single();
        var device = DbContext.Set<DaemonDevice>().Single();
        var session = ChatSession.Create(project.Id, device.Id, "Old title", "/repos/beacon");
        DbContext.ChatSessions.Add(session);
        DbContext.SaveChanges();
        var dto = new ChatSessionDto(
            session.Id, project.Id, project.Name, device.Id, "external-1",
            session.Title, ChatSessionStatus.Idle, session.CreatedAt, null);
        return (dto, session.Id);
    }

    /// <summary>
    /// Replaces the authentication provider with a gate: saves resolve the actor as their
    /// first await, so arming the gate holds a save mid-flight. Registered after the base
    /// provider, so the last registration wins for the abstract AuthenticationStateProvider.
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

    [Fact]
    public void RenameDialog_TitleFieldRequestsAutoFocus()
    {
        var (dto, _) = SeedSession();
        var cut = OpenDialog(dto);

        var field = cut.FindComponents<MudTextField<string>>().Single();
        // MudBaseInput.AutoFocus focuses the input on first render through JS interop; in
        // bUnit's Loose JS mode only the parameter wiring is observable.
        Assert.True(field.Instance.AutoFocus);
    }

    [Fact]
    public async Task RenameDialog_EnterKey_SubmitsRenameAndClosesDialog()
    {
        var (dto, sessionId) = SeedSession();
        var cut = OpenDialog(dto);
        var reference = WaitForReference(cut);

        var field = cut.FindComponents<MudTextField<string>>().Single();
        await cut.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync("New title"));

        // MudForm.OnEnterPressed fires on Enter keyUP after a keyDOWN on the form element.
        var form = cut.Find("form");
        form.TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Enter" });
        form.TriggerEvent("onkeyup", new KeyboardEventArgs { Key = "Enter" });

        // The handler commits through its own DbContext, so read the committed row with
        // AsNoTracking; the test context's tracked entity would still hold the old title.
        cut.WaitForAssertion(() =>
            Assert.Equal("New title", DbContext.ChatSessions.AsNoTracking().Single(s => s.Id == sessionId).Title));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindComponents<RenameChatSessionDialog>()));
        var dialogResult = await reference.Result;
        Assert.False(dialogResult!.Canceled);
    }

    [Fact]
    public async Task RenameDialog_EscapeKey_ClosesDialog()
    {
        var (dto, sessionId) = SeedSession();
        var cut = OpenDialog(dto);
        var reference = WaitForReference(cut);

        cut.Find("div.beacon-rename-chat-dialog")
            .TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Escape" });

        cut.WaitForAssertion(() => Assert.Empty(cut.FindComponents<RenameChatSessionDialog>()));
        var dialogResult = await reference.Result;
        Assert.True(dialogResult!.Canceled);
        Assert.Equal("Old title", DbContext.ChatSessions.AsNoTracking().Single(s => s.Id == sessionId).Title);
    }

    [Fact]
    public async Task RenameDialog_EscapeDuringSave_DoesNotCloseDialog()
    {
        var (dto, _) = SeedSession();
        var gate = UseGatedAuth();
        var cut = OpenDialog(dto);
        var reference = WaitForReference(cut);

        gate.ArmBlocking();
        ClickButton(cut, "Save"); // blocks on the gated auth call; _saving is true

        cut.Find("div.beacon-rename-chat-dialog")
            .TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Escape" });

        // Escape must be ignored mid-save; force a render and the dialog must still be there.
        cut.Render(p => p.Add(x => x.Session, dto));
        Assert.Single(cut.FindComponents<RenameChatSessionDialog>());

        gate.Release();
        // Gated saves hold pool threads: under thread-pool starvation the sync wait timed out
        // before the dispatcher ran a single check (CI: Check count 0). The async overload with
        // a generous timeout is bUnit's recommended remedy for this failure mode.
        await cut.WaitForAssertionAsync(
            () => Assert.Empty(cut.FindComponents<RenameChatSessionDialog>()),
            TimeSpan.FromSeconds(15));
        var dialogResult = await reference.Result;
        Assert.False(dialogResult!.Canceled);
    }

    [Fact]
    public async Task RenameDialog_SaveInFlight_DisablesAndGuardsCancelButton()
    {
        var (dto, _) = SeedSession();
        var gate = UseGatedAuth();
        var cut = OpenDialog(dto);
        var reference = WaitForReference(cut);

        gate.ArmBlocking();
        ClickButton(cut, "Save"); // blocks on the gated auth call; _saving is true
        ClickButton(cut, "Cancel"); // markup not yet re-rendered; the Cancel guard must hold

        // Force a render so the _saving state reaches the markup.
        cut.Render(p => p.Add(x => x.Session, dto));
        var cancel = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel");
        Assert.True(cancel.HasAttribute("disabled"));
        Assert.Single(cut.FindComponents<RenameChatSessionDialog>()); // the guard kept it open

        gate.Release();
        // Gated saves hold pool threads: under thread-pool starvation the sync wait timed out
        // before the dispatcher ran a single check (CI: Check count 0). The async overload with
        // a generous timeout is bUnit's recommended remedy for this failure mode.
        await cut.WaitForAssertionAsync(
            () => Assert.Empty(cut.FindComponents<RenameChatSessionDialog>()),
            TimeSpan.FromSeconds(15));
        var dialogResult = await reference.Result;
        Assert.False(dialogResult!.Canceled);
    }
}