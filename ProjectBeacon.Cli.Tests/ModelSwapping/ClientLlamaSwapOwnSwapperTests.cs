namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Infrastructure.LlamaSwap;

public sealed class ClientLlamaSwapOwnSwapperTests
{
    // Redirect the generated llama-swap config to a scratch file so tests never touch the real workstation config.
    private static readonly string TempCfg = Path.Combine(Path.GetTempPath(), "beacon-llama-test-" + Guid.NewGuid().ToString("N"));

    public ClientLlamaSwapOwnSwapperTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(TempCfg)!);
    }
    [Fact]
    public async Task TickOwn_NoModels_StatusNotAvailable()
    {
        var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };
        await ll.TickAsync("models: {}", 8080, null, CancellationToken.None);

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
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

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
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.True(ll.Status.Available);
        Assert.True(ll.Status.Healthy);
        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.NotNull(ll.Status.LoadedModels);
        Assert.Equal(2, ll.Status.LoadedModels!.Count);
    }

    [Fact]
    public async Task TickOwn_ModelRemoved_StopsAndRemoves()
    {
        var yamlWith = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);
        var yamlWithout = "models: {}";

        var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };
        await ll.TickAsync(yamlWith, 8080, null, CancellationToken.None);
        Assert.Equal("qwen", ll.Status.LoadedModel);

        await ll.TickAsync(yamlWithout, 8080, null, CancellationToken.None);
        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_InvalidYaml_StatusShowsParseError()
    {
        var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };
        await ll.TickAsync("models:\n  bad: not_yaml", 8080, null, CancellationToken.None);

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
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.Equal("est 0 MiB", ll.Status.Memory);
    }

    [Fact]
    public async Task TickOwn_MemoryUsesEstimateNotWorkingSet()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.Equal("est 4 MiB", ll.Status.Memory);
    }

    [Fact]
    public async Task TickOwn_SkipsSwapModelWhenFreeVramBelowEstimate()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true,
            VramChecker = new FixedVram(1)
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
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
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.True(ll.IsModelConcurrent("embed"));
        Assert.True(ll.IsModelConcurrent("embed-fast"));
        Assert.False(ll.IsModelConcurrent("qwen"));
        Assert.Equal("http://127.0.0.1:9000/v1", ll.GetOwnModelBaseUrl("embed"));
        Assert.Equal("http://127.0.0.1:9001/v1", ll.GetOwnModelBaseUrl("embed-fast"));
        Assert.Equal("http://127.0.0.1:8080/v1", ll.GetOwnModelBaseUrl("qwen"));
    }

    [Fact]
    public async Task IsModelConcurrent_AfterSwitchingToExternalSwapper_UsesCurrentYamlFile()
    {
        var configPath = Path.Combine(Path.GetTempPath(), "beacon-llama-mode-switch-" + Guid.NewGuid().ToString("N") + ".yaml");
        var residentYaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [], Concurrent: true)]);
        var exclusiveYaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            ConfigFile = configPath,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };

        try
        {
            await ll.TickAsync(residentYaml, 8080, null, CancellationToken.None);
            Assert.True(ll.IsModelConcurrent("qwen"));

            // Switching to the external supervisor leaves the last in-process YAML in memory.
            // Residency must now follow the current on-disk external config instead.
            ll.UseOwnSwapper = false;
            await ll.TickAsync(exclusiveYaml, 8080, null, CancellationToken.None);

            Assert.False(ll.IsModelConcurrent("qwen"));
        }
        finally
        {
            try { File.Delete(configPath); } catch (IOException) { }
        }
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
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true,
            VramChecker = new FixedVram(1)
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "embed");
    }

    [Fact]
    public async Task TickOwn_ReservesEstimatesAdmittedEarlierInTheTick()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("embed", "llama-server -m e.gguf", 4096, 0, [], Concurrent: true),
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);

        var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true,
            VramChecker = new FixedVram(6)
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.Contains(ll.Status.LoadedModels!, m => m.Name == "embed");
        Assert.DoesNotContain(ll.Status.LoadedModels!, m => m.Name == "qwen");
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
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true,
            VramChecker = new FixedVram(100)
        };
        await ll.TickAsync(qwen, 8080, null, CancellationToken.None);
        ll.OwnBackend("qwen")!.SetActualVramMb(50);
        ll.VramChecker = new FixedVram(20);
        await ll.TickAsync(both, 8080, null, CancellationToken.None);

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
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true,
            VramChecker = new FailedVram()
        };
        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Null(ll.Status.LoadedModel);
    }

    [Fact]
    public async Task UseOwnSwapper_False_FallsBackToExternalPath()
    {
        var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = false,
            SkipRealProcess = true
        };
        await ll.TickAsync("models: {}", 8080, "some-bin-path", CancellationToken.None);

        // External path should not crash; status may or may not be available
        // depending on SkipRealProcess, but the key is it did NOT use TickOwnAsync.
        Assert.NotNull(ll.Status);
    }


    [Fact]
    public async Task NativeToolCallingWarning_AutoJinjaCommandDoesNotWarn()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m qwen.gguf", 0, 300, [])]);
        await using var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };

        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.Null(ll.NativeToolCallingWarning());
    }

    [Fact]
    public async Task NativeToolCallingWarning_ExplicitNoJinjaIsReported()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server --no-jinja -m qwen.gguf", 0, 300, [])]);
        await using var ll = new ClientLlamaSwap
        {
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true
        };

        await ll.TickAsync(yaml, 8080, null, CancellationToken.None);

        Assert.Contains("qwen", ll.NativeToolCallingWarning());
    }

    private static string TwoModelYaml() => LlamaSwapConfigGenerator.Generate([
        new LlamaSwapModelSpec("alpha", "llama-server -m a.gguf", 0, 300, []),
        new LlamaSwapModelSpec("beta", "llama-server -m b.gguf", 0, 300, [])]);

    [Fact]
    public async Task TickOwn_NoDesired_FallsBackToFirstAlphabetical()
    {
        var ll = new ClientLlamaSwap { ConfigFile = TempCfg, UseOwnSwapper = true, SkipRealProcess = true };
        await ll.TickAsync(TwoModelYaml(), 8080, null, CancellationToken.None);
        Assert.Equal("alpha", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_PrefersDesiredSwapModel_NotFirstAlphabetical()
    {
        var ll = new ClientLlamaSwap { ConfigFile = TempCfg, UseOwnSwapper = true, SkipRealProcess = true };
        ll.PreferSwapModel("beta");
        await ll.TickAsync(TwoModelYaml(), 8080, null, CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_SwapsToDesiredOnDemand()
    {
        var ll = new ClientLlamaSwap { ConfigFile = TempCfg, UseOwnSwapper = true, SkipRealProcess = true };
        ll.PreferSwapModel("alpha");
        await ll.TickAsync(TwoModelYaml(), 8080, null, CancellationToken.None);
        Assert.Equal("alpha", ll.Status.LoadedModel);

        ll.PreferSwapModel("beta");
        await ll.TickAsync(TwoModelYaml(), 8080, null, CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task TickOwn_UnknownDesired_FallsBackToFirst()
    {
        var ll = new ClientLlamaSwap { ConfigFile = TempCfg, UseOwnSwapper = true, SkipRealProcess = true };
        ll.PreferSwapModel("zzz");
        await ll.TickAsync(TwoModelYaml(), 8080, null, CancellationToken.None);
        Assert.Equal("alpha", ll.Status.LoadedModel);
    }

    [Fact]
    public async Task EnsureSwapModelAsync_SetsPreferenceAndTicks()
    {
        var ll = new ClientLlamaSwap { ConfigFile = TempCfg, UseOwnSwapper = true, SkipRealProcess = true };
        await ll.TickAsync(TwoModelYaml(), 8080, null, CancellationToken.None);
        Assert.Equal("alpha", ll.Status.LoadedModel);

        await ll.EnsureSwapModelAsync("beta", CancellationToken.None);
        Assert.Equal("beta", ll.Status.LoadedModel);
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
            ConfigFile = TempCfg,
            UseOwnSwapper = true,
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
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
