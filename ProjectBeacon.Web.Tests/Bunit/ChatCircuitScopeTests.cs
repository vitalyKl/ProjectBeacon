using ProjectBeacon.Web.Features.Chat;
using ProjectBeacon.Domain.Entities.Chat;
using Bunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using TestContext = Bunit.TestContext;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// The production app registers only IHttpContextAccessor, never a bare HttpContext instance, and
/// the chat components take their actor from the authentication principal. The fixture must keep
/// no HttpContext registration of its own, and the components must still construct and render
/// without one.
/// </summary>
public sealed class ChatCircuitScopeTests : BUnitRenderBase
{
    private static void AssertNoHttpContext(TestContext context)
    {
        var descriptor = context.Services.FirstOrDefault(d => d.ServiceType == typeof(HttpContext));
        Assert.Null(descriptor);
    }

    [Fact]
    public void ChatPage_RendersWithoutHttpContextInCircuitScope()
    {
        AssertNoHttpContext(Bunit);
        var cut = Bunit.RenderComponent<Chat>();
        Assert.Contains("beacon-chat-page", cut.Markup);
    }

    [Fact]
    public void ChatDock_RendersFabWithoutHttpContextInCircuitScope()
    {
        AssertNoHttpContext(Bunit);
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/dashboard");
        var cut = Bunit.RenderComponent<ChatDock>();
        Assert.Contains("beacon-chat-fab", cut.Markup);
    }

    [Fact]
    public async Task ChatPage_SelectsTheRequestedSessionInsteadOfTheNewestOne()
    {
        var project = DbContext.Projects.Single();
        var device = DbContext.Set<ProjectBeacon.Domain.Entities.Devices.DaemonDevice>().Single();

        var requested = ChatSession.Create(project.Id, device.Id, "Requested session", "/workspace/project");
        requested.SetExternalSessionId("external-requested");
        DbContext.ChatSessions.Add(requested);
        DbContext.SaveChanges();

        await Task.Delay(20, Xunit.TestContext.Current.CancellationToken);

        var newer = ChatSession.Create(project.Id, device.Id, "Newer session", "/workspace/project");
        newer.SetExternalSessionId("external-newer");
        DbContext.ChatSessions.Add(newer);
        DbContext.SaveChanges();

        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/chat?sessionId={requested.Id:D}");

        var cut = Bunit.RenderComponent<Chat>();

        var requestedRow = cut.FindAll(".beacon-session-item")
            .Single(element => element.TextContent.Contains("Requested session", StringComparison.Ordinal));
        var newerRow = cut.FindAll(".beacon-session-item")
            .Single(element => element.TextContent.Contains("Newer session", StringComparison.Ordinal));

        Assert.Contains("beacon-session-active", requestedRow.GetAttribute("class"));
        Assert.DoesNotContain("beacon-session-active", newerRow.GetAttribute("class"));
    }

    [Fact]
    public async Task ChatDock_OpenFullChatContinuesTheSelectedSession()
    {
        var project = DbContext.Projects.Single();
        var device = DbContext.Set<ProjectBeacon.Domain.Entities.Devices.DaemonDevice>().Single();
        var session = ChatSession.Create(project.Id, device.Id, "Shared session", "/workspace/project");
        session.SetExternalSessionId("external-shared-session");
        DbContext.ChatSessions.Add(session);
        DbContext.SaveChanges();

        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/dashboard");
        var cut = Bunit.RenderComponent<ChatDock>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromSeconds(30)));

        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click());
        await cut.WaitForAssertion(() => Assert.Contains("beacon-chat-dock", cut.Markup));

        var sessionPicker = cut.FindComponent<MudSelect<string>>();
        await cut.InvokeAsync(() => sessionPicker.Instance.ValueChanged.InvokeAsync(session.Id.ToString()));

        var openFullChat = cut.FindAll("button").Single(button =>
            button.TextContent.Contains("Open full chat", StringComparison.Ordinal));
        await cut.InvokeAsync(() => openFullChat.Click());

        Assert.EndsWith($"/chat?sessionId={session.Id:D}", navigation.Uri, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChatDock_ShowsTheCurrentTaskAsExplicitWorkspaceContext()
    {
        var task = DbContext.Tasks.First();
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/task/{task.Id:D}");

        var cut = Bunit.RenderComponent<ChatDock>();
        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click());

        cut.WaitForAssertion(() =>
            Assert.Contains($"Task Detail: {task.Title}", cut.Markup),
            TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ChatDock_ClosesWhenNavigatingToFullChatAndDoesNotReopenOnReturn()
    {
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/dashboard");

        var cut = Bunit.RenderComponent<ChatDock>();
        cut.Find(".beacon-chat-fab").Click();
        cut.WaitForElement(".beacon-chat-dock", TimeSpan.FromSeconds(5));

        navigation.NavigateTo("/chat");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".beacon-chat-dock")), TimeSpan.FromSeconds(5));

        navigation.NavigateTo("/dashboard");
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(".beacon-chat-dock"));
            Assert.Single(cut.FindAll(".beacon-chat-fab"));
        }, TimeSpan.FromSeconds(5));
    }

}
