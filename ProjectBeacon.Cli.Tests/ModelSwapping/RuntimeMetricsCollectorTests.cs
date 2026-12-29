namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Infrastructure.LlamaSwap;

public sealed class RuntimeMetricsCollectorTests
{
    private static IReadOnlyList<RuntimeModelSpec> Specs(IReadOnlyList<LlamaSwapModelSpec> models)
        => models.Select(m => RuntimeModelSpec.FromLegacy(m)).ToList();

    private static readonly string[] MetricKeys =
    [
        "model_switch_duration_ms",
        "runtime_start_duration_ms",
        "runtime_stop_duration_ms",
        "runtime_model_ready_duration_ms",
        "scheduler_queue_wait_ms",
        "runtime_active_requests",
        "runtime_resident_models",
        "runtime_vram_used_bytes",
        "runtime_resource_admission_rejected_total",
        "runtime_start_failures_total",
        "runtime_recovery_total",
        "provider_request_failures_total",
        "provider_first_token_latency_ms",
        "recent_switches",
    ];

    [Fact]
    public void Wire_CoversTheTzSection19MetricKeys()
    {
        var wire = new RuntimeMetricsCollector().Wire();
        foreach (var key in MetricKeys)
            Assert.Contains(key, wire.Keys);
    }

    [Fact]
    public void SwitchRing_IsBounded()
    {
        var metrics = new RuntimeMetricsCollector();
        for (var i = 0; i < 25; i++)
            metrics.RecordSwitch($"m{i}", null, 1, "ready");

        var recent = metrics.RecentSwitches;
        Assert.Equal(20, recent.Count);
        Assert.Equal("m5", recent[0].Model);
        Assert.Equal("m24", recent[^1].Model);
    }

    [Fact]
    public async Task TickOwn_RuntimeStartAndSwitchEvent_AreRecorded()
    {
        var specs = Specs([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);
        var metrics = new RuntimeMetricsCollector();
        var ll = new ClientLlamaSwap { SkipRealProcess = true, Metrics = metrics };

        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Equal("qwen", ll.Status.LoadedModel);
        Assert.Equal(1L, metrics.Wire()["runtime_resident_models"]);
        var single = Assert.Single(metrics.RecentSwitches);
        Assert.Equal("qwen", single.Model);
        Assert.Null(single.From);
        Assert.Equal("ready", single.Outcome);
    }

    [Fact]
    public async Task TickOwn_ModelSwap_RecordsSwitchWithPreviousModel()
    {
        var first = Specs([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);
        var second = Specs([
            new LlamaSwapModelSpec("llama", "llama-server -m l.gguf", 0, 300, [])]);
        var metrics = new RuntimeMetricsCollector();
        var ll = new ClientLlamaSwap { SkipRealProcess = true, Metrics = metrics };

        ll.PreferSwapModel("qwen");
        await ll.TickAsync(first, 8080, CancellationToken.None);
        ll.PreferSwapModel("llama");
        await ll.TickAsync(second, 8080, CancellationToken.None);

        Assert.Equal("llama", ll.Status.LoadedModel);
        var swapped = Assert.Single(metrics.RecentSwitches, snapshot => snapshot.Model == "llama");
        Assert.Equal("qwen", swapped.From);
        Assert.Equal("ready", swapped.Outcome);
    }

    [Fact]
    public async Task TickOwn_VramShort_RecordsAdmissionRejection()
    {
        var specs = Specs([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);
        var metrics = new RuntimeMetricsCollector();
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(1),
            Metrics = metrics,
        };

        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Equal(1L, metrics.Wire()["runtime_resource_admission_rejected_total"]);
        Assert.Empty(metrics.RecentSwitches);
    }

    [Fact]
    public async Task TickOwn_FaultedSwapModel_RecordsStartFailureAndFailedSwitch()
    {
        var specs = Specs([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);
        var metrics = new RuntimeMetricsCollector();
        var ll = new ClientLlamaSwap
        {
            // A foreign port owner faults the backend before any launch (TZ §8.5).
            PortHolderProbe = _ => 4242,
            VramChecker = new FixedVram(8192),
            Metrics = metrics,
        };

        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Equal(1L, metrics.Wire()["runtime_start_failures_total"]);
        var failed = Assert.Single(metrics.RecentSwitches);
        Assert.Equal("qwen", failed.Model);
        Assert.Null(failed.From);
        Assert.Equal("failed", failed.Outcome);
    }

    [Fact]
    public async Task TickOwn_FaultThenRecovery_RecordsRecoveryAndBothSwitchOutcomes()
    {
        var specs = Specs([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);
        var metrics = new RuntimeMetricsCollector();
        var stub = new FaultThenReadyBackend();
        var ll = new ClientLlamaSwap
        {
            BackendFactory = (_, port, _) => { stub.Endpoint = port; return stub; },
            Metrics = metrics,
        };

        ll.PreferSwapModel("qwen");
        await ll.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Equal("failed", Assert.Single(metrics.RecentSwitches).Outcome);

        await ll.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Equal(1L, metrics.Wire()["runtime_recovery_total"]);
        Assert.Equal(2, metrics.RecentSwitches.Count);
        Assert.Equal("failed", metrics.RecentSwitches[0].Outcome);
        Assert.Equal("ready", metrics.RecentSwitches[1].Outcome);
    }

    [Fact]
    public async Task TaskQueue_WaitAndActiveRequests_AreRecorded()
    {
        var metrics = new RuntimeMetricsCollector();
        var scheduler = new ModelExecutionScheduler(metrics);
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async _ =>
        {
            firstStarted.TrySetResult(true);
            await releaseFirst.Task.WaitAsync(ct);
        }, ct);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Equal(1, metrics.ActiveRequests);

        var second = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async _ =>
        {
            secondStarted.TrySetResult(true);
        }, ct);
        releaseFirst.TrySetResult(true);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2), ct);

        Assert.Equal(0, metrics.ActiveRequests);
        Assert.True(Convert.ToDouble(metrics.Wire()["scheduler_queue_wait_ms"]) > 0);
    }

