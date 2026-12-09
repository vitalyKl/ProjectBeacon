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
    public async Task ChatDock_OpenFullChat_PreservesCurrentTaskContext()
    {
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");
        var project = DbContext.Projects.Single();
        var device = DbContext.Set<ProjectBeacon.Domain.Entities.Devices.DaemonDevice>().Single();
        device.Heartbeat("{}", "{}");
        DbContext.ProjectRuntimes.Add(
            ProjectBeacon.Domain.Entities.Devices.ProjectRuntime.Create(project.Id, device.Id, "/workspace/project"));
        var session = ChatSession.Create(project.Id, device.Id, "Task conversation", "/workspace/project");
        session.SetExternalSessionId("external-task-context");
        DbContext.ChatSessions.Add(session);
        DbContext.SaveChanges();

        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/task/{task.Id:D}");

        var cut = Bunit.RenderComponent<ChatDock>();
        cut.Find(".beacon-chat-fab").Click();
        await cut.InvokeAsync(() =>
            cut.FindComponent<MudSelect<string>>().Instance.ValueChanged.InvokeAsync(session.Id.ToString()));
        var openLabel = Bunit.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<ProjectBeacon.Web.Resources.Web>>()
            ["ChatOpenFull"].Value;
        cut.WaitForAssertion(
            () =>
            {
                Assert.Contains(openLabel, cut.Markup);
                var openButton = cut.FindAll("button")
                    .Single(button => button.TextContent.Contains(openLabel, StringComparison.Ordinal));
                Assert.False(openButton.HasAttribute("disabled"));
            },
            TimeSpan.FromSeconds(5));

        cut.FindAll("button")
            .Single(button => button.TextContent.Contains(openLabel, StringComparison.Ordinal))
            .Click();

        Assert.Contains($"sessionId={session.Id:D}", navigation.Uri);
        Assert.Contains($"taskId={task.Id:D}", navigation.Uri);
    }

    [Fact]
    public void ChatPage_RestoresTaskContextFromFullChatHandoffQuery()
    {
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/chat?taskId={task.Id:D}");

        var cut = Bunit.RenderComponent<Chat>();
        cut.WaitForAssertion(
            () =>
            {
                Assert.Contains(task.Title, cut.Markup);
                Assert.Contains(Bunit.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<ProjectBeacon.Web.Resources.Web>>()
                    ["TaskDetail"].Value, cut.Markup);
                Assert.Contains($"/task/{task.Id:D}", cut.Markup);
            },
            TimeSpan.FromSeconds(10));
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
