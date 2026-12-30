namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using System.Net;
using System.Text;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class BasaltBackendTests : IDisposable
{
    private readonly List<BasaltBackend> _backends = [];

    private BasaltBackend NewBackend(int port = 8100, HttpMessageHandler? handler = null)
    {
        var b = handler is null
            ? new BasaltBackend { Name = "test", Port = port, SkipRealProcess = true }
            : new BasaltBackend(handler) { Name = "test", Port = port };
        _backends.Add(b);
        return b;
    }

    private static RuntimeModelSpec Spec(
        string name = "test",
        string command = "basalt serve --model C:\\packs\\q.basalt",
        int contextSize = 4096,
        IReadOnlyList<string>? extraFlags = null) =>
        new(name, command, contextSize, 300, extraFlags ?? []);

    [Fact]
    public void TryBuild_PackFromCommand_StripsModelConfigPortTokens()
    {
        var spec = Spec(command: "basalt serve --model C:\\packs\\q.basalt --port 1 --config x.json --host 0.0.0.0");

        var plan = BasaltLaunchPlan.TryBuild(spec);

        Assert.NotNull(plan);
        Assert.Equal("basalt", plan!.Exe);
        Assert.Equal("C:\\packs\\q.basalt", plan.PackPath);
        Assert.Equal(["serve", "--host", "0.0.0.0"], plan.ServeArgs);
    }

    [Fact]
    public void TryBuild_PackFromCommandWithMirroredExtraFlags_ResolvesAndStrips()
    {
        // Wire shape: the built command already carries the row's flags; the raw list mirrors them.
        var spec = Spec(command: "basalt serve --model p.basalt", extraFlags: ["--model", "p.basalt"]);

        var plan = BasaltLaunchPlan.TryBuild(spec);

        Assert.NotNull(plan);
        Assert.Equal("p.basalt", plan!.PackPath);
        Assert.Equal(["serve"], plan.ServeArgs);
    }

    [Fact]
    public void TryBuild_SpacedExtraFlagEntries_RidePrebuiltCommandTokensOnly()
    {
        // A spaced entry appended again becomes one argv element the Basalt engine rejects
        // ("--gpu 0 is not an engine flag"); the prebuilt command already splits it into words.
        var spec = Spec(
            command: "basalt serve --model p.basalt --gpu 0 --grammar on",
            extraFlags: ["--gpu 0", "--grammar on"]);

        var plan = BasaltLaunchPlan.TryBuild(spec);

        Assert.NotNull(plan);
        Assert.Equal("p.basalt", plan!.PackPath);
        Assert.Equal(["serve", "--gpu", "0", "--grammar", "on"], plan.ServeArgs);
    }

    [Fact]
    public void TryBuild_EqualsForms_Stripped()
    {
        var spec = Spec(command: "basalt --model=p.basalt --config=c.json --port=9");

        var plan = BasaltLaunchPlan.TryBuild(spec);

        Assert.NotNull(plan);
        Assert.Equal("p.basalt", plan!.PackPath);
        Assert.Empty(plan.ServeArgs);
    }

    [Fact]
    public void TryBuild_PortValueFlag_ConsumesNextToken()
    {
        var spec = Spec(command: "basalt serve --port 9 --model p.basalt --host 127.0.0.1");

        var plan = BasaltLaunchPlan.TryBuild(spec);

        Assert.NotNull(plan);
        Assert.Equal("p.basalt", plan!.PackPath);
        Assert.Equal(["serve", "--host", "127.0.0.1"], plan.ServeArgs);
    }

    [Fact]
    public void TryBuild_NoPack_PackPathNull()
    {
        var plan = BasaltLaunchPlan.TryBuild(Spec(command: "basalt serve"));

        Assert.NotNull(plan);
        Assert.Null(plan!.PackPath);
    }

    [Fact]
    public void TryBuild_EmptyCommand_Null()
    {
        Assert.Null(BasaltLaunchPlan.TryBuild(Spec(command: "   ")));
    }

    [Fact]
    public void BuildConfigJson_Shape()
    {
        var json = BasaltBackend.BuildConfigJson(Spec(), "C:\\packs\\q.basalt", 9000);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("version").GetInt32());
        var model = root.GetProperty("models")[0];
        Assert.Equal("C:\\packs\\q.basalt", model.GetProperty("model").GetString());
        Assert.Equal("test", model.GetProperty("alias").GetString());
        Assert.Equal(4096, model.GetProperty("max-context").GetInt32());
        Assert.Equal(9000, root.GetProperty("server").GetProperty("port").GetInt32());
    }

    [Fact]
    public void BuildConfigJson_UsesProviderAliasNotEngineQualifiedRuntimeKey()
    {
        var spec = Spec(name: "basalt/Muse") with { ModelName = "Muse" };
        var json = BasaltBackend.BuildConfigJson(spec, "C:\\\\packs\\\\muse.basalt", 9000);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("Muse", doc.RootElement.GetProperty("models")[0].GetProperty("alias").GetString());
    }

    [Fact]
    public void BuildConfigJson_ZeroContext_OmitsMaxContext()
    {
        var json = BasaltBackend.BuildConfigJson(Spec(contextSize: 0), "p.basalt", 9000);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var model = doc.RootElement.GetProperty("models")[0];
        Assert.False(model.TryGetProperty("max-context", out _));
    }

    [Fact]
    public void BuildConfigJson_EscapesAlias()
    {
        var json = BasaltBackend.BuildConfigJson(Spec(name: "q\"wen\n"), "p.basalt", 9000);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("q\"wen\n", doc.RootElement.GetProperty("models")[0].GetProperty("alias").GetString());
    }

    [Theory]
    [InlineData("""{"loaded":true}""", true)]
    [InlineData("""{"loaded":true,"progress":0.5}""", true)]
    [InlineData("""{"loaded":false}""", false)]
    [InlineData("{}", false)]
    [InlineData("not json", false)]
    [InlineData("[]", false)]
    public void IsLoadedBody_RequiresLoadedTrue(string body, bool expected)
    {
        Assert.Equal(expected, BasaltBackend.IsLoadedBody(body));
    }

    [Fact]
    public async Task HealthCheckAsync_UsesLoadedFlagNotStatusCode()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("""{"message":"loading"}""", Encoding.UTF8, "application/json")
        });
        var b = NewBackend(handler: handler);

        Assert.False(await b.HealthCheckAsync(CancellationToken.None));

        handler.Responder = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"loaded":true}""", Encoding.UTF8, "application/json")
        };
        Assert.True(await b.HealthCheckAsync(CancellationToken.None));

        handler.Responder = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"loaded":false}""", Encoding.UTF8, "application/json")
        };
        Assert.False(await b.HealthCheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StartAsync_SkipRealProcess_TransitionsToReady()
    {
        var b = NewBackend();
        await b.StartAsync(Spec(), CancellationToken.None);

        Assert.Equal(BackendState.Ready, b.State);
        Assert.Null(b.Error);
        // The pack file does not exist on disk, so the estimate falls back to the context cap.
        Assert.Equal(4, b.EstimatedVramMb);
        Assert.Equal(b.EstimatedVramMb, b.VramFootprintMb);
    }

    [Fact]
    public void ParseGpuMemoryUsedBytes_SumsExactSamplesOnly()
    {
        const string body = """
        # HELP basalt_gpu_memory_used_bytes Used GPU memory.
        # TYPE basalt_gpu_memory_used_bytes gauge
        basalt_gpu_memory_used_bytes{gpu="0",name="NVIDIA GeForce RTX 5090"} 3145728
        basalt_gpu_memory_used_bytes{gpu="1",name="NVIDIA GeForce RTX 4090"} 1048576
        basalt_gpu_memory_used_bytes_peak 999999999
        basalt_requests_running 3
        basalt_requests_waiting{reason="queue"} 0
        """;

        Assert.Equal(4194304, BasaltBackend.ParseGpuMemoryUsedBytes(body));
    }

    [Fact]
    public async Task HealthCheckAsync_MetricsDriveActualFirstFootprint()
    {
        var handler = new RoutingHandler();
        var b = new BasaltBackend(handler) { Name = "test", Port = 8100, SkipRealProcess = true };
        _backends.Add(b);
        await b.StartAsync(Spec(), CancellationToken.None);
        Assert.Equal(4, b.EstimatedVramMb);

        handler.Responder = req => req.RequestUri!.AbsolutePath == "/health"
            ? Json("""{"loaded":true}""")
            : Text("basalt_gpu_memory_used_bytes{gpu=\"0\"} 2097152\n");
        Assert.True(await b.HealthCheckAsync(CancellationToken.None));
        Assert.Equal(2, b.ActualVramMb);
        Assert.Equal(2, b.VramFootprintMb);

        handler.Responder = req => req.RequestUri!.AbsolutePath == "/health"
            ? Json("""{"loaded":true}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound);
        Assert.True(await b.HealthCheckAsync(CancellationToken.None));
        Assert.Equal(0, b.ActualVramMb);
        Assert.Equal(4, b.VramFootprintMb);
    }

    [Fact]
    public async Task StartAsync_MissingPack_FaultsWithoutLaunching()
    {
        var b = new BasaltBackend { Name = "test", Port = 8100 };
        _backends.Add(b);

        await b.StartAsync(Spec(command: "basalt serve"), CancellationToken.None);

        Assert.Equal(BackendState.Faulted, b.State);
        Assert.Contains("--model", b.Error, StringComparison.Ordinal);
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

    private sealed class RoutingHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Responder(request));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/plain")
    };
}