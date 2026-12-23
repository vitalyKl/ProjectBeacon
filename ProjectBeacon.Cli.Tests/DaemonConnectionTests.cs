namespace ProjectBeacon.Cli.Tests;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using ProjectBeacon.Cli.Client;

/// <summary>
/// Criminal tests for F1: a control plane URL or device token change on a live daemon must be
/// observed by every request as one consistent generation, must not throw against the HttpClient
/// whose properties lock after the first request, and must not affect requests already in flight.
/// </summary>
public sealed class DaemonConnectionTests : IDisposable
{
    private readonly string _dir;

    public DaemonConnectionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "beacon-daemon-connection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task SetConnection_DuringLiveCycles_EveryRequestCarriesOneConsistentGeneration()
    {
        var connection = new DaemonConnectionHolder(new Uri("http://old.example/"), "bcd_old");
        var observed = new ConcurrentQueue<ObservedRequest>();
        using var http = NewClient(connection, observed, TimeSpan.Zero);
        await using var llama = new ClientLlamaSwap { SkipRealProcess = true, ConfigFile = Path.Combine(_dir, "config.yaml") };
        await using var daemon = new WorkstationDaemon(http, llama, () => new WorkstationSettings(), connection: connection);
        daemon.HeartbeatInterval = TimeSpan.FromMilliseconds(25);
        daemon.CommandErrorDelay = TimeSpan.FromMilliseconds(25);
        daemon.ErrorBackoffInterval = TimeSpan.FromMilliseconds(25);

        using var cts = new CancellationTokenSource();
        var run = daemon.RunAsync(cts.Token);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        daemon.SetConnection("http://new.example", "bcd_new");
        await Task.Delay(150, TestContext.Current.CancellationToken);
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }

        Assert.NotEmpty(observed);
        Assert.Contains(observed, o => o.Host == "old.example" && o.Token == "bcd_old");
        Assert.Contains(observed, o => o.Host == "new.example" && o.Token == "bcd_new");
        Assert.All(observed, o =>
        {
            if (o.Host == "old.example")
                Assert.Equal("bcd_old", o.Token);
            else
            {
                Assert.Equal("new.example", o.Host);
                Assert.Equal("bcd_new", o.Token);
            }
        });
    }

    [Fact]
    public async Task SetConnection_InFlightRequest_KeepsTheSnapshotItStartedWith()
    {
        var connection = new DaemonConnectionHolder(new Uri("http://old.example/"), "bcd_old");
        var observed = new ConcurrentQueue<ObservedRequest>();
        using var http = NewClient(connection, observed, TimeSpan.FromMilliseconds(300));
        await using var llama = new ClientLlamaSwap { SkipRealProcess = true, ConfigFile = Path.Combine(_dir, "config.yaml") };
        await using var daemon = new WorkstationDaemon(http, llama, () => new WorkstationSettings(), connection: connection);
        daemon.HeartbeatInterval = TimeSpan.FromMilliseconds(25);
        daemon.CommandErrorDelay = TimeSpan.FromMilliseconds(25);
        daemon.ErrorBackoffInterval = TimeSpan.FromMilliseconds(25);

        using var cts = new CancellationTokenSource();
        var run = daemon.RunAsync(cts.Token);
        await Task.Delay(60, TestContext.Current.CancellationToken); // Requests are in flight inside the handler's 300ms window.
        daemon.SetConnection("http://new.example", "bcd_new");
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }

        Assert.NotEmpty(observed);
        var first = observed.First();
        Assert.Equal("old.example", first.Host);
        Assert.Equal("bcd_old", first.Token);
        Assert.DoesNotContain(observed, o => o.Host == "new.example" && o.Token == "bcd_old");
        Assert.DoesNotContain(observed, o => o.Host == "old.example" && o.Token == "bcd_new");
    }

    [Fact]
    public async Task SetConnection_WhileCyclesRun_DoesNotThrowAgainstTheLockedHttpClient()
    {
        var connection = new DaemonConnectionHolder(new Uri("http://old.example/"), "bcd_old");
        var observed = new ConcurrentQueue<ObservedRequest>();
        using var http = NewClient(connection, observed, TimeSpan.Zero);
        await using var llama = new ClientLlamaSwap { SkipRealProcess = true, ConfigFile = Path.Combine(_dir, "config.yaml") };
        await using var daemon = new WorkstationDaemon(http, llama, () => new WorkstationSettings(), connection: connection);

        using var cts = new CancellationTokenSource();
        var run = daemon.RunAsync(cts.Token);
        await Task.Delay(100, TestContext.Current.CancellationToken); // The cycles already sent requests; the HttpClient is locked.

        var ex = Record.Exception(() => daemon.SetConnection("http://new.example", "bcd_new"));
        Assert.Null(ex);
        Assert.Equal("http://new.example", daemon.Snapshot.Url);
        Assert.Equal(new Uri("http://new.example/"), connection.Snapshot.BaseAddress);
        Assert.Equal("bcd_new", connection.Snapshot.Token);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    private static HttpClient NewClient(
        DaemonConnectionHolder connection,
        ConcurrentQueue<ObservedRequest> observed,
        TimeSpan delay) =>
        new(new DaemonConnectionHandler(connection) { InnerHandler = new RecordingHandler(observed, delay, Stopwatch.StartNew()) })
        {
            BaseAddress = connection.Snapshot.BaseAddress
        };

    private sealed record ObservedRequest(string Host, string? Token, long AtMs);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private static readonly TimeSpan MinimumPollDelay = TimeSpan.FromMilliseconds(10);
        private readonly ConcurrentQueue<ObservedRequest> _observed;
        private readonly TimeSpan _delay;
        private readonly Stopwatch _stopwatch;

        public RecordingHandler(ConcurrentQueue<ObservedRequest> observed, TimeSpan delay, Stopwatch stopwatch)
        {
            _observed = observed;
            _delay = delay;
            _stopwatch = stopwatch;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The delay ignores the caller's token on purpose: a request already in flight must
            // survive the connection change and complete, exactly like a slow control-plane
            // response. The 10ms floor keeps the claim endpoint from hot-looping: the command
            // loop re-polls immediately after a 204, so an undelayed stub would spin unbounded.
            var delay = _delay > MinimumPollDelay ? _delay : MinimumPollDelay;
            await Task.Delay(delay, CancellationToken.None);

            _observed.Enqueue(new ObservedRequest(
                request.RequestUri!.Host,
                request.Headers.Authorization?.Parameter,
                _stopwatch.ElapsedMilliseconds));

            // The claim endpoint answers 204 so the command loop never dispatches a command wire;
            // every other endpoint answers an empty 200 JSON object.
            if (request.RequestUri!.AbsolutePath.Contains("claim", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        }
    }
}