namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Infrastructure.ModelRuntime;

public sealed class ClientModelRuntimeTests
{
    private static IReadOnlyList<RuntimeModelSpec> Specs(params ModelSpec[] models)
        => models.Select(m => RuntimeModelSpec.FromLegacy(m)).ToList();

    [Fact]
    public async Task Tick_NoModels_StatusNotAvailable()
    {
        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true
        };
        await ll.TickAsync(Specs(), 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task Tick_SingleSwapModel_StatusAvailable()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 0, 300, []));

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.True(ll.Status.Available);
        Assert.True(ll.Status.Healthy);
        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.NotNull(ll.Status.LoadedModels);
        Assert.Single(ll.Status.LoadedModels);
    }

    [Fact]
    public async Task Tick_ConcurrentModel_AssignedBasePortPlusIndex()
    {
        var specs = Specs(
            new ModelSpec("embed", "llama-server -m e.gguf", 0, 0, [], Concurrent: true),
            new ModelSpec("qwen", "llama-server -m q.gguf", 0, 300, []));

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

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
        var ll = new ClientModelRuntime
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
    public async Task Tick_ModelRemoved_StopsAndRemoves()
    {
        var withModels = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 0, 300, []));
        var withoutModels = Specs();

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(withModels, 8080, CancellationToken.None);
        Assert.Equal("qwen", ll.Status.LoadedModel);

        await ll.TickAsync(withoutModels, 8080, CancellationToken.None);
        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task Tick_MemoryReportedForRunningBackends()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 0, 300, []));

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Equal("est 0 MiB", ll.Status.Memory);
    }

    [Fact]
    public async Task Tick_MemoryUsesEstimateNotWorkingSet()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []));

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Equal("est 4 MiB", ll.Status.Memory);
    }

    [Fact]
    public async Task Tick_SkipsSwapModelWhenFreeVramBelowEstimate()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []));

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(1)
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task Tick_VramAdmissionRefusal_LogsDeferral()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []));

        var logs = new List<string>();
        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(1),
            Log = logs.Add
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Contains(logs, line => line.Contains("qwen") && line.Contains("start deferred"));
    }

    [Fact]
    public async Task Tick_ModelResidencyFlagSelectsSharedQueueOrResidentPort()
    {
        var specs = Specs(
            new ModelSpec("embed", "llama-server -m e.gguf", 0, 0, [], Concurrent: true),
            new ModelSpec("embed-fast", "llama-server -m ef.gguf", 0, 0, [], Concurrent: true),
            new ModelSpec("qwen", "llama-server -m q.gguf", 0, 300, []));

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.True(ll.IsModelConcurrent("embed"));
        Assert.True(ll.IsModelConcurrent("embed-fast"));
        Assert.False(ll.IsModelConcurrent("qwen"));
        Assert.Equal("http://127.0.0.1:9000/v1", ll.GetModelBaseUrl("embed"));
        Assert.Equal("http://127.0.0.1:9001/v1", ll.GetModelBaseUrl("embed-fast"));
        Assert.Equal("http://127.0.0.1:8080/v1", ll.GetModelBaseUrl("qwen"));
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
    public async Task Tick_SkipsConcurrentModelWhenFreeVramBelowEstimate()
    {
        var specs = Specs(
            new ModelSpec("embed", "llama-server -m e.gguf", 4096, 0, [], Concurrent: true),
            new ModelSpec("qwen", "llama-server -m q.gguf", 0, 300, []));

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(1)
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "embed");
    }

    [Fact]
    public async Task Tick_DemandedModel_EvictsResidentHoldingItsVram()
    {
        var specs = Specs(
            new ModelSpec("embed", "llama-server -m e.gguf", 4096, 0, [], Concurrent: true),
            new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []));

        var logs = new List<string>();
        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(6),
            Log = logs.Add
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        // The resident is admitted first (4 of 6 MiB), then the demanded model's reservation
        // counts that hold (4 + 4 > 6): demand outranks the idle resident, so it is evicted.
        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "embed");
        Assert.Contains(logs, line => line.Contains("embed") && line.Contains("VRAM pressure"));
    }

    [Fact]
    public async Task Tick_AdmissionUsesActualVramOfResidentBackend()
    {
        var qwen = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []));
        var both = Specs(
            new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []),
            new ModelSpec("embed", "llama-server -m e.gguf", 4096, 0, [], Concurrent: true));

        var ll = new ClientModelRuntime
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
    public async Task Tick_CheckerFailureWithEstimateDoesNotStart()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []));

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            VramChecker = new FailedVram()
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task NativeToolCallingWarning_AutoJinjaCommandDoesNotWarn()
    {
        // The server delivers the generator-processed command (jinja auto-added), as in production.
        var processed = LaunchCommandBuilder.BuildCommand(
            new ModelSpec("qwen", "llama-server -m qwen.gguf", 0, 300, []));
        var specs = Specs(new ModelSpec("qwen", processed, 0, 300, []));
        await using var ll = new ClientModelRuntime
        {
            SkipRealProcess = true
        };

        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Null(ll.NativeToolCallingWarning());
    }

    [Fact]
    public async Task NativeToolCallingWarning_ExplicitNoJinjaIsReported()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server --no-jinja -m qwen.gguf", 0, 300, []));
        await using var ll = new ClientModelRuntime
        {
            SkipRealProcess = true
        };

        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Contains("qwen", ll.NativeToolCallingWarning());
    }

    private static IReadOnlyList<RuntimeModelSpec> TwoModelSpecs() => Specs(
        new ModelSpec("alpha", "llama-server -m a.gguf", 0, 300, []),
        new ModelSpec("beta", "llama-server -m b.gguf", 0, 300, []));

    [Fact]
    public async Task Tick_NoDemand_LoadsNothing()
    {
        // No work, no memory: an idle machine holds no model until a request names one.
        var ll = new ClientModelRuntime { SkipRealProcess = true };
        await ll.TickAsync(TwoModelSpecs(), 8080, CancellationToken.None);
        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task Tick_PrefersDesiredSwapModel_NotFirstAlphabetical()
    {
        var ll = new ClientModelRuntime { SkipRealProcess = true };
        ll.PreferSwapModel("beta");
        await ll.TickAsync(TwoModelSpecs(), 8080, CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task Tick_SwapsToDesiredOnDemand()
    {
        var ll = new ClientModelRuntime { SkipRealProcess = true };
        ll.PreferSwapModel("alpha");
        await ll.TickAsync(TwoModelSpecs(), 8080, CancellationToken.None);
        Assert.Equal("alpha", ll.Status.LoadedModel);

        ll.PreferSwapModel("beta");
        await ll.TickAsync(TwoModelSpecs(), 8080, CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "alpha");
    }

    [Fact]
    public async Task Tick_UnknownDesired_LoadsNothing()
    {
        var ll = new ClientModelRuntime { SkipRealProcess = true };
        ll.PreferSwapModel("zzz");
        await ll.TickAsync(TwoModelSpecs(), 8080, CancellationToken.None);
        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task Tick_TtlIdle_EvictsSwapModel_AndNextDemandReloads()
    {
        var clock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var logs = new List<string>();
        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            UtcNow = () => clock,
            Log = logs.Add
        };
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 0, 60, []));

        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Equal("qwen", ll.Status.LoadedModel);

        clock = clock.AddSeconds(61);
        await ll.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Null(ll.Status.LoadedModel);
        Assert.Contains(logs, line => line.Contains("qwen") && line.Contains("idle"));

        // The eviction cleared the swap preference; the next demand loads the model again.
        await ll.EnsureSwapModelAsync("qwen", CancellationToken.None);
        Assert.Equal("qwen", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task Tick_TtlIdle_EvictsResident_StickyUntilTouched()
    {
        var clock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            UtcNow = () => clock
        };
        var specs = Specs(new ModelSpec("embed", "llama-server -m e.gguf", 0, 60, [], Concurrent: true));

        await ll.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Equal("embed", ll.Status.LoadedModel);

        clock = clock.AddSeconds(61);
        await ll.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Null(ll.Status.LoadedModel);

        // Sticky: further ticks without a use keep the evicted resident unloaded.
        await ll.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Null(ll.Status.LoadedModel);

        ll.TouchModel("embed");
        await ll.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Equal("embed", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task EnsureSwapModelAsync_SetsPreferenceAndTicks()
    {
        var ll = new ClientModelRuntime { SkipRealProcess = true };
        await ll.TickAsync(TwoModelSpecs(), 8080, CancellationToken.None);
        Assert.Null(ll.Status.LoadedModel);

        await ll.EnsureSwapModelAsync("beta", CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "alpha");
    }

    [Fact]
    public async Task EnsureModelReady_RetriesDeferredAdmission_UntilVramFrees()
    {
        // The switch failure: the first admission reads a stale free-VRAM figure right after the
        // previous model's process was killed. The wait loop re-ticks until the reading updates.
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []));
        var logs = new List<string>();
        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            Log = logs.Add,
            ModelReadyWaitBudget = TimeSpan.FromSeconds(5),
            ModelReadyPollInterval = TimeSpan.FromMilliseconds(5)
        };
        // Load the configuration first (no demand yet, so nothing loads), then arm the stale
        // reading: two insufficient probes, then the driver has reclaimed the memory.
        await ll.TickAsync(specs, 8080, CancellationToken.None);
        ll.VramChecker = new StagedVram([1, 1, 10_000]);

        await ll.EnsureModelReadyAsync("qwen", CancellationToken.None);

        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.Contains(logs, line => line.Contains("qwen") && line.Contains("start deferred"));
        Assert.Contains(logs, line => line.Contains("qwen") && line.Contains("waiting up to"));
    }

    [Fact]
    public async Task EnsureModelReady_VramNeverFrees_ThrowsAndLogsDeferralOnce()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, []));
        var logs = new List<string>();
        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            Log = logs.Add,
            ModelReadyWaitBudget = TimeSpan.FromMilliseconds(50),
            ModelReadyPollInterval = TimeSpan.FromMilliseconds(5)
        };
        await ll.TickAsync(specs, 8080, CancellationToken.None);
        ll.VramChecker = new FixedVram(1);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ll.EnsureModelReadyAsync("qwen", CancellationToken.None));

        Assert.Contains("did not become ready", ex.Message);
        Assert.Equal(1, logs.Count(line => line.Contains("start deferred")));
    }

    [Fact]
    public async Task EnsureModelReady_UnknownModel_LeavesRuntimeUntouched()
    {
        var ll = new ClientModelRuntime { SkipRealProcess = true };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])), 8080, CancellationToken.None);
        Assert.Equal("qwen", ll.Status.LoadedModel);

        await ll.EnsureModelReadyAsync("ghost", CancellationToken.None);

        Assert.Equal("qwen", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task EnsureModelReady_FaultedBackend_ThrowsBackendError()
    {
        var specs = Specs(new ModelSpec("qwen", "llama-server -m q.gguf", 0, 300, []));
        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            BackendFactory = (_, _, _) => new FaultOnStartBackend { Name = "qwen" },
            ModelReadyWaitBudget = TimeSpan.FromSeconds(5),
            ModelReadyPollInterval = TimeSpan.FromMilliseconds(5)
        };
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ll.EnsureModelReadyAsync("qwen", CancellationToken.None));

        Assert.Contains("failed to start", ex.Message);
        Assert.Contains("injected start fault", ex.Message);
    }

    private sealed class StagedVram(long[] freeSequence) : IVramChecker
    {
        private int _index;

        public Task<VramReading> ReadFreeAsync(CancellationToken ct)
        {
            var index = Interlocked.Increment(ref _index) - 1;
            var free = index < freeSequence.Length ? freeSequence[index] : freeSequence[freeSequence.Length - 1];
            return Task.FromResult(new VramReading(free, false));
        }
    }

    private sealed class FaultOnStartBackend : IModelBackend
    {
        public required string Name { get; init; }
        public int Endpoint { get; set; }
        public BackendState State { get; private set; } = BackendState.Idle;
        public string? Error { get; private set; }
        public long WorkingSetMb => 0;
        public long ActualVramMb => 0;
        public long EstimatedVramMb => 4;
        public long VramFootprintMb => 4;

        public Task StartAsync(RuntimeModelSpec spec, CancellationToken ct)
        {
            State = BackendState.Faulted;
            Error = "injected start fault";
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct)
        {
            State = BackendState.Idle;
            return Task.CompletedTask;
        }

        public Task<bool> HealthCheckAsync(CancellationToken ct) => Task.FromResult(true);
        public void Dispose() { }
    }

    [Fact]
    public async Task Tick_StructuredModels_AssignPortsAndResidencyWithoutYaml()
    {
        var models = new[]
        {
            new RuntimeModelSpec("embed", "llama-server -m e.gguf --port ${PORT}", 0, 0, [], ModelResidencyPolicy.Resident),
            new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])
        };

        var ll = new ClientModelRuntime
        {
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        ll.PreferSwapModel("qwen");
        await ll.TickAsync(models, 8080, CancellationToken.None);

        Assert.True(ll.Status.Available);
        Assert.True(ll.IsModelConcurrent("embed"));
        Assert.False(ll.IsModelConcurrent("qwen"));
        Assert.Equal("http://127.0.0.1:9000/v1", ll.GetModelBaseUrl("embed"));
        Assert.Equal("http://127.0.0.1:8080/v1", ll.GetModelBaseUrl("qwen"));
    }

    [Fact]
    public void AssignPort_ReplacesTemplateWithAssignedPortOnlyWhenPresent()
    {
        var templated = new RuntimeModelSpec("m", "llama-server --port ${PORT} -m m.gguf", 0, 0, []);
        Assert.Equal("llama-server --port 9001 -m m.gguf", ClientModelRuntime.AssignPort(templated, 9001).LaunchCommand);

        var plain = new RuntimeModelSpec("m", "llama-server -m m.gguf", 0, 0, []);
        Assert.Same(plain, ClientModelRuntime.AssignPort(plain, 9001));
    }
}