namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using System.Diagnostics;
using System.Net;
using System.Text;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class StrataBackendTests : IDisposable
{
    private readonly List<StrataBackend> _backends = [];

    private StrataBackend NewBackend(int port = 8120, HttpMessageHandler? handler = null)
    {
        var b = handler is null
            ? new StrataBackend { Name = "test", Port = port, SkipRealProcess = true }
            : new StrataBackend(handler) { Name = "test", Port = port };
        b.HealthPollDelay = TimeSpan.FromMilliseconds(10);
        b.HealthTimeout = TimeSpan.FromMilliseconds(200);
        _backends.Add(b);
        return b;
    }

    private static RuntimeModelSpec Spec(
        string command = "strata launch --family qwen --model q2_0",
        int contextSize = 32768) =>
        new("test", command, contextSize, 0, []);

    private StrataBackend ServingBackend(int port = 8120, HttpMessageHandler? handler = null)
    {
        var b = new StrataBackend(handler ?? new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            Name = "test",
            Port = port
        };
        b.HealthPollDelay = TimeSpan.FromMilliseconds(10);
        b.HealthTimeout = TimeSpan.FromMilliseconds(500);
        b.LaunchRunner = RunOk;
        _backends.Add(b);
        return b;
    }

    private StrataBackend NewCliBackend(int port = 8120)
    {
        var b = new StrataBackend { Name = "test", Port = port };
        b.HealthPollDelay = TimeSpan.FromMilliseconds(10);
        b.HealthTimeout = TimeSpan.FromMilliseconds(200);
        _backends.Add(b);
        return b;
    }

    private static Task<(int ExitCode, string StdOut, string StdErr, bool TimedOut)> RunOk(
        ProcessStartInfo info, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult((0, """{"url":"http://127.0.0.1:8120"}""", string.Empty, false));

    [Fact]
    public void TryBuild_AppendsOwnedControlForm()
    {
        var plan = StrataLaunchPlan.TryBuild(Spec(command: "strata launch --family qwen --model q2_0 --port 9000"), 8123);

        Assert.NotNull(plan);
        Assert.Equal("strata", plan!.Exe);
        Assert.Equal(
            ["launch", "--family", "qwen", "--model", "q2_0", "--yes", "--no-tui", "--output", "json", "--port", "8123"],
            plan.Args);
    }

    [Fact]
    public void TryBuild_PrebuiltCommandFlags_RidePassThroughWithoutDuplication()
    {
        // Stage-6 design §7 Q6: expert/PLE flags ride the generic pass-through. The wire's built
        // command already carries them and the raw row flags mirror them, so they must not be
        // appended a second time; control tokens inside are still stripped so Beacon's form wins.
        var spec = new RuntimeModelSpec(
            "test",
            "strata launch --family qwen --ctx 4096 --yes --port 1",
            32768,
            0,
            ["--ctx", "4096", "--yes", "--port", "1"]);

        var plan = StrataLaunchPlan.TryBuild(spec, 8123);

        Assert.NotNull(plan);
        Assert.Equal(
            ["launch", "--family", "qwen", "--ctx", "4096", "--yes", "--no-tui", "--output", "json", "--port", "8123"],
            plan!.Args);
    }

    [Fact]
    public void StripControlArgs_RemovesOwnedFlagsAndVerbs()
    {
        var kept = StrataLaunchPlan.StripControlArgs(
            ["--yes", "--no-tui", "--output", "json", "--plan", "--status", "--stop", "--show-key", "--output=text", "--port=1", "--family", "q"]);

        Assert.Equal(["--family", "q"], kept);
    }

    [Fact]
    public void TryBuild_EmptyCommand_Null()
    {
        Assert.Null(StrataLaunchPlan.TryBuild(Spec(command: "  "), 8123));
    }

    [Fact]
    public async Task StartAsync_SkipRealProcess_TransitionsToReady()
    {
        var b = NewBackend();
        await b.StartAsync(Spec(), CancellationToken.None);

        Assert.Equal(BackendState.Ready, b.State);
        Assert.Null(b.Error);
        Assert.Equal(32, b.EstimatedVramMb);
        Assert.Equal(b.EstimatedVramMb, b.VramFootprintMb);
        // No confirmed metrics source yet (stage-6 design §7 Q3): the estimate stays in charge.
        Assert.Equal(0, b.ActualVramMb);
    }

    [Fact]
    public async Task StartAsync_LaunchFails_FaultsWithStderrExcerpt()
    {
        var b = NewCliBackend();
        b.LaunchRunner = (_, _, _) => Task.FromResult((1, string.Empty, "download failed", false));

        await b.StartAsync(Spec(), CancellationToken.None);

        Assert.Equal(BackendState.Faulted, b.State);
        Assert.Contains("exit 1", b.Error, StringComparison.Ordinal);
        Assert.Contains("download failed", b.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_LaunchTimesOut_Faults()
    {
        var b = NewCliBackend();
        b.LaunchRunner = (_, _, _) => Task.FromResult((0, string.Empty, string.Empty, true));

        await b.StartAsync(Spec(), CancellationToken.None);

        Assert.Equal(BackendState.Faulted, b.State);
        Assert.Contains("timed out", b.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_LaunchSucceeds_ProbesReadyAndLogsAddress()
    {
        var lines = new List<string>();
        var b = ServingBackend();
        b.Log = lines.Add;

        await b.StartAsync(Spec(), CancellationToken.None);

        Assert.Equal(BackendState.Ready, b.State);
        Assert.Contains(lines, l => l.Contains("url=http://127.0.0.1:8120", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartAsync_HealthNeverAnswers_Faults()
    {
        var b = new StrataBackend(new StubHandler(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)))
        {
            Name = "test",
            Port = 8120
        };
        b.HealthPollDelay = TimeSpan.FromMilliseconds(10);
        b.HealthTimeout = TimeSpan.FromMilliseconds(100);
        b.LaunchRunner = RunOk;
        _backends.Add(b);

        await b.StartAsync(Spec(), CancellationToken.None);

        Assert.Equal(BackendState.Faulted, b.State);
        Assert.Contains("did not become healthy", b.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_ReadyButDead_RelaunchesThroughCli()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK));
        var launches = 0;
        var b = ServingBackend(handler: handler);
        b.LaunchRunner = (info, timeout, ct) =>
        {
            launches++;
            return RunOk(info, timeout, ct);
        };

        await b.StartAsync(Spec(), CancellationToken.None);
        Assert.Equal(BackendState.Ready, b.State);

        // The detached server dies: the probe fails and the next start relaunches through the CLI.
        handler.Responder = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        b.HealthTimeout = TimeSpan.FromMilliseconds(50);
        await b.StartAsync(Spec(), CancellationToken.None);

        Assert.Equal(2, launches);
        Assert.Equal(BackendState.Faulted, b.State);
    }

    [Fact]
    public async Task HealthCheckAsync_ProbesModelsEndpoint()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK));
        var b = NewBackend(handler: handler);

        Assert.True(await b.HealthCheckAsync(CancellationToken.None));

        handler.Responder = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("", Encoding.UTF8, "application/json")
        };
        Assert.False(await b.HealthCheckAsync(CancellationToken.None));
    }

    public void Dispose()
    {
        foreach (var b in _backends)
            b.Dispose();
    }

    private sealed class StubHandler(Func<HttpResponseMessage> responder) : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Responder { get; set; } = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Responder());
    }
}