namespace ProjectBeacon.Web.Tests.Bunit;

using System.Security.Claims;
using global::Bunit;
using global::Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MudBlazor;
using Application.Chat;
using Application.Common;
using Application.Persistence;
using Application.Tasks;
using Domain.Entities.Chat;
using Domain.Entities.Tasks;
using ProjectBeacon.Web.Features.Chat;


/// <summary>
/// The chat poll loops must survive transient handler failures (a flaky database call, a circuit
/// hiccup): a loop that dies stops live updates for the whole component. The handler below fails
/// once and then succeeds; the components must keep polling until the recovered part shows up.
/// </summary>
public sealed class ChatPollRecoveryTests : BUnitRenderBase
{
    [Fact]
    public async Task ChatPage_PollSurvivesTransientFailure()
    {
        await SeedSessionAsync("Session One", null);
        Bunit.Services.AddTransient<GetChatSessionHandler>(
            sp => new RecoveringGetSessionHandler(sp.GetRequiredService<IBeaconDbFactory>()));
        AuthAsSeededUser();
        var cut = Bunit.Render<Chat>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromMilliseconds(150)));
        cut.WaitForElement(".beacon-chat-part", TimeSpan.FromSeconds(10));
        Assert.Contains("recovered-marker", cut.Markup);
    }

    [Fact]
    public async Task ChatDock_OpenFullChatForwardsSelectedSessionAndCurrentTaskContext()
    {
        var sessionId = await SeedSessionAsync("Context session", null);
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");
        AuthAsSeededUser();
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/task/{task.Id:D}");

        var cut = Bunit.Render<ChatDock>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromSeconds(10)));
        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () =>
            {
                Assert.Contains(task.Title, cut.Markup);
                Assert.Contains("Context session", cut.Find(".beacon-chat-quick").TextContent);
                Assert.Empty(cut.FindAll(".mud-select"));
            },
            TimeSpan.FromSeconds(10));

        await cut.InvokeAsync(() =>
            cut.FindAll("button").Single(button =>
                button.TextContent.Contains("Open full chat", StringComparison.Ordinal))
                .Click(new MouseEventArgs()));

        var uri = navigation.ToAbsoluteUri(navigation.Uri);
        Assert.Equal("/chat", uri.AbsolutePath);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal(sessionId.ToString("D"), query["sessionId"].ToString());
        Assert.Equal(task.Id.ToString("D"), query["taskId"].ToString());
    }

    [Fact]
    public async Task ChatDock_DoesNotFallbackToFreeSessionWhenTaskContextIsUnavailable()
    {
        await SeedSessionAsync("Free project conversation", "free-chat-marker");
        AuthAsSeededUser();
        var missingTaskId = Guid.NewGuid();
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/dashboard");

        var cut = Bunit.Render<ChatDock>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromSeconds(10)));
        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () => Assert.Contains("free-chat-marker", cut.Find(".beacon-chat-quick-preview").TextContent),
            TimeSpan.FromSeconds(10));

        navigation.NavigateTo($"/task/{missingTaskId:D}");

        var localizer = Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>();
        cut.WaitForAssertion(
            () =>
            {
                var dock = cut.Find(".beacon-chat-dock");
                Assert.Contains(localizer["ChatSelectOrCreate"].Value, dock.TextContent);
                Assert.DoesNotContain("Free project conversation", dock.TextContent);
                Assert.Contains(localizer["ChatTaskContextUnavailable"].Value, dock.TextContent);
                Assert.Empty(cut.FindAll(".beacon-chat-quick"));
                Assert.Empty(cut.FindAll(".beacon-chat-quick-compose"));
                var create = cut.FindAll(".beacon-chat-dock button").Single(button =>
                    button.TextContent.Contains(localizer["ChatNew"].Value, StringComparison.Ordinal));
                Assert.True(create.HasAttribute("disabled"));
                Assert.NotEmpty(cut.FindAll(".mud-alert"));
            },
            TimeSpan.FromSeconds(10));

        await cut.InvokeAsync(() => cut.FindAll(".beacon-chat-dock button").Single(button =>
            button.TextContent.Contains(localizer["ChatOpenFull"].Value, StringComparison.Ordinal))
            .Click(new MouseEventArgs()));
        var fullChatUri = navigation.ToAbsoluteUri(navigation.Uri);
        Assert.Equal("/chat", fullChatUri.AbsolutePath);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(fullChatUri.Query);
        Assert.Equal(missingTaskId.ToString("D"), query["taskId"].ToString());
    }

    [Fact]
    public async Task ChatDock_DropsTaskBoundSessionWhenNavigatingToAnotherTask()
    {
        var firstTask = DbContext.Tasks.Single(item => item.Title == "Task One");
        var secondTask = DbContext.Tasks.Single(item => item.Title == "Task Two");
        await SeedSessionAsync("Task One conversation", "task-one-dock-marker", firstTask.Id);
        AuthAsSeededUser();
        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/dashboard");

        var cut = Bunit.Render<ChatDock>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromSeconds(10)));
        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () => Assert.Contains("task-one-dock-marker", cut.Find(".beacon-chat-quick-preview").TextContent),
            TimeSpan.FromSeconds(10));

        navigation.NavigateTo($"/task/{firstTask.Id:D}");
        cut.WaitForAssertion(
            () => Assert.Contains(firstTask.Title, cut.Markup),
            TimeSpan.FromSeconds(10));
        await cut.InvokeAsync(() => cut.Find("button[aria-label='Close']").Click(new MouseEventArgs()));
        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () => Assert.Contains("task-one-dock-marker", cut.Find(".beacon-chat-quick").TextContent),
            TimeSpan.FromSeconds(10));

        navigation.NavigateTo($"/task/{secondTask.Id:D}");
        var localizer = Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>();
        cut.WaitForAssertion(
            () =>
            {
                var dock = cut.Find(".beacon-chat-dock").TextContent;
                Assert.DoesNotContain("Task One conversation", dock);
                Assert.DoesNotContain("task-one-dock-marker", dock);
                Assert.Contains(localizer["ChatSelectOrCreate"].Value, dock);
                Assert.Empty(cut.FindAll(".beacon-chat-quick"));
                Assert.Empty(cut.FindAll(".beacon-chat-quick-compose"));
            },
            TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChatDock_ReopeningSelectsTheMostRecentlyActiveSession()
    {
        await SeedSessionAsync("Earlier session", "older-preview");
        AuthAsSeededUser();
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/dashboard");
        var cut = Bunit.Render<ChatDock>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromSeconds(10)));

        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () => Assert.Contains("Earlier session", cut.Find(".beacon-chat-quick").TextContent),
            TimeSpan.FromSeconds(10));

        await cut.InvokeAsync(() => cut.Find("button[aria-label='Close']").Click(new MouseEventArgs()));
        await SeedSessionAsync("Most recent session", "newest-preview");

        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () =>
            {
                var quick = cut.Find(".beacon-chat-quick").TextContent;
                Assert.Contains("Most recent session", quick);
                Assert.DoesNotContain("Earlier session", quick);
            },
            TimeSpan.FromSeconds(10));
        Assert.Contains("newest-preview", cut.Find(".beacon-chat-quick-preview").TextContent);
    }


    [Fact]
    public async Task ChatDock_ReopenWithNewSession_DiscardsStaleInFlightPoll()
    {
        var sessionA = await SeedSessionAsync("Session A", "alpha-part");
        DelayedGetSessionHandler? delayed = null;
        Bunit.Services.AddTransient<GetChatSessionHandler>(
            sp => delayed ??= new DelayedGetSessionHandler(
                sp.GetRequiredService<IBeaconDbFactory>(),
                TimeSpan.FromMilliseconds(500)));
        AuthAsSeededUser();
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/dashboard");
        var cut = Bunit.Render<ChatDock>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromMilliseconds(100)));

        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () => Assert.Contains("Session A", cut.Find(".beacon-chat-quick").TextContent),
            TimeSpan.FromSeconds(10));

        var handler = (DelayedGetSessionHandler)Bunit.Services.GetRequiredService<GetChatSessionHandler>();
        await handler.FetchStarted.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);

        await cut.InvokeAsync(() =>
            cut.Find("button[aria-label='Close']").Click(new MouseEventArgs()));
        await SeedSessionAsync("Session B", "beta-part");
        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () =>
            {
                var quick = cut.Find(".beacon-chat-quick").TextContent;
                Assert.Contains("Session B", quick);
                Assert.Contains("beta-part", cut.Find(".beacon-chat-quick-preview").TextContent);
            },
            TimeSpan.FromSeconds(10));

        await handler.FetchCompleted.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);
        cut.WaitForAssertion(
            () =>
            {
                var quick = cut.Find(".beacon-chat-quick").TextContent;
                Assert.Contains("Session B", quick);
                Assert.DoesNotContain("Session A", quick);
                Assert.Contains("beta-part", cut.Find(".beacon-chat-quick-preview").TextContent);
                Assert.DoesNotContain("alpha-part", cut.Find(".beacon-chat-quick-preview").TextContent);
            },
            TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChatPage_RestoresTaskContextFromQueryAndDisplaysContext()
    {
        var sessionId = await SeedSessionAsync("Existing chat", null);
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");
        AuthAsSeededUser();
        Bunit.Services.GetRequiredService<NavigationManager>()
            .NavigateTo($"/chat?sessionId={sessionId:D}&taskId={task.Id:D}");

        var cut = Bunit.Render<Chat>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromSeconds(10)));

        cut.WaitForAssertion(
            () => Assert.Contains(task.Title, cut.Markup),
            TimeSpan.FromSeconds(10));
        Assert.Contains("Task Detail", cut.Markup);
        Assert.Single(cut.FindAll("[data-testid='chat-task-context']"));
        Assert.Empty(cut.FindAll("[data-testid='chat-task-binding']"));
    }

    [Fact]
    public async Task ChatPage_PollDoesNotSelectAnotherSessionWhenTaskBoundChatCreationFails()
    {
        var firstTask = DbContext.Tasks.Single(item => item.Title == "Task One");
        var targetTask = DbContext.Tasks.Single(item => item.Title == "Task Two");
        await SeedSessionAsync("Other task conversation", "other-task-marker", firstTask.Id);
        await SeedSessionAsync("Free project conversation", "free-chat-marker");
        AuthAsSeededUser();

        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/chat?taskId={targetTask.Id:D}");
        var cut = Bunit.Render<Chat>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromMilliseconds(100)));

        // No ProjectRuntime is seeded in this fixture, so the automatic bound-session
        // creation fails. Polling must not silently pick a free or another task's chat.
        await Task.Delay(500, Xunit.TestContext.Current.CancellationToken);
        cut.WaitForAssertion(
            () =>
            {
                Assert.Empty(cut.FindAll(".beacon-session-item.beacon-session-active"));
                var pane = cut.Find(".beacon-chat-pane").TextContent;
                Assert.DoesNotContain("other-task-marker", pane);
                Assert.DoesNotContain("free-chat-marker", pane);
                Assert.Contains(targetTask.Title, cut.Markup);
            },
            TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChatPage_UpdatesSelectedTaskBoundSessionWhenQueryChangesOnTheSameRoute()
    {
        var firstTask = DbContext.Tasks.Single(item => item.Title == "Task One");
        var project = DbContext.Projects.Single(item => item.Name == "TestProject");
        var secondTask = Domain.Entities.Tasks.TaskItem.Create("Task Two", project.Id);
        DbContext.Tasks.Add(secondTask);
        await DbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        await SeedSessionAsync("Task One conversation", "task-one-marker", firstTask.Id);
        await SeedSessionAsync("Task Two conversation", "task-two-marker", secondTask.Id);
        AuthAsSeededUser();

        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/chat?taskId={firstTask.Id:D}");
        var cut = Bunit.Render<Chat>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromSeconds(10)));

        cut.WaitForAssertion(
            () =>
            {
                Assert.Contains("task-one-marker", cut.Find(".beacon-chat-pane").TextContent);
                Assert.Contains("Task One conversation",
                    cut.Find(".beacon-session-item.beacon-session-active").TextContent);
                Assert.Single(cut.FindAll("[data-testid='chat-task-binding']"));
                Assert.Empty(cut.FindAll("[data-testid='chat-task-context']"));
                Assert.Contains(firstTask.Title, cut.Find("[data-testid='chat-task-binding']").TextContent);
            },
            TimeSpan.FromSeconds(10));

        // This is the same /chat route and component instance; only the query changes.
        navigation.NavigateTo($"/chat?taskId={secondTask.Id:D}");
        cut.WaitForAssertion(
            () =>
            {
                var pane = cut.Find(".beacon-chat-pane").TextContent;
                Assert.Contains("Task Two", pane);
                Assert.Contains("Task Two conversation",
                    cut.Find(".beacon-session-item.beacon-session-active").TextContent);
                Assert.DoesNotContain("task-one-marker", pane);
                Assert.Contains("task-two-marker", pane);
            },
            TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChatDock_PollSurvivesTransientFailure()
    {
        await SeedSessionAsync("Session One", null);
        Bunit.Services.AddTransient<GetChatSessionHandler>(
            sp => new RecoveringGetSessionHandler(sp.GetRequiredService<IBeaconDbFactory>()));
        AuthAsSeededUser();
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/dashboard");
        var cut = Bunit.Render<ChatDock>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromMilliseconds(150)));
        await cut.InvokeAsync(() => cut.Find(".beacon-chat-fab").Click(new MouseEventArgs()));
        cut.WaitForAssertion(
            () => Assert.Contains("recovered-marker", cut.Find(".beacon-chat-quick-preview").TextContent),
            TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChatDock_PausesBackgroundReadsWhileHiddenOnFullChat_AndRefreshesWhenVisible()
    {
        TrackingBeaconDbFactory? trackingFactory = null;
        Bunit.Services.AddTransient<ListWaitingPipelineTasksHandler>(sp =>
        {
            trackingFactory ??= new TrackingBeaconDbFactory(sp.GetRequiredService<IBeaconDbFactory>());
            return new ListWaitingPipelineTasksHandler(trackingFactory);
        });
        AuthAsSeededUser();

        var navigation = Bunit.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/chat");
        var cut = Bunit.Render<ChatDock>(parameters => parameters
            .Add(p => p.PollSafetyNet, TimeSpan.FromMilliseconds(50)));

        await Task.Delay(250, Xunit.TestContext.Current.CancellationToken);
        Assert.Equal(0, trackingFactory?.CreatedCount ?? 0);

        navigation.NavigateTo("/dashboard");
        var visibleDeadline = DateTime.UtcNow.AddSeconds(5);
        while ((trackingFactory?.CreatedCount ?? 0) == 0 && DateTime.UtcNow < visibleDeadline)
            await Task.Delay(25, Xunit.TestContext.Current.CancellationToken);
        Assert.True((trackingFactory?.CreatedCount ?? 0) > 0, "The Dock did not refresh waiting tasks after becoming visible.");

        navigation.NavigateTo("/chat");
        cut.WaitForAssertion(
            () => Assert.Empty(cut.FindAll(".beacon-chat-fab")),
            TimeSpan.FromSeconds(5));
        await Task.Delay(100, Xunit.TestContext.Current.CancellationToken);
        var hiddenCount = trackingFactory?.CreatedCount ?? 0;
        await Task.Delay(250, Xunit.TestContext.Current.CancellationToken);
        Assert.Equal(hiddenCount, trackingFactory?.CreatedCount ?? 0);

        navigation.NavigateTo("/dashboard");
        var resumedDeadline = DateTime.UtcNow.AddSeconds(5);
        while ((trackingFactory?.CreatedCount ?? 0) == hiddenCount && DateTime.UtcNow < resumedDeadline)
            await Task.Delay(25, Xunit.TestContext.Current.CancellationToken);
        Assert.True(
            (trackingFactory?.CreatedCount ?? 0) > hiddenCount,
            "The Dock did not resume waiting-task reads after returning to a visible route.");
    }

    [Fact]
    public async Task ChatPage_SessionSwitchMidFlight_IsNotRevertedByPoll()
    {
        var sessionB = await SeedSessionAsync("Session B", null);
        await Task.Delay(10, Xunit.TestContext.Current.CancellationToken);
        var sessionA = await SeedSessionAsync("Session A", "alpha-part");
        DelayedGetSessionHandler? delayed = null;
        Bunit.Services.AddTransient<GetChatSessionHandler>(
            sp => delayed ??= new DelayedGetSessionHandler(sp.GetRequiredService<IBeaconDbFactory>()));
        AuthAsSeededUser();
        var signal = Bunit.Services.GetRequiredService<ChatEventSignal>();
        var cut = Bunit.Render<Chat>();
        var handler = (DelayedGetSessionHandler)Bunit.Services.GetRequiredService<GetChatSessionHandler>();
        // Settle the component's own async initialization before interacting: the newest
        // session (A) must be selected and its parts loaded, which also guarantees the poll
        // loop is already waiting. Clicking first would race the init on slow machines,
        // where the initial Select(A) would apply after the click.
        var head = cut.WaitForElement(".beacon-chat-session-head", TimeSpan.FromSeconds(10));
        Assert.Contains("Session A", head.TextContent);
        cut.WaitForElement(".beacon-chat-part", TimeSpan.FromSeconds(10));
        // Wake the poll loop and let its fetch start (the handler delays it 100 ms), then
        // switch sessions while the fetch is in flight.
        signal.Signal(sessionA);
        // Wait for the woken iteration to start its delayed fetch so the switch below is
        // guaranteed to land mid-flight; then wait for the fetch to complete so the poll
        // guards have run before asserting.
        await handler.FetchStarted.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);
        // The in-flight poll re-renders on its own clock; keep Find and Click in one
        // InvokeAsync hop so the re-render cannot invalidate the handler in between.
        await cut.InvokeAsync(() =>
        {
            var target = cut.FindAll("div.beacon-session-main")
                .Single(e => e.TextContent.Contains("Session B"));
            target.Click(new MouseEventArgs());
        });
        await handler.FetchCompleted.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);
        cut.WaitForAssertion(() => Assert.Contains("Session B", cut.Find(".beacon-chat-session-head").TextContent), TimeSpan.FromSeconds(10));
    }
    private sealed class TrackingBeaconDbFactory(IBeaconDbFactory inner) : IBeaconDbFactory
    {
        private int _createdCount;

        public int CreatedCount => Volatile.Read(ref _createdCount);

        public IBeaconDb CreateDbContext()
        {
            Interlocked.Increment(ref _createdCount);
            return inner.CreateDbContext();
        }

        public IBeaconDb CreateDbContext(ITenantContext tenant)
        {
            Interlocked.Increment(ref _createdCount);
            return inner.CreateDbContext(tenant);
        }

        public Task<IBeaconDb> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _createdCount);
            return inner.CreateDbContextAsync(cancellationToken);
        }
    }

    private void AuthAsSeededUser()
    {
        var user = DbContext.Users.Single(u => u.Login == "tester");
        var project = DbContext.Projects.Single(p => p.Name == "TestProject");
        Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>().TriggerAuthenticationStateChanged(
            "tester",
            [],
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "true"),
                new Claim("project_id", project.Id.ToString())
            ],
            "TestAuth");
    }

    private async Task<Guid> SeedSessionAsync(string title, string? partBody, Guid? taskId = null)
    {
        var project = DbContext.Projects.Single(p => p.Name == "TestProject");
        var userId = DbContext.Users.Single(user => user.Login == "tester").Id;
        var deviceId = DbContext.DaemonDevices.Single(device => device.UserId == userId).Id;
        var session = ChatSession.Create(project.Id, deviceId, title, @"C:\tmp", taskId);
        DbContext.ChatSessions.Add(session);
        if (partBody is not null)
            DbContext.ChatParts.Add(ChatPart.Create(session.Id, project.Id, "assistant", "text", partBody, 0));
        await DbContext.SaveChangesAsync();
        return session.Id;
    }

    private sealed class RecoveringGetSessionHandler : GetChatSessionHandler
    {
        private readonly IBeaconDbFactory _db;
        private bool _recovered;

        public RecoveringGetSessionHandler(IBeaconDbFactory dbFactory) : base(dbFactory)
        {
            _db = dbFactory;
        }

        public override async Task<Result<ChatSessionDto>> HandleAsync(GetChatSessionCommand command, CancellationToken ct = default)
        {
            if (!_recovered)
            {
                _recovered = true;
                await using var db = _db.CreateDbContext();
                var session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == command.Request.SessionId, ct);
                if (session is not null)
                {
                    db.ChatParts.Add(ChatPart.Create(session.Id, session.ProjectId, "assistant", "text", "recovered-marker", 0));
                    await db.SaveChangesAsync(ct);
                }
                throw new InvalidOperationException("simulated transient chat failure");
            }
            return await base.HandleAsync(command, ct);
        }
    }

    private sealed class DelayedGetSessionHandler : GetChatSessionHandler
    {
        private readonly TimeSpan _delay;
        private bool _delayed;
        private readonly TaskCompletionSource _fetchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _fetchCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FetchStarted => _fetchStarted.Task;
        public Task FetchCompleted => _fetchCompleted.Task;

        public DelayedGetSessionHandler(IBeaconDbFactory dbFactory, TimeSpan? delay = null) : base(dbFactory)
        {
            _delay = delay ?? TimeSpan.FromMilliseconds(100);
        }

        public override async Task<Result<ChatSessionDto>> HandleAsync(GetChatSessionCommand command, CancellationToken ct = default)
        {
            if (!_delayed)
            {
                _delayed = true;
                _fetchStarted.TrySetResult();
                await Task.Delay(_delay, ct);
            }
            var result = await base.HandleAsync(command, ct);
            _fetchCompleted.TrySetResult();
            return result;
        }
    }
}