    [Fact]
    public async Task Scheduler_MixedWorkload_SoakCompletesWithoutDeadlockOrLeaks()
    {
        var metrics = new RuntimeMetricsCollector();
        var scheduler = new ModelExecutionScheduler(metrics);
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var residencies = new[]
        {
            ModelResidencyPolicy.Exclusive, ModelResidencyPolicy.Resident,
            ModelResidencyPolicy.OnDemand, ModelResidencyPolicy.Attached,
        };

        var tasks = new List<Task>();
        for (var i = 0; i < 120; i++)
        {
            var residency = residencies[i % residencies.Length];
            var priority = (ModelWorkPriority)(i % 4);
            tasks.Add(scheduler.RunModelTaskAsync(residency, priority, async _ => await gate.Task, ct));
        }

        await Task.Delay(100, ct);
        gate.TrySetResult(true);
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(0, metrics.ActiveRequests);

        // A fresh task is admitted immediately after the soak: no leaked tickets.
        var probe = scheduler.RunModelTaskAsync(
            ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async _ => { }, ct);
        await probe.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Equal(0, metrics.ActiveRequests);
    }

    [Theory]
    [InlineData(429, "rate_limit")]
    [InlineData(500, "server")]
    [InlineData(503, "server")]
    [InlineData(400, "client")]
    public async Task Session_ProviderRejection_RecordsNormalizedCategory(int status, string category)
    {
        var metrics = new RuntimeMetricsCollector();
        var session = RemoteSession(metrics);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ChatProviderException>(() => session.RunModelRequestAsync(
            () => throw new ChatProviderException("boom", status, status >= 500 || status == 429), ct));

        var failures = Assert.IsAssignableFrom<IDictionary<string, object>>(
            metrics.Wire()["provider_request_failures_total"]);
        Assert.Equal(1L, Convert.ToInt64(failures[category]));
    }

    [Fact]
    public async Task Session_FirstRequest_RecordsFirstTokenLatency()
    {
        var metrics = new RuntimeMetricsCollector();
        var session = RemoteSession(metrics);
        var ct = TestContext.Current.CancellationToken;

        await session.RunModelRequestAsync(async () =>
        {
            await Task.Delay(5, ct);
            session.MarkFirstOutput();
        }, ct);

        Assert.True(Convert.ToDouble(metrics.Wire()["provider_first_token_latency_ms"]) > 0);
    }

    [Fact]
    public void ProbeJson_WithRuntimeMetrics_IncludesSection()
    {
        var metrics = new RuntimeMetricsCollector();
        metrics.RecordProviderFailure("rate_limit");

        var json = WorkstationProbe.ProbeJson(runtimeMetrics: metrics.Wire());

        Assert.Contains("\"runtimeMetrics\"", json);
        Assert.Contains("rate_limit", json);
        Assert.DoesNotContain("\"runtimeMetrics\"", WorkstationProbe.ProbeJson());
    }

    private static NativeAgentProviderSession RemoteSession(RuntimeMetricsCollector metrics)
        => new(
            new NativeResolvedProvider("openai", "http://127.0.0.1:9/v1", null, "gpt-test", false),
            null!, null!, null!, null, metrics);

    private sealed class FixedVram(long free) : IVramChecker
    {
        public Task<VramReading> ReadFreeAsync(CancellationToken ct) =>
            Task.FromResult(new VramReading(free, false));
    }

    private sealed class FaultThenReadyBackend : IModelBackend
    {
        private int _starts;

        public string Name { get; init; } = "qwen";
        public int Endpoint { get; set; }
        public BackendState State { get; private set; } = BackendState.Idle;
        public string? Error => null;
        public long WorkingSetMb => 0;
        public long ActualVramMb => 0;
        public long EstimatedVramMb => 300;
        public long VramFootprintMb => 300;

        public Task StartAsync(RuntimeModelSpec spec, CancellationToken ct)
        {
            State = ++_starts == 1 ? BackendState.Faulted : BackendState.Ready;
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
}