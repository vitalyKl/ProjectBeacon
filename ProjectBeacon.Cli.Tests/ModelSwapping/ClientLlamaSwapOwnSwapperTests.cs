namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Infrastructure.LlamaSwap;

public sealed class ClientLlamaSwapOwnSwapperTests
{
    [Fact]
    public async Task TickOwn_NoModels_StatusNotAvailable()
    {
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };
        await ll.TickAsync("models: {}", 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_SingleSwapModel_StatusAvailable()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.True(ll.Status.Available);
        Assert.True(ll.Status.Healthy);
        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.NotNull(ll.Status.LoadedModels);
        Assert.Single(ll.Status.LoadedModels);
    }

    [Fact]
    public async Task TickOwn_ConcurrentModel_AssignedBasePortPlusIndex()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("embed", "llama-server -m e.gguf", 0, 0, [], Concurrent: true),
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.True(ll.Status.Available);
        Assert.True(ll.Status.Healthy);
        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.NotNull(ll.Status.LoadedModels);
        Assert.Equal(2, ll.Status.LoadedModels!.Count);
    }

    [Fact]
    public async Task TickAsync_AttachedSpec_IsRoutedButNeverProcessManaged()
    {
        // TZ §7.7: Beacon never owns an attached endpoint's process. The runtime only
        // process-manages resident models and the single exclusive swap model.
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };
        await ll.TickAsync([
            new RuntimeModelSpec("attached-model", "llama-server -m a.gguf", 4096, 0, [], ModelResidencyPolicy.Attached),
            new RuntimeModelSpec("resident-model", "llama-server -m r.gguf", 4096, 0, [], ModelResidencyPolicy.Resident)
        ], 8080, CancellationToken.None);

        Assert.True(ll.Status.Available);
        Assert.NotNull(ll.Status.LoadedModels);
        var model = Assert.Single(ll.Status.LoadedModels!);
        Assert.Equal("resident-model", model.Name);
    }

    [Fact]
    public async Task TickOwn_ModelRemoved_StopsAndRemoves()
    {
        var yamlWith = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);
        var yamlWithout = "models: {}";

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yamlWith, 8080, CancellationToken.None);
        Assert.Equal("qwen", ll.Status.LoadedModel);

        await ll.TickAsync(yamlWithout, 8080, CancellationToken.None);
        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_InvalidYaml_StatusShowsParseError()
    {
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };
        await ll.TickAsync("models:\n  bad: not_yaml", 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.False(ll.Status.Healthy);
    }

    [Fact]
    public async Task TickOwn_MemoryReportedForRunningBackends()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.Equal("est 0 MiB", ll.Status.Memory);
    }

    [Fact]
    public async Task TickOwn_MemoryUsesEstimateNotWorkingSet()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.Equal("est 4 MiB", ll.Status.Memory);
    }

    [Fact]
    public async Task TickOwn_SkipsSwapModelWhenFreeVramBelowEstimate()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(1)
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_VramAdmissionRefusal_LogsDeferral()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);

        var logs = new List<string>();
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(1),
            Log = logs.Add
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.Contains(logs, line => line.Contains("qwen") && line.Contains("start deferred"));
    }

    [Fact]
    public async Task TickOwn_ModelResidencyFlagSelectsSharedQueueOrResidentPort()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("embed", "llama-server -m e.gguf", 0, 0, [], Concurrent: true),
            new LlamaSwapModelSpec("embed-fast", "llama-server -m ef.gguf", 0, 0, [], Concurrent: true),
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.True(ll.IsModelConcurrent("embed"));
        Assert.True(ll.IsModelConcurrent("embed-fast"));
        Assert.False(ll.IsModelConcurrent("qwen"));
        Assert.Equal("http://127.0.0.1:9000/v1", ll.GetOwnModelBaseUrl("embed"));
        Assert.Equal("http://127.0.0.1:9001/v1", ll.GetOwnModelBaseUrl("embed-fast"));
        Assert.Equal("http://127.0.0.1:8080/v1", ll.GetOwnModelBaseUrl("qwen"));
    }

    private sealed class FixedVram(long free) : IVramChecker
    {
        public Task<VramReading> ReadFreeAsync(CancellationToken ct) =>
            Task.FromResult(new VramReading(free, false));
    }

    private sealed class FailedVram : IVramChecker
    {
        public Task<VramReading> ReadFreeAsync(CancellationToken ct) =>
            Task.FromResult(new VramReading(-1, true));
    }

    [Fact]
    public async Task TickOwn_SkipsConcurrentModelWhenFreeVramBelowEstimate()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("embed", "llama-server -m e.gguf", 4096, 0, [], Concurrent: true),
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(1)
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "embed");
    }

    [Fact]
    public async Task TickOwn_DemandedModel_EvictsResidentHoldingItsVram()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("embed", "llama-server -m e.gguf", 4096, 0, [], Concurrent: true),
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);

        var logs = new List<string>();
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(6),
            Log = logs.Add
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        // The resident is admitted first (4 of 6 MiB), then the demanded model's reservation
        // counts that hold (4 + 4 > 6): demand outranks the idle resident, so it is evicted.
        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "embed");
        Assert.Contains(logs, line => line.Contains("embed") && line.Contains("VRAM pressure"));
    }

    [Fact]
    public async Task TickOwn_AdmissionUsesActualVramOfResidentBackend()
    {
        var qwen = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);
        var both = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []),
            new LlamaSwapModelSpec("embed", "llama-server -m e.gguf", 4096, 0, [], Concurrent: true)]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(100)
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(qwen, 8080, CancellationToken.None);
        ll.OwnBackend("qwen")!.SetActualVramMb(50);
        ll.VramChecker = new FixedVram(20);
        await ll.TickAsync(both, 8080, CancellationToken.None);

        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "embed");
    }

    [Fact]
    public async Task TickOwn_CheckerFailureWithEstimateDoesNotStart()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            VramChecker = new FailedVram()
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task NativeToolCallingWarning_AutoJinjaCommandDoesNotWarn()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m qwen.gguf", 0, 300, [])]);
        await using var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };

        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.Null(ll.NativeToolCallingWarning());
    }

    [Fact]
    public async Task NativeToolCallingWarning_ExplicitNoJinjaIsReported()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server --no-jinja -m qwen.gguf", 0, 300, [])]);
        await using var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true
        };

        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.Contains("qwen", ll.NativeToolCallingWarning());
    }

    private static string TwoModelYaml() => LlamaSwapConfigGenerator.Generate([
        new LlamaSwapModelSpec("alpha", "llama-server -m a.gguf", 0, 300, []),
        new LlamaSwapModelSpec("beta", "llama-server -m b.gguf", 0, 300, [])]);

    [Fact]
    public async Task TickOwn_NoDemand_LoadsNothing()
    {
        // No work, no memory: an idle machine holds no model until a request names one.
        var ll = new ClientLlamaSwap { SkipRealProcess = true };
        await ll.TickAsync(TwoModelYaml(), 8080, CancellationToken.None);
        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_PrefersDesiredSwapModel_NotFirstAlphabetical()
    {
        var ll = new ClientLlamaSwap { SkipRealProcess = true };
        ll.PreferSwapModel("beta");
        await ll.TickAsync(TwoModelYaml(), 8080, CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_SwapsToDesiredOnDemand()
    {
        var ll = new ClientLlamaSwap { SkipRealProcess = true };
        ll.PreferSwapModel("alpha");
        await ll.TickAsync(TwoModelYaml(), 8080, CancellationToken.None);
        Assert.Equal("alpha", ll.Status.LoadedModel);

        ll.PreferSwapModel("beta");
        await ll.TickAsync(TwoModelYaml(), 8080, CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "alpha");
    }

    [Fact]
    public async Task TickOwn_UnknownDesired_LoadsNothing()
    {
        var ll = new ClientLlamaSwap { SkipRealProcess = true };
        ll.PreferSwapModel("zzz");
        await ll.TickAsync(TwoModelYaml(), 8080, CancellationToken.None);
        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_TtlIdle_EvictsSwapModel_AndNextDemandReloads()
    {
        var clock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var logs = new List<string>();
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            UtcNow = () => clock,
            Log = logs.Add
        };
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 60, [])]);

        ll.PreferSwapModel("qwen");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);
        Assert.Equal("qwen", ll.Status.LoadedModel);

        clock = clock.AddSeconds(61);
        await ll.TickAsync(yaml, 8080, CancellationToken.None);
        Assert.Null(ll.Status.LoadedModel);
        Assert.Contains(logs, line => line.Contains("qwen") && line.Contains("idle"));

        // The eviction cleared the swap preference; the next demand loads the model again.
        await ll.EnsureSwapModelAsync("qwen", CancellationToken.None);
        Assert.Equal("qwen", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_TtlIdle_EvictsResident_StickyUntilTouched()
    {
        var clock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            UtcNow = () => clock
        };
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("embed", "llama-server -m e.gguf", 0, 60, [], Concurrent: true)]);

        await ll.TickAsync(yaml, 8080, CancellationToken.None);
        Assert.Equal("embed", ll.Status.LoadedModel);

        clock = clock.AddSeconds(61);
        await ll.TickAsync(yaml, 8080, CancellationToken.None);
        Assert.Null(ll.Status.LoadedModel);

        // Sticky: further ticks without a use keep the evicted resident unloaded.
        await ll.TickAsync(yaml, 8080, CancellationToken.None);
        Assert.Null(ll.Status.LoadedModel);

        ll.TouchModel("embed");
        await ll.TickAsync(yaml, 8080, CancellationToken.None);
        Assert.Equal("embed", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task EnsureSwapModelAsync_SetsPreferenceAndTicks()
    {
        var ll = new ClientLlamaSwap { SkipRealProcess = true };
        await ll.TickAsync(TwoModelYaml(), 8080, CancellationToken.None);
        Assert.Null(ll.Status.LoadedModel);

        await ll.EnsureSwapModelAsync("beta", CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "alpha");
    }

    [Fact]
    public async Task TickOwn_StructuredModels_AssignPortsAndResidencyWithoutYaml()
    {
        var models = new[]
        {
            new RuntimeModelSpec("embed", "llama-server -m e.gguf --port ${PORT}", 0, 0, [], ModelResidencyPolicy.Resident),
            new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])
        };

        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(models, 8080, CancellationToken.None);

        Assert.True(ll.Status.Available);
        Assert.True(ll.IsModelConcurrent("embed"));
        Assert.False(ll.IsModelConcurrent("qwen"));
        Assert.Equal("http://127.0.0.1:9000/v1", ll.GetOwnModelBaseUrl("embed"));
        Assert.Equal("http://127.0.0.1:8080/v1", ll.GetOwnModelBaseUrl("qwen"));
    }

    [Fact]
    public void AssignPort_ReplacesTemplateWithAssignedPortOnlyWhenPresent()
    {
        var templated = new RuntimeModelSpec("m", "llama-server --port ${PORT} -m m.gguf", 0, 0, []);
        Assert.Equal("llama-server --port 9001 -m m.gguf", ClientLlamaSwap.AssignPort(templated, 9001).LaunchCommand);

        var plain = new RuntimeModelSpec("m", "llama-server -m m.gguf", 0, 0, []);
        Assert.Same(plain, ClientLlamaSwap.AssignPort(plain, 9001));
    }
}
