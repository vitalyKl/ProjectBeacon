namespace ProjectBeacon.API.Tests;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Application.Chat;
using Domain.Entities.Chat;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.API.Endpoints;
using Application.Common;
using Application.Persistence;
using Microsoft.AspNetCore.Hosting;

[Collection("api-http")]
public sealed class ChatEventsHttpTests
{
    private static async Task<(string Token, Guid UserId)> AdminJwt(HttpClient client)
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/bootstrap");
        request.Content = JsonContent.Create(new { });
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AuthApiFactory.BootstrapToken);
        var bootstrap = await client.SendAsync(request, ct);
        bootstrap.EnsureSuccessStatusCode();
        var bootJson = await bootstrap.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        var userId = bootJson.GetProperty("userId").GetGuid();
        var password = bootJson.GetProperty("password").GetString();
        var login = await client.PostAsJsonAsync("/v1/auth/login", new { Login = "admin", Password = password }, ct);
        login.EnsureSuccessStatusCode();
        var json = await login.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        return (json.GetProperty("token").GetString()!, userId);
    }

    private static async Task<(HttpClient Client, Guid SessionId)> OpenSessionAsync(AuthApiFactory factory)
    {
        var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var (jwt, userId) = await AdminJwt(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var org = await client.PostAsJsonAsync("/v1/orgs", new { name = "Org" }, ct);
        org.EnsureSuccessStatusCode();
        var orgId = (await org.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        var project = await client.PostAsJsonAsync("/v1/projects", new { name = "P", orgId }, ct);
        project.EnsureSuccessStatusCode();
        var projectId = (await project.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
        Guid sessionId;
        using (TenantScope.EnterUnscoped())
        {
            var device = DaemonDevice.Create(
                "chat-events-owner",
                userId,
                "fp-" + Guid.NewGuid().ToString("N"),
                "hash-" + Guid.NewGuid().ToString("N"),
                "bcd_" + Guid.NewGuid().ToString("N"));
            db.DaemonDevices.Add(device);
            var session = ChatSession.Create(projectId, device.Id, "SSE", "/tmp");
            session.SetExternalSessionId("oc-1");
            db.ChatSessions.Add(session);
            await db.SaveChangesAsync(ct);
            sessionId = session.Id;
        }
        return (client, sessionId);
    }


    private static async Task<(HttpClient Client, Guid SessionId)> OpenForeignOwnedSessionAsync(AuthApiFactory factory)
    {
        var (client, ownedSessionId) = await OpenSessionAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
        Guid projectId;
        using (TenantScope.EnterUnscoped())
        {
            projectId = await db.ChatSessions.IgnoreQueryFilters()
                .Where(session => session.Id == ownedSessionId)
                .Select(session => session.ProjectId)
                .SingleAsync(TestContext.Current.CancellationToken);

            var foreignUser = User.Create(
                "chat-events-foreign-" + Guid.NewGuid().ToString("N"),
                "chat-events-foreign-" + Guid.NewGuid().ToString("N") + "@beacon.local",
                "hash");
            var foreignDevice = DaemonDevice.Create(
                "foreign-chat-owner",
                foreignUser.Id,
                "fp-" + Guid.NewGuid().ToString("N"),
                "hash-" + Guid.NewGuid().ToString("N"),
                "bcd_" + Guid.NewGuid().ToString("N"));
            var foreignSession = ChatSession.Create(
                projectId, foreignDevice.Id, "Private foreign session", "/tmp/foreign");
            foreignSession.SetExternalSessionId("oc-foreign");

            db.Users.Add(foreignUser);
            db.DaemonDevices.Add(foreignDevice);
            db.ChatSessions.Add(foreignSession);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            return (client, foreignSession.Id);
        }
    }

    private static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct);
        if (line is null)
            throw new InvalidOperationException("SSE stream closed");
        return line;
    }

    [Fact]
    public async Task EventsStream_EmitsReadyEvent()
    {
        await using var factory = new AuthApiFactory();
        var (client, sessionId) = await OpenSessionAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/chat/sessions/{sessionId}/events"), HttpCompletionOption.ResponseHeadersRead, readCts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        Assert.Equal("retry: 5000", await ReadLineAsync(reader, readCts.Token));
        Assert.Equal("", await ReadLineAsync(reader, readCts.Token));
        Assert.Equal("event: ready", await ReadLineAsync(reader, readCts.Token));
        var dataLine = await ReadLineAsync(reader, readCts.Token);
        var data = JsonSerializer.Deserialize<JsonElement>(dataLine["data: ".Length..]);
        Assert.Equal(sessionId, data.GetProperty("sessionId").GetGuid());
        Assert.Equal("Idle", data.GetProperty("status").GetString());
    }

    [Fact]
    public async Task EventsStream_EmitsChangedOnSignal()
    {
        var old = ChatEndpoints.EventWaitInterval;
        ChatEndpoints.EventWaitInterval = TimeSpan.FromMilliseconds(200);
        try
        {
            await using var factory = new AuthApiFactory();
            var (client, sessionId) = await OpenSessionAsync(factory);
            var ct = TestContext.Current.CancellationToken;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/chat/sessions/{sessionId}/events"), HttpCompletionOption.ResponseHeadersRead, readCts.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            await ReadLineAsync(reader, readCts.Token);
            await ReadLineAsync(reader, readCts.Token);
            Assert.Equal("event: ready", await ReadLineAsync(reader, readCts.Token));
            await ReadLineAsync(reader, readCts.Token);

            // Give the stream loop time to arm its first wait before the signal fires.
            await Task.Delay(500, TestContext.Current.CancellationToken);
            var events = factory.Services.GetRequiredService<ChatEventSignal>();
            events.Signal(sessionId);

            string? line = null;
            for (var i = 0; i < 30; i++)
            {
                line = await ReadLineAsync(reader, readCts.Token);
                if (line == "event: changed")
                    break;
            }
            Assert.Equal("event: changed", line);
            var dataLine = await ReadLineAsync(reader, readCts.Token);
            var data = JsonSerializer.Deserialize<JsonElement>(dataLine["data: ".Length..]);
            Assert.Equal(sessionId, data.GetProperty("sessionId").GetGuid());
        }
        finally
        {
            ChatEndpoints.EventWaitInterval = old;
        }
    }

    [Fact]
    public async Task EventsStream_UnknownSession_NotFound()
    {
        await using var factory = new AuthApiFactory();
        var (client, _) = await OpenSessionAsync(factory);
        var response = await client.GetAsync($"/v1/chat/sessions/{Guid.NewGuid()}/events", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
    }


    [Fact]
    public async Task ForeignWorkstationOwner_ReadsPartsAndEvents_NotFound()
    {
        await using var factory = new AuthApiFactory();
        var (client, foreignSessionId) = await OpenForeignOwnedSessionAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var events = await client.GetAsync(
            $"/v1/chat/sessions/{foreignSessionId}/events", ct);
        Assert.Equal(HttpStatusCode.NotFound, events.StatusCode);

        using var parts = await client.GetAsync(
            $"/v1/chat/sessions/{foreignSessionId}/parts", ct);
        Assert.Equal(HttpStatusCode.NotFound, parts.StatusCode);
    }


    [Fact]
    public async Task EventsAndParts_ForeignSession_ReturnNotFound()
    {
        await using var factory = new AuthApiFactory();
        var (client, ownSessionId) = await OpenSessionAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        Guid foreignSessionId;

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
            using (TenantScope.EnterUnscoped())
            {
                var ownSession = await db.ChatSessions.IgnoreQueryFilters()
                    .SingleAsync(session => session.Id == ownSessionId, ct);
                var otherUser = User.Create(
                    "foreign-chat-owner",
                    $"foreign-chat-owner-{Guid.NewGuid():N}@beacon.local",
                    "hash");
                db.Users.Add(otherUser);
                var otherDevice = DaemonDevice.Create(
                    "other-workstation",
                    otherUser.Id,
                    "fp-" + Guid.NewGuid().ToString("N"),
                    "hash-" + Guid.NewGuid().ToString("N"),
                    "bcd_" + Guid.NewGuid().ToString("N"));
                db.DaemonDevices.Add(otherDevice);
                var foreignSession = ChatSession.Create(
                    ownSession.ProjectId,
                    otherDevice.Id,
                    "Private foreign session",
                    "/tmp/foreign");
                foreignSession.SetExternalSessionId("oc_foreign_owner");
                db.ChatSessions.Add(foreignSession);
                await db.SaveChangesAsync(ct);
                foreignSessionId = foreignSession.Id;
            }
        }

        using var eventsResponse = await client.GetAsync(
            $"/v1/chat/sessions/{foreignSessionId}/events", ct);
        Assert.Equal(HttpStatusCode.NotFound, eventsResponse.StatusCode);

        using var partsResponse = await client.GetAsync(
            $"/v1/chat/sessions/{foreignSessionId}/parts", ct);
        Assert.Equal(HttpStatusCode.NotFound, partsResponse.StatusCode);
    }

    [Fact]
    public async Task EventsStream_WithoutToken_Unauthorized()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var response = await client.GetAsync($"/v1/chat/sessions/{Guid.NewGuid()}/events", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task EventsStream_EmitsChangedAfterReadyWhenSignalRaces()
    {
        var old = ChatEndpoints.EventWaitInterval;
        ChatEndpoints.EventWaitInterval = TimeSpan.FromMilliseconds(200);
        try
        {
            await using var factory = new RacingSessionApiFactory();
            var (client, sessionId) = await OpenSessionAsync(factory);
            var ct = TestContext.Current.CancellationToken;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/chat/sessions/{sessionId}/events"), HttpCompletionOption.ResponseHeadersRead, readCts.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            await ReadLineAsync(reader, readCts.Token);
            await ReadLineAsync(reader, readCts.Token);
            Assert.Equal("event: ready", await ReadLineAsync(reader, readCts.Token));
            await ReadLineAsync(reader, readCts.Token);

            // The racing handler signalled before the stream loop armed its first wait, so the
            // version check must surface the missed edge as a changed event, not a heartbeat.
            string? line = null;
            for (var i = 0; i < 30; i++)
            {
                line = await ReadLineAsync(reader, readCts.Token);
                if (line == "event: changed")
                    break;
            }
            Assert.Equal("event: changed", line);
        }
        finally
        {
            ChatEndpoints.EventWaitInterval = old;
        }
    }

    [Fact]
    public async Task EventsStream_NoSignalWithinInterval_EmitsChanged()
    {
        var old = ChatEndpoints.EventWaitInterval;
        ChatEndpoints.EventWaitInterval = TimeSpan.FromMilliseconds(200);
        try
        {
            await using var factory = new AuthApiFactory();
            var (client, sessionId) = await OpenSessionAsync(factory);
            var ct = TestContext.Current.CancellationToken;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/chat/sessions/{sessionId}/events"), HttpCompletionOption.ResponseHeadersRead, readCts.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            await ReadLineAsync(reader, readCts.Token);
            await ReadLineAsync(reader, readCts.Token);
            Assert.Equal("event: ready", await ReadLineAsync(reader, readCts.Token));
            await ReadLineAsync(reader, readCts.Token);

            // No signal fires: after the wait interval elapses the stream must announce a
            // refresh (multi-replica evidence), not a heartbeat.
            string? line = null;
            for (var i = 0; i < 30; i++)
            {
                line = await ReadLineAsync(reader, readCts.Token);
                if (line == "event: changed")
                    break;
            }
            Assert.Equal("event: changed", line);
        }
        finally
        {
            ChatEndpoints.EventWaitInterval = old;
        }
    }
    private sealed class RacingSessionHandler : GetChatSessionHandler
    {
        private readonly ChatEventSignal _events;

        public RacingSessionHandler(IBeaconDbFactory dbFactory, ChatEventSignal events) : base(dbFactory)
        {
            _events = events;
        }

        public override async Task<Result<ChatSessionDto>> HandleAsync(GetChatSessionCommand command, CancellationToken ct = default)
        {
            var result = await base.HandleAsync(command, ct);
            if (result.Success)
                _events.Signal(command.Request.SessionId);
            return result;
        }
    }

    private sealed class RacingSessionApiFactory : AuthApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
                services.AddTransient<GetChatSessionHandler, RacingSessionHandler>());
        }
    }
}
