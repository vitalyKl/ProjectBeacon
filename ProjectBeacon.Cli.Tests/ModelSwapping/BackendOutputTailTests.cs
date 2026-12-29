namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class BackendOutputTailTests
{
    [Fact]
    public void Annotate_AppendsTail_WhenLinesCaptured()
    {
        var tail = new OutputTail();
        tail.Append("first");
        tail.Append("second");
        Assert.Equal("boom — last output: first | second.", tail.Annotate("boom."));
        Assert.Equal("plain — last output: first | second.", tail.Annotate("plain"));
    }

    [Fact]
    public void Annotate_KeepsMessage_WhenNothingCaptured()
    {
        var tail = new OutputTail();
        Assert.Equal("quiet", tail.Annotate("quiet"));
        tail.Append("   ");
        Assert.Equal("quiet", tail.Annotate("quiet"));
    }

    [Fact]
    public void Append_KeepsOnlyTheBoundedTail()
    {
        var tail = new OutputTail();
        for (var i = 0; i < 20; i++)
            tail.Append($"line{i}");
        var parts = tail.Snapshot().Split(" | ");
        Assert.Equal(8, parts.Length);
        Assert.Equal("line12", parts[0]);
        Assert.Equal("line19", parts[^1]);
    }

    [Fact]
    public async Task LlamaServerBackend_EarlyExit_ErrorAndLogCarryOutputTail()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var lines = new List<string>();
        var b = new LlamaServerBackend
        {
            Name = "tail-test",
            Port = 8097,
            SkipRealProcess = false,
            Log = msg => lines.Add(msg)
        };
        try
        {
            var spec = new RuntimeModelSpec("tail-test", "cmd /c echo beacon-tail-marker & exit 7", 0, 0, []);
            await b.StartAsync(spec, CancellationToken.None);
            Assert.Equal(BackendState.Faulted, b.State);
            Assert.Contains("exited early (code 7)", b.Error);
            Assert.Contains("beacon-tail-marker", b.Error);
            Assert.Contains(lines, l => l.Contains("last output") && l.Contains("beacon-tail-marker"));
        }
        finally
        {
            b.Dispose();
        }
    }

    [Fact]
    public async Task BasaltBackend_EarlyExit_ErrorCarriesOutputTail()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(Path.GetTempPath(), "beacon-basalt-tail-" + Guid.NewGuid().ToString("N"));
        var b = new BasaltBackend
        {
            Name = "tail-test",
            Port = 8096,
            ConfigRoot = root,
            HealthPollDelay = TimeSpan.FromMilliseconds(50)
        };
        try
        {
            var spec = new RuntimeModelSpec("tail-test", "cmd /c echo basalt-tail-marker --model pack.basalt & exit 3", 0, 0, []);
            await b.StartAsync(spec, CancellationToken.None);
            Assert.Equal(BackendState.Faulted, b.State);
            Assert.Contains("exited early (code 3)", b.Error);
            Assert.Contains("basalt-tail-marker", b.Error);
        }
        finally
        {
            b.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }
}