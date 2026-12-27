namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class LlamaServerBackendTests : IDisposable
{
    private readonly List<LlamaServerBackend> _backends = [];

    private LlamaServerBackend NewBackend(int port = 8080)
    {
        var b = new LlamaServerBackend
        {
            Name = "test",
            Port = port,
            SkipRealProcess = true
        };
        _backends.Add(b);
        return b;
    }

    private static RuntimeModelSpec Spec(string name = "test") =>
        new(name, "llama-server -m test.gguf", 4096, 300, []);

    [Fact]
    public void InitialState_IsIdle()
    {
        var b = NewBackend();
        Assert.Equal(BackendState.Idle, b.State);
        Assert.Null(b.Error);
        Assert.Equal(0, b.VramFootprintMb);
    }

    [Fact]
    public async Task StartAsync_SkipRealProcess_TransitionsToReady()
    {
        var b = NewBackend();
        await b.StartAsync(Spec(), CancellationToken.None);
        Assert.Equal(BackendState.Ready, b.State);
        Assert.Null(b.Error);
        Assert.Equal(0, b.ActualVramMb);
        Assert.Equal(0, b.WorkingSetMb);
        Assert.Equal(4, b.EstimatedVramMb);
        Assert.Equal(b.EstimatedVramMb, b.VramFootprintMb);
    }

    [Fact]
    public async Task StartAsync_Idempotent_WhenAlreadyReady()
    {
        var b = NewBackend();
        await b.StartAsync(Spec(), CancellationToken.None);
        await b.StartAsync(Spec(), CancellationToken.None);
        Assert.Equal(BackendState.Ready, b.State);
    }

    [Fact]
    public async Task StopAsync_SkipRealProcess_TransitionsToIdle()
    {
        var b = NewBackend();
        await b.StartAsync(Spec(), CancellationToken.None);
        await b.StopAsync(CancellationToken.None);
        Assert.Equal(BackendState.Idle, b.State);
        Assert.Equal(0, b.VramFootprintMb);
    }

    [Fact]
    public async Task StartAsync_EmptyCommand_Faults()
    {
        var b = new LlamaServerBackend { Name = "bad", Port = 8080, SkipRealProcess = false };
        _backends.Add(b);
        await b.StartAsync(new RuntimeModelSpec("bad", "", 0, 0, []), CancellationToken.None);
        Assert.Equal(BackendState.Faulted, b.State);
        Assert.Contains("empty launch command", b.Error);
    }

    [Fact]
    public void Endpoint_EqualsPort()
    {
        var b = NewBackend(9123);
        Assert.Equal(9123, b.Endpoint);
    }

    [Fact]
    public async Task StartAsync_PortBusy_FaultsWithDiagnosticAndDoesNotLaunch()
    {
        var b = new LlamaServerBackend
        {
            Name = "busy",
            Port = 8080,
            SkipRealProcess = false,
            PortHolderProbe = _ => 4242
        };
        _backends.Add(b);
        await b.StartAsync(new RuntimeModelSpec("busy", "llama-server -m x.gguf", 0, 0, []), CancellationToken.None);
        Assert.Equal(BackendState.Faulted, b.State);
        Assert.Contains("port 8080", b.Error);
        Assert.Contains("4242", b.Error);
    }

    [Fact]
    public async Task StartAsync_RechecksPortOnEachAttempt()
    {
        var probes = 0;
        var b = new LlamaServerBackend
        {
            Name = "recheck",
            Port = 8081,
            SkipRealProcess = false,
            PortHolderProbe = _ => Interlocked.Increment(ref probes) == 1 ? 4242 : 0
        };
        _backends.Add(b);
        var spec = new RuntimeModelSpec("recheck", "beacon-test-missing-exe -m x.gguf", 0, 0, []);
        await b.StartAsync(spec, CancellationToken.None);
        Assert.Contains("port 8081", b.Error);
        await b.StartAsync(spec, CancellationToken.None);
        Assert.DoesNotContain("port", b.Error);
        Assert.Equal(2, probes);
    }

    public void Dispose()
    {
        foreach (var b in _backends)
            b.Dispose();
    }
}
