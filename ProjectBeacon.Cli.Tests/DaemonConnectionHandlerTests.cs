namespace ProjectBeacon.Cli.Tests;

using System.Net;
using System.Net.Http.Headers;
using ProjectBeacon.Cli.Client;

/// <summary>
/// Unit tests for the control plane request handler: a per-request authorization must survive,
/// absolute third-party URLs must pass through untouched, and rebasing must keep .NET's
/// BaseAddress-combination semantics for routes and path-bearing snapshot URLs.
/// </summary>
public sealed class DaemonConnectionHandlerTests
{
    [Fact]
    public async Task Handler_KeepsAPerRequestAuthorization()
    {
        var holder = new DaemonConnectionHolder(new Uri("http://control.example/"), "bcd_device");
        var inner = new CapturingHandler();
        using var http = NewClient(holder, inner);
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/tasks/1/pipeline");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "bcn_harness");
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal("bcn_harness", inner.Captured!.Headers.Authorization!.Parameter);
        Assert.Equal("http://control.example/v1/tasks/1/pipeline", inner.Captured.RequestUri!.ToString());
    }

    [Fact]
    public async Task Handler_StampsTheSnapshotTokenOnBareRequests()
    {
        var holder = new DaemonConnectionHolder(new Uri("http://control.example/"), "bcd_device");
        var inner = new CapturingHandler();
        using var http = NewClient(holder, inner);
        using var response = await http.GetAsync("v1/devices/me/heartbeat", TestContext.Current.CancellationToken);

        Assert.Equal("bcd_device", inner.Captured!.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Handler_PassesAbsoluteThirdPartyUrlsThroughUntouched()
    {
        var holder = new DaemonConnectionHolder(new Uri("http://control.example/"), "bcd_device");
        var inner = new CapturingHandler();
        using var http = NewClient(holder, inner);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://provider.example:8080/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "provider_key");
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal("provider.example", inner.Captured!.RequestUri!.Host);
        Assert.Equal("http://provider.example:8080/models", inner.Captured.RequestUri.ToString());
        Assert.Equal("provider_key", inner.Captured.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Handler_RebasesOntoTheSnapshotAfterAConnectionChange()
    {
        var holder = new DaemonConnectionHolder(new Uri("http://old.example/"), "bcd_old");
        var inner = new CapturingHandler();
        using var http = NewClient(holder, inner); // BaseAddress stays old.example, like the locked client.
        holder.Set(new Uri("http://new.example/"), "bcd_new");
        using var response = await http.GetAsync("v1/devices/me/heartbeat", TestContext.Current.CancellationToken);

        Assert.Equal("http://new.example/v1/devices/me/heartbeat", inner.Captured!.RequestUri!.ToString());
        Assert.Equal("bcd_new", inner.Captured.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Handler_RebaseKeepsBaseAddressCombinationSemanticsForPathBearingUrls()
    {
        var holder = new DaemonConnectionHolder(new Uri("http://host.example/"), "bcd_device");
        var inner = new CapturingHandler();
        using var http = NewClient(holder, inner);
        holder.Set(new Uri("https://host.example/beacon/"), "bcd_device");
        using var response = await http.GetAsync("/v1/version", TestContext.Current.CancellationToken); // Root-absolute route.

        // .NET Uri-combination: a root-absolute route replaces the base path, so the request
        // lands on the root-mounted API exactly like HttpClient.BaseAddress resolution did.
        Assert.Equal("https://host.example/v1/version", inner.Captured!.RequestUri!.ToString());
    }

    private static HttpClient NewClient(DaemonConnectionHolder holder, CapturingHandler inner)
    {
        // The client's BaseAddress is frozen at creation, exactly like the production client.
        var baseAddress = holder.Snapshot.BaseAddress;
        return new HttpClient(new DaemonConnectionHandler(holder) { InnerHandler = inner })
        {
            BaseAddress = baseAddress
        };
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Captured { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Captured = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}