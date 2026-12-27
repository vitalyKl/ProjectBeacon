namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Infrastructure.LlamaSwap;

public sealed class RuntimeMetricsCollectorTests
{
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
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);
        var metrics = new RuntimeMetricsCollector();
        var ll = new ClientLlamaSwap { SkipRealProcess = true, Metrics = metrics };

        await ll.TickAsync(yaml, 8080, CancellationToken.None);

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
        var first = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 0, 300, [])]);
        var second = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("llama", "llama-server -m l.gguf", 0, 300, [])]);
        var metrics = new RuntimeMetricsCollector();
        var ll = new ClientLlamaSwap { SkipRealProcess = true, Metrics = metrics };

        await ll.TickAsync(first, 8080, CancellationToken.None);
        await ll.TickAsync(second, 8080, CancellationToken.None);

        Assert.Equal("llama", ll.Status.LoadedModel);
        var swapped = Assert.Single(metrics.RecentSwitches, snapshot => snapshot.Model == "llama");
        Assert.Equal("qwen", swapped.From);
        Assert.Equal("ready", swapped.Outcome);
    }

    [Fact]
    public async Task TickOwn_VramShort_RecordsAdmissionRejection()
    {
        var yaml = LlamaSwapConfigGenerator.Generate([
            new LlamaSwapModelSpec("qwen", "llama-server -m q.gguf", 4096, 300, [])]);
        var metrics = new RuntimeMetricsCollector();
        var ll = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            VramChecker = new FixedVram(1),
            Metrics = metrics,
        };

        await ll.TickAsync(yaml, 8080, CancellationToken.None);

        Assert.False(ll.Status.Available);
        Assert.Equal(1L, metrics.Wire()["runtime_resource_admission_rejected_total"]);
        Assert.Empty(metrics.RecentSwitches);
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
}